using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using LlmChamber;
using LlmChamber.Internal;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace LlmChamber.Tests;

/// <summary>
/// LlmChamberの追加adversarialテスト。
/// GpuDetector, RuntimeManager, PlatformInfo, ChatSession の未カバー領域を対象。
/// </summary>
public class AdversarialTests2
{
    // ===================================================================
    // 🗡️ 境界値・極端入力（Boundary Assault）
    // ===================================================================

    /// <summary>
    /// @adversarial @category BoundaryAssault @severity High
    /// Windows の GPU 列挙結果（CSV 1行）のパース境界。
    /// 列順は AdapterCompatibility, AdapterRAM, Name。ParseCsvLine は DetectGpu 経由で検証する
    /// （RFC 4180 の "" エスケープ、引用符内カンマ、閉じない引用符、Unicode、制御文字、空フィールド）。
    /// 期待値の vendor が null の場合は GPU が検出されないこと。vram の 0 は未取得（null）を表す。
    /// </summary>
    [Theory]
    [InlineData("\"NVIDIA\",\"12345\",\"GeForce RTX \"\"Ada\"\" 4090\"", "NVIDIA", "GeForce RTX \"Ada\" 4090", 12345L)]
    [InlineData("\"NVIDIA\",\"1024\",\"value,with,commas\"", "NVIDIA", "value,with,commas", 1024L)]
    [InlineData("\"NVIDIA\",\"1024\",\"テスト GPU 🎮\"", "NVIDIA", "テスト GPU 🎮", 1024L)]
    [InlineData("\"NVIDIA\",\"1024\",\"GPU\0Name\"", "NVIDIA", "GPU\0Name", 1024L)]
    [InlineData("\"NVIDIA\",\"1024\",\"unclosed,name", "NVIDIA", "unclosed,name", 1024L)]
    [InlineData("NVIDIA,,Name", "NVIDIA", "Name", 0L)]
    [InlineData("NVIDIA,,,", "NVIDIA", "", 0L)]
    [InlineData(",,,", null, null, 0L)]
    [InlineData("", null, null, 0L)]
    public void GpuDetector_DetectGpu_Windows_CsvLineBoundaries(string csvLine, string? vendor, string? name, long vram)
    {
        GpuInfo? info = GpuDetector.DetectGpu(
            OsPlatform.Windows,
            includeNpu: false,
            (_, _) => "\"AdapterCompatibility\",\"AdapterRAM\",\"Name\"\n" + csvLine + "\n");

        Assert.Equal(vendor, info?.Vendor);
        Assert.Equal(name, info?.Name);
        Assert.Equal(vram == 0 ? null : vram, info?.VramBytes);
    }

    /// <summary>
    /// @adversarial @category BoundaryAssault @severity High
    /// PlatformInfo.GetDesktopBinaryInfo: 全バリアント×全アーキテクチャの組み合わせ。
    /// </summary>
    [Fact]
    public void PlatformInfo_GetOllamaBinaryInfo_AllCombinations()
    {
        var cases = new (OsPlatform os, CpuArchitecture arch, RuntimeVariant variant, string name, string ext)[]
        {
            (OsPlatform.Windows, CpuArchitecture.X64, RuntimeVariant.Full, "ollama-windows-amd64", ".zip"),
            (OsPlatform.Windows, CpuArchitecture.Arm64, RuntimeVariant.Full, "ollama-windows-arm64", ".zip"),
            (OsPlatform.Windows, CpuArchitecture.X64, RuntimeVariant.Rocm, "ollama-windows-amd64-rocm", ".zip"),
            (OsPlatform.Linux, CpuArchitecture.X64, RuntimeVariant.Full, "ollama-linux-amd64", ".tar.zst"),
            (OsPlatform.Linux, CpuArchitecture.Arm64, RuntimeVariant.Rocm, "ollama-linux-arm64-rocm", ".tar.zst"),
        };

        foreach (var (os, arch, variant, expectedName, expectedExt) in cases)
        {
            var (name, ext) = PlatformInfo.GetOllamaBinaryInfo(os, arch, variant);
            Assert.Equal(expectedName, name);
            Assert.Equal(expectedExt, ext);
        }
    }

