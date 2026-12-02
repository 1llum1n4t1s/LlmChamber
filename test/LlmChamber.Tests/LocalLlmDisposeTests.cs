using LlmChamber.Internal;
using LlmChamber.Media;
using LlmChamber.Speech;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace LlmChamber.Tests;

/// <summary>
/// LocalLlm.Dispose / DisposeAsync。2 つの経路は同じ結果にならなければならないので、
/// 各テストを同期・非同期の両方で走らせる。
/// </summary>
public sealed class LocalLlmDisposeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpeechSessionInUse_IsDisposedAndDetached(bool asynchronously)
    {
        using var fixture = new Fixture();
        ISpeechSession speech = fixture.Llm.UseSpeech();

        await fixture.DisposeAsync(asynchronously);

        Assert.Null(fixture.Llm.Speech);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            speech.TranscribeFileAsync("missing.wav", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MediaSessionInUse_IsDisposedAndDetached(bool asynchronously)
    {
        using var fixture = new Fixture();
        IVideoSession media = fixture.Llm.UseMedia();

        await fixture.DisposeAsync(asynchronously);

        Assert.Null(fixture.Llm.Media);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
        {
            await foreach (VideoFrameAnalysis _ in media.ExtractFramesAsync(
                "missing.mp4", cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoSessionsInUse_StopsAcceptingNewSessions(bool asynchronously)
    {
        using var fixture = new Fixture();

        await fixture.DisposeAsync(asynchronously);

        Assert.Throws<ObjectDisposedException>(() => fixture.Llm.UseSpeech());
        Assert.Throws<ObjectDisposedException>(() => fixture.Llm.UseMedia());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessManager_IsDisposed(bool asynchronously)
    {
        using var fixture = new Fixture();

        await fixture.DisposeAsync(asynchronously);

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            fixture.ProcessManager.StartAsync("missing-binary", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedDownloadClient_IsDisposed(bool asynchronously)
    {
        using var fixture = new Fixture(ownsDownloadHttpClient: true);

        await fixture.DisposeAsync(asynchronously);

        Assert.Throws<ObjectDisposedException>(() => fixture.DownloadHttpClient.Timeout = TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NotOwnedDownloadClient_StaysUsable(bool asynchronously)
    {
        using var fixture = new Fixture(ownsDownloadHttpClient: false);

        await fixture.DisposeAsync(asynchronously);

        fixture.DownloadHttpClient.Timeout = TimeSpan.FromSeconds(1);
        Assert.Equal(TimeSpan.FromSeconds(1), fixture.DownloadHttpClient.Timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedApiClient_IsDisposed(bool asynchronously)
    {
        using var fixture = new Fixture(ownsApiHttpClient: true);

        await fixture.DisposeAsync(asynchronously);

        Assert.Throws<ObjectDisposedException>(() => fixture.ApiHttpClient.Timeout = TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NotOwnedApiClient_StaysUsable(bool asynchronously)
    {
        using var fixture = new Fixture(ownsApiHttpClient: false);

        await fixture.DisposeAsync(asynchronously);

        fixture.ApiHttpClient.Timeout = TimeSpan.FromSeconds(1);
        Assert.Equal(TimeSpan.FromSeconds(1), fixture.ApiHttpClient.Timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateChatSession_AfterDispose_ThrowsObjectDisposed(bool asynchronously)
    {
        using var fixture = new Fixture();
        await fixture.DisposeAsync(asynchronously);

        Assert.Throws<ObjectDisposedException>(() => fixture.Llm.CreateChatSession());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DisposedTwice_DoesNotThrow(bool firstAsynchronously, bool secondAsynchronously)
    {
        using var fixture = new Fixture();
        _ = fixture.Llm.UseSpeech();
        _ = fixture.Llm.UseMedia();
        await fixture.DisposeAsync(firstAsynchronously);

        Exception? thrown = await Record.ExceptionAsync(() => fixture.DisposeAsync(secondAsynchronously));

        Assert.Null(thrown);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _cacheDirectory = Path.Combine(
            Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");

        public Fixture(bool ownsDownloadHttpClient = false, bool ownsApiHttpClient = false)
        {
            DownloadHttpClient = new HttpClient();
            ApiHttpClient = new HttpClient();
            var options = Options.Create(new LlmChamberOptions { CacheDirectory = _cacheDirectory });
            ProcessManager = new OllamaProcessManager(options);
            Llm = new LocalLlm(
                options,
                new OllamaDownloader(new HttpClient()),
                ProcessManager,
                new OllamaApiClient(ApiHttpClient),
                Substitute.For<IRuntimeManager>(),
                DownloadHttpClient,
                ownsDownloadHttpClient,
                ownsApiHttpClient ? ApiHttpClient : null);
        }

        public LocalLlm Llm { get; }

        public OllamaProcessManager ProcessManager { get; }

        public HttpClient DownloadHttpClient { get; }

        public HttpClient ApiHttpClient { get; }

        public async Task DisposeAsync(bool asynchronously)
        {
            if (asynchronously) await Llm.DisposeAsync();
            else Llm.Dispose();
        }

        public void Dispose()
        {
            Llm.Dispose();
            DownloadHttpClient.Dispose();
            ApiHttpClient.Dispose();
        }
    }
}
