using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LlmChamber;
using LlmChamber.Internal;
using LlmChamber.Internal.Api;

using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace LlmChamber.Tests;

/// <summary>
/// LlmChamberプロジェクトの敵対的テスト（adversarial tests）。
/// 境界値、異常入力、並行アクセス、リソース枯渇、型の不正、状態遷移の矛盾など
/// 正常系テストでは見つからないバグを炙り出す。
/// </summary>
public class AdversarialTests
{
    #region ヘルパーメソッド

    /// <summary>テスト用のOllamaApiClientを作成する（実際のAPI呼び出しはしない）。</summary>
    private static OllamaApiClient CreateMockApiClient(HttpMessageHandler? handler = null)
    {
        var httpClient = handler is not null
            ? new HttpClient(handler)
            : new HttpClient();
        return new OllamaApiClient(httpClient);
    }

    /// <summary>テスト用のOllamaDownloaderを作成する。</summary>
    private static OllamaDownloader CreateDownloader(HttpMessageHandler? handler = null)
    {
        var httpClient = handler is not null
            ? new HttpClient(handler)
            : new HttpClient();
        return new OllamaDownloader(httpClient);
    }

    /// <summary>テスト用のOllamaProcessManagerを作成する。</summary>
    private static OllamaProcessManager CreateProcessManager(LlmChamberOptions? opts = null)
    {
        opts ??= new LlmChamberOptions();
        return new OllamaProcessManager(
            Options.Create(opts));
    }

    /// <summary>テスト用のLocalLlmを作成する。</summary>
    private static LocalLlm CreateLocalLlm(
        LlmChamberOptions? opts = null,
        OllamaApiClient? apiClient = null,
        OllamaProcessManager? processManager = null)
    {
        opts ??= new LlmChamberOptions();
        var wrappedOptions = Options.Create(opts);
        apiClient ??= CreateMockApiClient();
        var downloader = CreateDownloader();
        processManager ??= CreateProcessManager(opts);
        var runtimeManager = Substitute.For<IRuntimeManager>();
        return new LocalLlm(
            wrappedOptions,
            downloader,
            processManager,
            apiClient,
            runtimeManager,
            new HttpClient(),
            ownsDownloadHttpClient: true);
    }