    /// <summary>
    /// @adversarial @category BoundaryAssault @severity Medium
    /// ChatSession.TrimHistory: MaxHistoryMessages=1 で大量メッセージ追加後も1件のみ保持。
    /// </summary>
    [Fact]
    public async Task ChatSession_TrimHistory_MaxOne_KeepsOnlyLatest()
    {
        var session = new ChatSession(CreateMockApiClient(), "test-model",
            new ChatOptions { MaxHistoryMessages = 1 });

        for (int i = 0; i < 50; i++)
            await session.SendCompleteAsync($"user-{i}", TestContext.Current.CancellationToken);

        var history = session.History;
        Assert.Single(history);
        Assert.Equal(ChatRole.Assistant, history[0].Role);
        Assert.Equal("response", history[0].Content);
    }

    /// <summary>
    /// @adversarial @category BoundaryAssault @severity Medium
    /// ChatSession.TrimHistory: システムプロンプト付きでMaxHistory制限。
    /// </summary>
    [Fact]
    public async Task ChatSession_TrimHistory_WithSystemPrompt_PreservesSystem()
    {
        var session = new ChatSession(CreateMockApiClient(), "test-model",
            new ChatOptions
            {
                SystemPrompt = "あなたはテスト用AIです",
                MaxHistoryMessages = 2,
            });

        for (int i = 0; i < 10; i++)
            await session.SendCompleteAsync($"user-{i}", TestContext.Current.CancellationToken);

        var history = session.History;
        Assert.Contains(history, m => m.Role == ChatRole.System && m.Content == "あなたはテスト用AIです");
        Assert.True(history.Count(m => m.Role != ChatRole.System) <= 2);
    }

    // ===================================================================
    // ⚡ 並行性・レースコンディション（Concurrency Chaos）
    // ===================================================================

