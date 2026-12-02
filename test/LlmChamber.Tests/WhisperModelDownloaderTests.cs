using LlmChamber.Internal.Speech;
using LlmChamber.Speech;
using Xunit;

namespace LlmChamber.Tests;

public class WhisperModelDownloaderGetModelFileNameTests
{
    [Theory]
    [InlineData(WhisperModelSize.Tiny, "ggml-tiny.bin")]
    [InlineData(WhisperModelSize.Base, "ggml-base.bin")]
    [InlineData(WhisperModelSize.Small, "ggml-small.bin")]
    [InlineData(WhisperModelSize.Medium, "ggml-medium.bin")]
    [InlineData(WhisperModelSize.Large, "ggml-large-v3.bin")]
    public void AKnownSize(WhisperModelSize size, string expected)
    {
        Assert.Equal(expected, WhisperModelDownloader.GetModelFileName(size));
    }

    [Fact]
    public void AnUnknownSize_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WhisperModelDownloader.GetModelFileName((WhisperModelSize)99));
    }
}

public class WhisperModelDownloaderEnsureModelTests
{
    private const string BaseUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin";

    [Fact]
    public async Task Cached_ReturnsThePathWithoutHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        string modelPath = Path.Combine(dir.Path, "ggml-base.bin");
        await File.WriteAllBytesAsync(modelPath, [], TestContext.Current.CancellationToken);
        var handler = new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1]));
        using var client = new HttpClient(handler);

        string path = await new WhisperModelDownloader(client).EnsureModelAsync(
            dir.Path, WhisperModelSize.Base, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal((modelPath, 0), (path, handler.Urls.Count));
    }

    [Fact]
    public async Task NotCachedAndDownloadNotAllowed_ThrowsWithoutHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var handler = new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1]));
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<SpeechModelNotFoundException>(() => new WhisperModelDownloader(client).EnsureModelAsync(
            dir.Path, WhisperModelSize.Base, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false));

        Assert.Equal(
            ($"Whisperモデルがキャッシュに見つかりません: {Path.Combine(dir.Path, "ggml-base.bin")}。SpeechOptions.AutoDownload を有効にするか、WhisperModelPath を指定してください。",
                "Base", 0),
            (ex.Message, ex.ModelName, handler.Urls.Count));
    }

    [Fact]
    public async Task NotCached_DownloadsFromHuggingFace()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var handler = new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1]));
        using var client = new HttpClient(handler);

        await new WhisperModelDownloader(client).EnsureModelAsync(
            dir.Path, WhisperModelSize.Base, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([BaseUrl], handler.Urls);
    }

    [Fact]
    public async Task NotCached_ReportsTheStartMessageFirst()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        using var client = new HttpClient(new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1])));
        var progress = new SpeechMediaSupport.InlineProgress();

        await new WhisperModelDownloader(client).EnsureModelAsync(
            dir.Path, WhisperModelSize.Base, progress, TestContext.Current.CancellationToken);

        Assert.Equal(new DownloadProgress(0, null, null, "モデルダウンロード開始: ggml-base.bin"), progress.Updates[0]);
    }

    [Fact]
    public async Task AMissingModelsDirectory_IsCreated()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        string models = Path.Combine(dir.Path, "nested", "models");
        using var client = new HttpClient(new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1])));

        string path = await new WhisperModelDownloader(client).EnsureModelAsync(
            models, WhisperModelSize.Base, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(models, "ggml-base.bin"), path);
    }

    [Fact]
    public async Task ASecondCallAfterADownload_DoesNotDownloadAgain()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var handler = new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1]));
        using var client = new HttpClient(handler);
        var downloader = new WhisperModelDownloader(client);
        await downloader.EnsureModelAsync(dir.Path, WhisperModelSize.Base, cancellationToken: TestContext.Current.CancellationToken);

        await downloader.EnsureModelAsync(dir.Path, WhisperModelSize.Base, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task ATransferThatBreaksMidway_LeavesNoPartialFile()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        using var client = new HttpClient(new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.BrokenAfter([1, 2])));

        await Assert.ThrowsAsync<IOException>(() => new WhisperModelDownloader(client).EnsureModelAsync(
            dir.Path, WhisperModelSize.Base, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(Directory.GetFiles(dir.Path));
    }
}
