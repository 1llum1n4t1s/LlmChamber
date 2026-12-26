using System.Net;
using LlmChamber.Internal.Speech;
using LlmChamber.Speech;
using Xunit;

namespace LlmChamber.Tests;

public class PiperVoiceDownloaderParseVoiceNameTests
{
    [Theory]
    [InlineData("en_US-amy-medium", "en_US", "medium")]
    [InlineData("ja_JP-takumi-medium", "ja_JP", "medium")]
    [InlineData("de_DE-thorsten-low", "de_DE", "low")]
    [InlineData("en_GB-northern-english-male-medium", "en_GB", "medium")]
    [InlineData("en_GB-southern_english_female-low", "en_GB", "low")]
    public void AWellFormedName(string voiceName, string expectedLanguage, string expectedQuality)
    {
        Assert.Equal((expectedLanguage, expectedQuality), PiperVoiceDownloader.ParseVoiceName(voiceName));
    }

    [Fact]
    public void ANullName_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => PiperVoiceDownloader.ParseVoiceName(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankName_Throws(string voiceName)
    {
        Assert.Throws<ArgumentException>(() => PiperVoiceDownloader.ParseVoiceName(voiceName));
    }

    [Theory]
    [InlineData("../en_US-amy-medium")]
    [InlineData("en_US-..-medium")]
    [InlineData("en_US/amy-medium")]
    [InlineData("en_US\\amy-medium")]
    [InlineData("en_US-a\0b-medium")]
    public void ANameThatReadsAsAPath_Throws(string voiceName)
    {
        var ex = Assert.Throws<ArgumentException>(() => PiperVoiceDownloader.ParseVoiceName(voiceName));

        Assert.Equal(
            $"Piper voice 名にパスとして解釈される文字は使用できません: '{voiceName}'。 (Parameter 'voiceName')",
            ex.Message);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("-medium")]
    [InlineData("-amy-medium")]
    [InlineData("notenough-dashes")]
    [InlineData("en_US--medium")]
    [InlineData("en_US-amy-")]
    public void AMalformedName_Throws(string voiceName)
    {
        var ex = Assert.Throws<ArgumentException>(() => PiperVoiceDownloader.ParseVoiceName(voiceName));

        Assert.Equal(
            $"Piper voice 名の形式が不正です: '{voiceName}'。期待形式: 'locale-name-quality' (例: 'en_US-amy-medium') (Parameter 'voiceName')",
            ex.Message);
    }
}

public class PiperVoiceDownloaderBuildHuggingFaceVoicePathTests
{
    [Theory]
    [InlineData("en_US-amy-medium", "en/en_US/amy/medium")]
    [InlineData("ja_JP-takumi-medium", "ja/ja_JP/takumi/medium")]
    [InlineData("en_GB-northern-english-male-medium", "en/en_GB/northern-english-male/medium")]
    public void AVoiceName(string voiceName, string expected)
    {
        var (language, quality) = PiperVoiceDownloader.ParseVoiceName(voiceName);

        Assert.Equal(expected, PiperVoiceDownloader.BuildHuggingFaceVoicePath(voiceName, language, quality));
    }
}

public class PiperVoiceDownloaderEnsureVoiceTests
{
    private const string Voice = "en_US-amy-medium";
    private const string BaseUrl = "https://huggingface.co/rhasspy/piper-voices/resolve/b4e358ffcb232591bf73a540e70f7de528e4174a/en/en_US/amy/medium/";

    private static (PiperVoiceDownloader Downloader, SpeechMediaSupport.StubHandler Handler, HttpClient Client) Setup(
        Func<string, HttpResponseMessage>? respond = null)
    {
        var handler = new SpeechMediaSupport.StubHandler(respond ?? (url => SpeechMediaSupport.Bytes(url.EndsWith(".json", StringComparison.Ordinal) ? [2] : [1])));
        var client = new HttpClient(handler);
        return (new PiperVoiceDownloader(client), handler, client);
    }

    [Fact]
    public async Task NothingCached_ReturnsTheOnnxPath()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;

        string path = await downloader.EnsureVoiceAsync(dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(dir.Path, $"{Voice}.onnx"), path);
    }