    /// <summary>
    /// @adversarial @category ConcurrencyChaos @severity Critical
    /// RuntimeManager.GetCacheSizeBytesAsync: キャンセルトークンが尊重されること。
    /// </summary>
    [Fact]
    public async Task RuntimeManager_GetCacheSizeBytesAsync_CancellationToken_Respected()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            // 多数のファイルを作成
            for (int i = 0; i < 100; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(tempDir, $"file-{i}.bin"), new string('x', 1024),
                    TestContext.Current.CancellationToken);
            }

            var opts = new LlmChamberOptions { CacheDirectory = tempDir };
            var rm = CreateRuntimeManager(opts);

            using var cts = new CancellationTokenSource();
            cts.Cancel(); // 即座にキャンセル

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => rm.GetCacheSizeBytesAsync(cts.Token));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>
    /// @adversarial @category ConcurrencyChaos @severity High
    /// ChatSession.TrimHistory: 並行アクセス中にTrimが走ってもデッドロックしないこと。
    /// </summary>
    [Fact]
    public async Task ChatSession_ConcurrentAddAndTrim_NoDeadlock()
    {
        var session = new ChatSession(CreateMockApiClient(), "test-model",
            new ChatOptions { MaxHistoryMessages = 5 });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var tasks = Enumerable.Range(0, 10).Select(i => Task.Run(async () =>
        {
            for (int j = 0; j < 20; j++)
                await session.SendCompleteAsync($"user-{i}-{j}", cts.Token);
        }, cts.Token)).ToArray();

        await Task.WhenAll(tasks).WaitAsync(cts.Token);
        Assert.True(session.History.Count(m => m.Role != ChatRole.System) <= 5);
    }

    // ===================================================================
    // 💀 リソース枯渇・DoS耐性（Resource Exhaustion）
    // ===================================================================

    /// <summary>
    /// @adversarial @category ResourceExhaustion @severity Medium
    /// RuntimeManager.GetCacheSizeBytesAsync: 空ディレクトリ、または存在しないディレクトリで0を返すこと。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RuntimeManager_GetCacheSizeBytesAsync_EmptyOrMissingDir_ReturnsZero(bool createDirectory)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
        try
        {
            if (createDirectory) Directory.CreateDirectory(tempDir);
            var opts = new LlmChamberOptions { CacheDirectory = tempDir };
            var rm = CreateRuntimeManager(opts);

            long size = await rm.GetCacheSizeBytesAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0L, size);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>
    /// @adversarial @category ResourceExhaustion @severity Medium
    /// RuntimeManager.GetCacheSizeBytesAsync: ネストされたサブディレクトリのファイルも含むこと。
    /// </summary>
    [Fact]
    public async Task RuntimeManager_GetCacheSizeBytesAsync_NestedDirs_IncludesAll()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
        try
        {
            string subDir = Path.Combine(tempDir, "sub1", "sub2");
            Directory.CreateDirectory(subDir);
            await File.WriteAllTextAsync(Path.Combine(tempDir, "root.bin"), "12345", TestContext.Current.CancellationToken); // 5 bytes
            await File.WriteAllTextAsync(Path.Combine(subDir, "nested.bin"), "abcdefghij", TestContext.Current.CancellationToken); // 10 bytes

            var opts = new LlmChamberOptions { CacheDirectory = tempDir };
            var rm = CreateRuntimeManager(opts);

            long size = await rm.GetCacheSizeBytesAsync(TestContext.Current.CancellationToken);
            Assert.Equal(15L, size);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // ===================================================================
    // 🔀 状態遷移の矛盾（State Machine Abuse）
    // ===================================================================

    /// <summary>
    /// @adversarial @category StateMachineAbuse @severity High
    /// ChatSession: ClearHistory後に再度メッセージ追加可能なこと。
    /// </summary>
    [Fact]
    public async Task ChatSession_ClearHistory_ThenAddMessages_Works()
    {
        var session = new ChatSession(CreateMockApiClient(), "test-model");
        await session.SendCompleteAsync("first", TestContext.Current.CancellationToken);
        session.ClearHistory();
        Assert.Equal("response", await session.SendCompleteAsync("after-clear", TestContext.Current.CancellationToken));

        var history = session.History;
        Assert.Equal(2, history.Count);
        Assert.Equal(ChatRole.User, history[0].Role);
        Assert.Equal("after-clear", history[0].Content);
        Assert.Equal(ChatRole.Assistant, history[1].Role);
        Assert.Equal("response", history[1].Content);
    }

    // ===================================================================
    // 🎭 型パンチ・プロトコル違反（Type Punching）
    // ===================================================================

    /// <summary>
    /// @adversarial @category TypePunching @severity Medium
    /// PlatformInfo: macOS用バイナリ情報は固定値。
    /// </summary>
    [Fact]
    public void PlatformInfo_GetOllamaBinaryInfo_MacOS_IgnoresVariant()
    {
        // macOSはバリアントに関係なく固定値
        var (name, ext) = PlatformInfo.GetOllamaBinaryInfo(OsPlatform.MacOS, CpuArchitecture.Arm64, RuntimeVariant.Full);
        Assert.Equal("ollama-darwin", name);
        Assert.Equal(".tgz", ext);
    }

    /// <summary>
    /// @adversarial @category TypePunching @severity High
    /// PlatformInfo: サポート外プラットフォームで例外。
    /// </summary>
    [Fact]
    public void PlatformInfo_GetOllamaBinaryInfo_UnsupportedOs_ThrowsException()
    {
        Assert.Throws<UnsupportedPlatformException>(
            () => PlatformInfo.GetOllamaBinaryInfo((OsPlatform)999, CpuArchitecture.X64, RuntimeVariant.Full));
    }

    // ===================================================================
    // ヘルパーメソッド
    // ===================================================================

    /// <summary>テスト用のOllamaApiClientを作成する。</summary>
    private static OllamaApiClient CreateMockApiClient()
    {
        var client = new OllamaApiClient(new HttpClient(new CompleteResponseHandler()));
        client.SetBaseUrl("http://localhost:9999");
        return client;
    }

    private sealed class CompleteResponseHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"model\":\"test\",\"message\":{\"role\":\"assistant\",\"content\":\"response\"},\"done\":true}",
                    Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>テスト用のRuntimeManagerを作成する。</summary>
    private static RuntimeManager CreateRuntimeManager(LlmChamberOptions? opts = null)
    {
        opts ??= new LlmChamberOptions();
        var downloader = new OllamaDownloader(new System.Net.Http.HttpClient());
        var apiClient = new OllamaApiClient(new System.Net.Http.HttpClient());
        var processManager = new OllamaProcessManager(Options.Create(opts));
        return new RuntimeManager(downloader, apiClient, processManager, Options.Create(opts));
    }
}