    /// <summary>MemoryStreamからStreamReaderを作成する。</summary>
    private static StreamReader CreateStreamReader(string content)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return new StreamReader(stream, Encoding.UTF8);
    }

    /// <summary>Chat APIの非ストリーミング（一括）応答用のモックHttpMessageHandlerを作成。</summary>
    private static HttpMessageHandler CreateChatCompleteHandler(string responseContent)
    {
        var handler = Substitute.ForPartsOf<MockableHandler>();
        string json = JsonSerializer.Serialize(new
        {
            model = "test",
            message = new { role = "assistant", content = responseContent },
            done = true,
        });

        handler.MockSendAsync(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Yield();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            });
        return handler;
    }

    /// <summary>生成APIのNDJSON応答を返すテスト用HttpClientを作成。</summary>
    private static HttpClient CreateGenerateStreamHttpClient(string content)
        => CreateGenerateStreamHttpClient(new StringContent(content, Encoding.UTF8, "application/x-ndjson"));

    private static HttpClient CreateGenerateStreamHttpClient(HttpContent content)
    {
        var handler = Substitute.ForPartsOf<MockableHandler>();
        handler.MockSendAsync(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = content,
                });
            });
        return new HttpClient(handler) { BaseAddress = new Uri("http://localhost:9999") };
    }

    /// <summary>最初の行と次の行が別々の非同期読み取りになるストリーム。</summary>
    private sealed class LineSeparatedStream(byte[] content, int firstLineLength) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < firstLineLength)
                buffer = buffer[..Math.Min(buffer.Length, firstLineLength - (int)Position)];

            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    /// <summary>NSubstituteでHttpMessageHandlerをモックするためのベースクラス。</summary>
    public abstract class MockableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => MockSendAsync(request, cancellationToken);

        public abstract Task<HttpResponseMessage> MockSendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken);
    }

    #endregion

    #region 1. Boundary Assault（境界値攻撃）

    /// <summary>
    /// @adversarial @category BoundaryAssault @severity High
    /// MaxHistoryMessages=0で履歴が即座に切り詰められることを検証。
    /// </summary>
    [Fact]
    public async Task ChatSession_MaxHistoryMessages_Zero_TrimsImmediately()
    {
        var apiClient = CreateMockApiClient(CreateChatCompleteHandler("応答"));
        apiClient.SetBaseUrl("http://localhost:9999");
        var session = new ChatSession(apiClient, "test-model", new ChatOptions
        {
            MaxHistoryMessages = 0,
        });

        string response = await session.SendCompleteAsync("メッセージ", TestContext.Current.CancellationToken);

        Assert.Equal("応答", response);
        Assert.Empty(session.History);
    }

    /// <summary>
    /// @adversarial @category BoundaryAssault @severity Medium
    /// MaxHistoryMessages=負数でもクラッシュしないことを検証。
    /// </summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public async Task ChatSession_MaxHistoryMessages_Negative_DoesNotCrash(int maxMessages)
    {
        var apiClient = CreateMockApiClient(CreateChatCompleteHandler("応答"));
        apiClient.SetBaseUrl("http://localhost:9999");
        var session = new ChatSession(apiClient, "test-model", new ChatOptions
        {
            MaxHistoryMessages = maxMessages,
        });

        string response = await session.SendCompleteAsync("メッセージ", TestContext.Current.CancellationToken);

        Assert.Equal("応答", response);
    }

    /// <summary>
    /// @adversarial @category BoundaryAssault @severity Low
    /// MaxHistoryMessages=int.MaxValueでも問題なく動作することを検証。
    /// </summary>
    [Fact]
    public async Task ChatSession_MaxHistoryMessages_IntMaxValue_DoesNotOverflow()
    {
        var apiClient = CreateMockApiClient(CreateChatCompleteHandler("応答"));
        apiClient.SetBaseUrl("http://localhost:9999");
        var session = new ChatSession(apiClient, "test-model", new ChatOptions
        {
            MaxHistoryMessages = int.MaxValue,
        });

        string firstResponse = await session.SendCompleteAsync("メッセージ1", TestContext.Current.CancellationToken);
        string secondResponse = await session.SendCompleteAsync("メッセージ2", TestContext.Current.CancellationToken);

        Assert.Equal("応答", firstResponse);
        Assert.Equal("応答", secondResponse);
        Assert.Collection(session.History,
            message =>
            {
                Assert.Equal(ChatRole.User, message.Role);
                Assert.Equal("メッセージ1", message.Content);
            },
            message =>
            {
                Assert.Equal(ChatRole.Assistant, message.Role);
                Assert.Equal("応答", message.Content);
            },
            message =>
            {
                Assert.Equal(ChatRole.User, message.Role);
                Assert.Equal("メッセージ2", message.Content);
            },
            message =>
            {
                Assert.Equal(ChatRole.Assistant, message.Role);
                Assert.Equal("応答", message.Content);
            });
    }

    #endregion

    #region 2. Concurrency Chaos（並行性カオス）

    /// <summary>
    /// @adversarial @category ConcurrencyChaos @severity Critical
    /// 同一ChatSessionに対する複数並行SendCompleteAsync呼び出しで
    /// 履歴の整合性が保たれることを検証。
    /// </summary>
    [Fact]
    public async Task ChatSession_ConcurrentSendCompleteAsync_HistoryConsistency()
    {
        var handler = CreateChatCompleteHandler("応答");
        var apiClient = CreateMockApiClient(handler);
        apiClient.SetBaseUrl("http://localhost:9999");
        var session = new ChatSession(apiClient, "test-model");

        var tasks = Enumerable.Range(0, 10)
            .Select(i => Task.Run(() => session.SendCompleteAsync($"メッセージ{i}", TestContext.Current.CancellationToken)));
        var responses = await Task.WhenAll(tasks);

        Assert.All(responses, response => Assert.Equal("応答", response));
        var history = session.History;
        Assert.Equal(10, history.Count(m => m.Role == ChatRole.User));
        Assert.Equal(10, history.Count(m => m.Role == ChatRole.Assistant));
        for (int i = 0; i < 10; i++)
            Assert.Contains(history, m => m.Role == ChatRole.User && m.Content == $"メッセージ{i}");
        Assert.All(history.Where(m => m.Role == ChatRole.Assistant), m => Assert.Equal("応答", m.Content));
    }

    #endregion

    #region 3. Resource Exhaustion（リソース枯渇）

    /// <summary>
    /// @adversarial @category ResourceExhaustion @severity High
    /// 生成APIに10MBの巨大な1行JSON応答を返した場合の動作を検証。
    /// </summary>
    [Fact]
    public async Task OllamaApiClient_GenerateStreamAsync_GiantSingleLine_10MB()
    {
        // 10MBの巨大JSONオブジェクト
        string value = new('X', 10 * 1024 * 1024);
        string json = $"{{\"response\":\"{value}\"}}";

        using var httpClient = CreateGenerateStreamHttpClient(json);
        var apiClient = new OllamaApiClient(httpClient);
        var items = new List<string>();

        await foreach (string item in apiClient.GenerateStreamAsync("test-model", "prompt",
            cancellationToken: TestContext.Current.CancellationToken))
        {
            items.Add(item);
        }

        Assert.Single(items);
        Assert.Equal(value, items[0]);
    }

    /// <summary>
    /// @adversarial @category BoundaryAssault @severity Medium
    /// DownloadProgress.IsCompleted の境界: バイト数・割合それぞれの閾値、未確定値、巨大値、負値。
    /// </summary>
    [Theory]
    [InlineData(long.MaxValue, long.MaxValue, null, true)] // long.MaxValueでもオーバーフローしない
    [InlineData(200L, 100L, null, true)] // BytesDownloaded > TotalBytes
    [InlineData(0L, 0L, 0.0, true)] // 0 >= 0
    [InlineData(1000L, null, null, false)] // 総量・割合とも不明
    [InlineData(0L, null, 100.0, true)] // 総量不明でも割合100
    [InlineData(0L, null, -50.0, false)] // 負の割合
    public void DownloadProgress_IsCompleted_Boundaries(long downloaded, long? total, double? percentage, bool expected)
    {
        var progress = new DownloadProgress(downloaded, total, percentage, "テスト");

        Assert.Equal(expected, progress.IsCompleted);
    }

    /// <summary>
    /// @adversarial @category ResourceExhaustion @severity Medium
    /// ModelPreset.FormattedDownloadSizeの境界値（0バイト、単位の切り替わり、long.MaxValue）を検証。
    /// </summary>
    [Theory]
    [InlineData(0L, "0.0 KB")]
    [InlineData(1L, "0.0 KB")]
    [InlineData(1023L, "1.0 KB")]
    [InlineData(1L << 20, "1.0 MB")]
    [InlineData(1L << 30, "1.0 GB")]
    [InlineData(long.MaxValue, "8589934592.0 GB")]
    public void ModelPreset_FormattedDownloadSize_BoundaryValues(long bytes, string expected)
    {
        var preset = new ModelPreset
        {
            Id = "test",
            OllamaTag = "test:latest",
            DisplayName = "Test",
            Family = "Test",
            ApproximateDownloadSize = bytes,
            RecommendedMinRam = bytes,
        };

        Assert.Equal(expected, preset.FormattedDownloadSize);
    }

    #endregion

    #region 4. State Machine Abuse（状態遷移の悪用）

    /// <summary>
    /// @adversarial @category StateMachineAbuse @severity Critical
    /// LocalLlm: Dispose後のCreateChatSessionがObjectDisposedExceptionを投げることを検証。
    /// </summary>
    [Fact]
    public void LocalLlm_CreateChatSession_AfterDispose_ThrowsObjectDisposedException()
    {
        var localLlm = CreateLocalLlm();
        localLlm.Dispose();

        Assert.Throws<ObjectDisposedException>(() => localLlm.CreateChatSession());
    }

    /// <summary>
    /// @adversarial @category StateMachineAbuse @severity High
    /// OllamaProcessManager: 未起動、またはDispose後のStopAsyncが安全にno-opであることを検証。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OllamaProcessManager_StopAsync_WithoutRunningProcess_IsNoop(bool disposeFirst)
    {
        var pm = CreateProcessManager();
        if (disposeFirst) pm.Dispose();

        await pm.StopAsync();

        Assert.False(pm.IsRunning);
    }

    /// <summary>
    /// @adversarial @category StateMachineAbuse @severity High
    /// OllamaProcessManager: 未起動状態でIsRunning=falseであることを検証。
    /// </summary>
    [Fact]
    public void OllamaProcessManager_IsRunning_WhenNeverStarted_IsFalse()
    {
        var pm = CreateProcessManager();
        Assert.False(pm.IsRunning);
    }

    /// <summary>
    /// @adversarial @category StateMachineAbuse @severity High
    /// ChatSession: ClearHistory後のSendCompleteAsyncが正常に動作するか
    /// （履歴が空になった状態からの送信）。
    /// </summary>
    [Fact]
    public async Task ChatSession_SendCompleteAsync_AfterClearHistory()
    {
        var handler = CreateChatCompleteHandler("応答テスト");
        var apiClient = CreateMockApiClient(handler);
        apiClient.SetBaseUrl("http://localhost:9999");

        var session = new ChatSession(apiClient, "test-model", new ChatOptions
        {
            SystemPrompt = "システムプロンプト",
        });

        session.ClearHistory();

        // ClearHistory後でもシステムプロンプトは残っているはず
        Assert.Single(session.History);
        Assert.Equal(ChatRole.System, session.History[0].Role);

        string response = await session.SendCompleteAsync("テスト", TestContext.Current.CancellationToken);
        Assert.Equal("応答テスト", response);
        var history = session.History;
        Assert.Equal(3, history.Count);
        Assert.Equal(ChatRole.System, history[0].Role);
        Assert.Equal("システムプロンプト", history[0].Content);
        Assert.Equal(ChatRole.User, history[1].Role);
        Assert.Equal("テスト", history[1].Content);
        Assert.Equal(ChatRole.Assistant, history[2].Role);
        Assert.Equal("応答テスト", history[2].Content);
    }

    /// <summary>
    /// @adversarial @category StateMachineAbuse @severity Critical
    /// ChatSession: ensureInitializedコールバックが例外を投げた場合、
    /// SendAsyncがユーザーメッセージをロールバックすることを検証。
    /// </summary>
    [Fact]
    public async Task ChatSession_SendAsync_RollsBackOnEnsureInitializedFailure()
    {
        var apiClient = CreateMockApiClient();
        Func<CancellationToken, Task> failingInit = _ =>
            throw new InvalidOperationException("初期化失敗テスト");

        var session = new ChatSession(apiClient, "test-model", ensureInitialized: failingInit);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in session.SendAsync("テスト", TestContext.Current.CancellationToken))
            {
                // 到達しないはず
            }
        });

        // 初期化失敗後、ユーザーメッセージがロールバックされて履歴が空であること
        Assert.Empty(session.History);
    }

    /// <summary>
    /// @adversarial @category StateMachineAbuse @severity Critical
    /// ChatSession: SendCompleteAsyncのensureInitialized例外時にも
    /// ユーザーメッセージがロールバックされることを検証。
    /// </summary>
    [Fact]
    public async Task ChatSession_SendCompleteAsync_RollsBackOnEnsureInitializedFailure()
    {
        var apiClient = CreateMockApiClient();
        Func<CancellationToken, Task> failingInit = _ =>
            throw new InvalidOperationException("初期化失敗テスト");

        var session = new ChatSession(apiClient, "test-model", ensureInitialized: failingInit);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await session.SendCompleteAsync("テスト", TestContext.Current.CancellationToken);
        });

        // ロールバック: 履歴は空
        Assert.Empty(session.History);
    }

    #endregion

    #region 5. Type Punching（型の不正）

    /// <summary>
    /// @adversarial @category TypePunching @severity High
    /// 生成APIに不正なJSON（切り詰め・余計なカンマ・ガベージ）を返した場合、
    /// JsonExceptionが発生することを検証。
    /// </summary>
    [Theory]
    [InlineData("{\"key\":\"value\"\n{\"incomplete\n")]
    [InlineData("{\"key\":\"value\",}\n")]
    [InlineData("}{}{not json at all}{{\n")]
    public async Task OllamaApiClient_GenerateStreamAsync_MalformedJson_ThrowsJsonException(string malformedNdjson)
    {
        using var httpClient = CreateGenerateStreamHttpClient(malformedNdjson);
        var apiClient = new OllamaApiClient(httpClient);

        await Assert.ThrowsAsync<JsonException>(async () =>
        {
            await foreach (string _ in apiClient.GenerateStreamAsync("test-model", "prompt",
                cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });
    }

    /// <summary>
    /// @adversarial @category TypePunching @severity Medium
    /// NdjsonStreamReader.ReadLinesAsyncに正常行と空行が混在した場合。
    /// 空行はスキップされることを検証。
    /// </summary>
    [Fact]
    public async Task NdjsonStreamReader_ReadLinesAsync_MixedEmptyLines_SkipsEmpty()
    {
        string content = "{\"a\":1}\n\n   \n{\"b\":2}\n\n";

        using var reader = CreateStreamReader(content);
        var lines = new List<string>();

        await foreach (string line in NdjsonStreamReader.ReadLinesAsync(reader, TestContext.Current.CancellationToken))
        {
            lines.Add(line);
        }

        Assert.Equal(2, lines.Count);
        Assert.Equal("{\"a\":1}", lines[0]);
        Assert.Equal("{\"b\":2}", lines[1]);
    }

    /// <summary>
    /// @adversarial @category TypePunching @severity High
    /// 生成APIが完全に空のストリームを返した場合。
    /// </summary>
    [Fact]
    public async Task OllamaApiClient_GenerateStreamAsync_EmptyStream_ReturnsNothing()
    {
        using var httpClient = CreateGenerateStreamHttpClient("");
        var apiClient = new OllamaApiClient(httpClient);
        var items = new List<string>();

        await foreach (string item in apiClient.GenerateStreamAsync("test-model", "prompt",
            cancellationToken: TestContext.Current.CancellationToken))
        {
            items.Add(item);
        }

        Assert.Empty(items);
    }

    #endregion

    #region 6. Environmental Chaos（環境カオス）

    /// <summary>
    /// @adversarial @category EnvironmentalChaos @severity Critical
    /// 即座にキャンセルされるCancellationTokenを生成APIに渡した場合。
    /// </summary>
    [Fact]
    public async Task OllamaApiClient_GenerateStreamAsync_ImmediatelyCancelledToken()
    {
        string content = "{\"a\":1}\n{\"b\":2}\n";
        using var httpClient = CreateGenerateStreamHttpClient(content);
        var apiClient = new OllamaApiClient(httpClient);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.Cancel(); // 即座にキャンセル

        var items = new List<string>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (string item in apiClient.GenerateStreamAsync("test-model", "prompt",
                cancellationToken: cts.Token))
            {
                items.Add(item);
            }
        });
    }

    /// <summary>
    /// @adversarial @category EnvironmentalChaos @severity Critical
    /// 生成APIの最初の応答取得後にキャンセルすると、次の行の読み取りが中断されること。
    /// </summary>
    [Fact]
    public async Task OllamaApiClient_GenerateStreamAsync_CancelAfterFirstChunk_ThrowsOperationCanceledException()
    {
        string firstLine = "{\"response\":\"first\"}\n";
        string content = firstLine + "{\"response\":\"second\"}\n";
        using var streamContent = new StreamContent(new LineSeparatedStream(
            Encoding.UTF8.GetBytes(content), Encoding.UTF8.GetByteCount(firstLine)));
        using var httpClient = CreateGenerateStreamHttpClient(streamContent);
        var apiClient = new OllamaApiClient(httpClient);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var enumerator = apiClient.GenerateStreamAsync("test-model", "prompt",
            cancellationToken: cts.Token).GetAsyncEnumerator(cts.Token);

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("first", enumerator.Current);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await enumerator.MoveNextAsync();
        });
    }

    /// <summary>
    /// @adversarial @category EnvironmentalChaos @severity Low
    /// LlmChamberFactory.Createでconfigureコールバックが呼び出されることを検証。
    /// </summary>
    [Fact]
    public void LlmChamberFactory_Create_ConfigureCallbackInvoked()
    {
        bool invoked = false;
        using var llm = LlmChamberFactory.Create(opts =>
        {
            invoked = true;
            opts.DefaultModel = "test-model";
        });

        Assert.True(invoked);
        Assert.NotNull(llm);
    }

    #endregion

    #region 追加: OllamaModels境界テスト

    /// <summary>
    /// @adversarial @category TypePunching @severity Medium
    /// OllamaModels.FindPresetにnullを渡した場合、例外にならずnullが返ることを検証
    /// （比較はstring.Equalsで行うためNREにならない）。
    /// </summary>
    [Fact]
    public void OllamaModels_FindPreset_WithNull_ReturnsNull()
    {
        Assert.Null(OllamaModels.FindPreset(null!));
    }

    #endregion

}