    [Fact]
    public async Task NothingCached_DownloadsTheOnnxThenTheConfiguration()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, handler, client) = Setup();
        using var owner = client;

        await downloader.EnsureVoiceAsync(dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([BaseUrl + $"{Voice}.onnx", BaseUrl + $"{Voice}.onnx.json"], handler.Urls);
    }

    [Fact]
    public async Task NothingCached_LeavesOnlyTheTwoVoiceFiles()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;

        await downloader.EnsureVoiceAsync(dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            [$"{Voice}.onnx", $"{Voice}.onnx.json"],
            Directory.GetFiles(dir.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AMissingVoicesDirectory_IsCreated()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        string voices = Path.Combine(dir.Path, "nested", "voices");
        var (downloader, _, client) = Setup();
        using var owner = client;

        await downloader.EnsureVoiceAsync(voices, Voice, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(Path.Combine(voices, $"{Voice}.onnx.json")));
    }

    [Fact]
    public async Task OnlyTheOnnxCached_DownloadsBothWithTheConfigurationLast()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        await File.WriteAllBytesAsync(Path.Combine(dir.Path, $"{Voice}.onnx"), [9], TestContext.Current.CancellationToken);
        var (downloader, handler, client) = Setup();
        using var owner = client;

        await downloader.EnsureVoiceAsync(dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([BaseUrl + $"{Voice}.onnx", BaseUrl + $"{Voice}.onnx.json"], handler.Urls);
    }

    [Fact]
    public async Task OnlyTheConfigurationCached_DownloadsBothWithTheOnnxLast()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        await File.WriteAllBytesAsync(Path.Combine(dir.Path, $"{Voice}.onnx.json"), [9], TestContext.Current.CancellationToken);
        var (downloader, handler, client) = Setup();
        using var owner = client;

        await downloader.EnsureVoiceAsync(dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([BaseUrl + $"{Voice}.onnx.json", BaseUrl + $"{Voice}.onnx"], handler.Urls);
    }

    [Fact]
    public async Task BothCached_ReturnsWithoutHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        await File.WriteAllBytesAsync(Path.Combine(dir.Path, $"{Voice}.onnx"), [], TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(dir.Path, $"{Voice}.onnx.json"), [], TestContext.Current.CancellationToken);
        var (downloader, handler, client) = Setup();
        using var owner = client;

        await downloader.EnsureVoiceAsync(dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task ASecondCallAfterADownload_DoesNotDownloadAgain()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, handler, client) = Setup();
        using var owner = client;
        await downloader.EnsureVoiceAsync(dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken);

        await downloader.EnsureVoiceAsync(dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Urls.Count);
    }

    [Fact]
    public async Task NotCachedAndDownloadNotAllowed_ThrowsWithoutHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, handler, client) = Setup();
        using var owner = client;

        var ex = await Assert.ThrowsAsync<SpeechModelNotFoundException>(() => downloader.EnsureVoiceAsync(
            dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false));

        Assert.Equal(
            ($"Piper voice がキャッシュに見つかりません: {Voice}。SpeechOptions.AutoDownload を有効にするか、PiperVoicesDirectory に voice ファイルを配置してください。", Voice, 0),
            (ex.Message, ex.ModelName, handler.Urls.Count));
    }

    [Fact]
    public async Task OnlyTheOnnxCachedAndDownloadNotAllowed_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        await File.WriteAllBytesAsync(Path.Combine(dir.Path, $"{Voice}.onnx"), [], TestContext.Current.CancellationToken);
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Assert.ThrowsAsync<SpeechModelNotFoundException>(() => downloader.EnsureVoiceAsync(
            dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false));
    }

    [Fact]
    public async Task AMalformedName_ThrowsBeforeAnyHttpOrDirectory()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        string voices = Path.Combine(dir.Path, "voices");
        var (downloader, handler, client) = Setup();
        using var owner = client;

        await Assert.ThrowsAsync<ArgumentException>(() => downloader.EnsureVoiceAsync(
            voices, "invalid", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal((0, false), (handler.Urls.Count, Directory.Exists(voices)));
    }

    [Fact]
    public async Task AnHttpFailureOnTheOnnx_LeavesNoFiles()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var owner = client;

        await Assert.ThrowsAsync<HttpRequestException>(() => downloader.EnsureVoiceAsync(
            dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task AnHttpFailureOnTheConfiguration_KeepsOnlyTheOnnx()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(url => url.EndsWith(".json", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : SpeechMediaSupport.Bytes([1]));
        using var owner = client;

        await Assert.ThrowsAsync<HttpRequestException>(() => downloader.EnsureVoiceAsync(
            dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal([$"{Voice}.onnx"], Directory.GetFiles(dir.Path).Select(Path.GetFileName));
    }

    [Fact]
    public async Task ATransferThatBreaksMidway_LeavesNoPartialFile()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(_ => SpeechMediaSupport.BrokenAfter([1, 2]));
        using var owner = client;

        await Assert.ThrowsAsync<IOException>(() => downloader.EnsureVoiceAsync(
            dir.Path, Voice, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public async Task ACancelledToken_ThrowsAndLeavesNoFiles()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.EnsureVoiceAsync(
            dir.Path, Voice, cancellationToken: cts.Token));

        Assert.Empty(Directory.GetFiles(dir.Path));
    }
}
