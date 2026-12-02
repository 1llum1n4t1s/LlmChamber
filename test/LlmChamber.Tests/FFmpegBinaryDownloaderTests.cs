using System.Net;
using LlmChamber.Internal;
using LlmChamber.Internal.Media;
using LlmChamber.Media;
using Xunit;

namespace LlmChamber.Tests;

public class FFmpegBinaryDownloaderGetReleaseAssetTests
{
    // OsPlatform / CpuArchitecture が internal のため、テストパラメータには int を使う
    [Theory]
    [InlineData((int)OsPlatform.Windows, (int)CpuArchitecture.X64, "ffmpeg-master-latest-win64-gpl.zip", ".zip")]
    [InlineData((int)OsPlatform.Linux, (int)CpuArchitecture.X64, "ffmpeg-master-latest-linux64-gpl.tar.xz", ".tar.xz")]
    [InlineData((int)OsPlatform.Linux, (int)CpuArchitecture.Arm64, "ffmpeg-master-latest-linuxarm64-gpl.tar.xz", ".tar.xz")]
    public void ASupportedPlatform(int os, int arch, string fileName, string extension)
    {
        Assert.Equal((fileName, extension), FFmpegBinaryDownloader.GetReleaseAsset((OsPlatform)os, (CpuArchitecture)arch));
    }

    [Theory]
    [InlineData((int)OsPlatform.MacOS, (int)CpuArchitecture.Arm64)]
    [InlineData((int)OsPlatform.MacOS, (int)CpuArchitecture.X64)]
    [InlineData((int)OsPlatform.Windows, (int)CpuArchitecture.Arm64)]
    public void AnUnsupportedPlatform_IsNull(int os, int arch)
    {
        Assert.Null(FFmpegBinaryDownloader.GetReleaseAsset((OsPlatform)os, (CpuArchitecture)arch));
    }
}

public class FFmpegBinaryDownloaderGetExecutableNameTests
{
    [Theory]
    [InlineData((int)OsPlatform.Windows, "ffmpeg.exe")]
    [InlineData((int)OsPlatform.Linux, "ffmpeg")]
    [InlineData((int)OsPlatform.MacOS, "ffmpeg")]
    public void APlatform(int os, string expected)
    {
        Assert.Equal(expected, FFmpegBinaryDownloader.GetExecutableName((OsPlatform)os));
    }
}

public class FFmpegBinaryDownloaderEnsureBinaryTests
{
    private const string Marker = FFmpegBinaryDownloader.MarkerValue;
    private const string ReleaseUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";

    private static string ExecutableName => FFmpegBinaryDownloader.GetExecutableName(PlatformInfo.GetCurrentOs());

    private static string CachePath(string directory, string name) => Path.Combine(directory, "ffmpeg", name);

    private static void Cache(string directory, string? marker, bool binary = true)
    {
        Directory.CreateDirectory(Path.Combine(directory, "ffmpeg"));
        if (binary) File.WriteAllText(CachePath(directory, ExecutableName), "old");
        if (marker is not null) File.WriteAllText(CachePath(directory, ".version"), marker);
    }

    private static string[] Entries(string directory) =>
        [.. Directory.GetFileSystemEntries(Path.Combine(directory, "ffmpeg")).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal)];

    private static (FFmpegBinaryDownloader Downloader, SpeechMediaSupport.StubHandler Handler, HttpClient Client) Setup(
        Func<string, HttpResponseMessage>? respond = null)
    {
        var handler = new SpeechMediaSupport.StubHandler(respond ?? (_ => SpeechMediaSupport.Bytes(SpeechMediaSupport.Zip(
            ("ffmpeg-master-latest-win64-gpl/bin/ffmpeg.exe", "ffmpeg"),
            ("ffmpeg-master-latest-win64-gpl/bin/ffprobe.exe", "ffprobe"),
            ("ffmpeg-master-latest-win64-gpl/LICENSE.txt", "license")))));
        var client = new HttpClient(handler);
        return (new FFmpegBinaryDownloader(client), handler, client);
    }

    private static Task<string> Ensure(FFmpegBinaryDownloader downloader, string directory,
        IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default, bool allowDownload = true) =>
        downloader.EnsureBinaryAsync(directory, progress, cancellationToken, allowDownload);

    private static void RequireWindowsX64() =>
        Assert.SkipUnless(SpeechMediaSupport.IsWindowsX64, "Windows x64 の zip 配信だけを対象にする");

    // ── キャッシュ ──

    [Fact]
    public async Task ACurrentCache_ReturnsThePathWithoutHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, Marker);
        var (downloader, handler, client) = Setup();
        using var owner = client;

        string path = await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false);

        Assert.Equal((CachePath(dir.Path, ExecutableName), 0), (path, handler.Urls.Count));
    }

    [Fact]
    public async Task AStaleCacheAndDownloadNotAllowed_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, "old");
        var (downloader, handler, client) = Setup();
        using var owner = client;

        var ex = await Assert.ThrowsAsync<FFmpegBinaryNotFoundException>(
            () => Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false));

        Assert.Equal(
            ($"FFmpegバイナリがキャッシュに見つからないか、バージョンが一致しません: {CachePath(dir.Path, ExecutableName)}。MediaOptions.AutoDownload を有効にするか、FFmpegBinaryPath を指定してください。", 0),
            (ex.Message, handler.Urls.Count));
    }

    [Fact]
    public async Task ABinaryWithoutAMarkerAndDownloadNotAllowed_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, marker: null);
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Assert.ThrowsAsync<FFmpegBinaryNotFoundException>(
            () => Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false));
    }

    [Fact]
    public async Task AMarkerWithoutABinaryAndDownloadNotAllowed_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, Marker, binary: false);
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Assert.ThrowsAsync<FFmpegBinaryNotFoundException>(
            () => Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false));
    }

    // ── 未対応のプラットフォーム ──

    [Fact]
    public async Task AnUnsupportedPlatform_ThrowsWithoutHttp()
    {
        Assert.SkipUnless(PlatformInfo.GetCurrentOs() == OsPlatform.MacOS, "macOS だけを対象にする");
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, handler, client) = Setup();
        using var owner = client;

        var ex = await Assert.ThrowsAsync<FFmpegBinaryNotFoundException>(
            () => Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(
            ($"FFmpegの自動ダウンロードはこのプラットフォーム({PlatformInfo.GetCurrentOs()}/{PlatformInfo.GetCurrentArchitecture()})では未対応です。"
                + "MediaOptions.FFmpegBinaryPath で ffmpeg への絶対パスを明示的に設定してください。"
                + " (macOSなら `brew install ffmpeg` 推奨)", 0),
            (ex.Message, handler.Urls.Count));
    }

    // ── ダウンロード（Windows x64 の zip） ──

    [Fact]
    public async Task NothingCached_DownloadsTheReleaseZip()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, handler, client) = Setup();
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([ReleaseUrl], handler.Urls);
    }

    [Fact]
    public async Task NothingCached_ReturnsTheBinaryPath()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;

        string path = await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(CachePath(dir.Path, "ffmpeg.exe"), path);
    }

    [Fact]
    public async Task TheBinDirectory_IsFlattenedAndOtherFilesAreDropped()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([".version", "ffmpeg.exe", "ffprobe.exe"], Entries(dir.Path));
    }

    [Fact]
    public async Task AnArchiveWithoutABinDirectory_CopiesTheTopLevelFilesOnly()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(_ => SpeechMediaSupport.Bytes(SpeechMediaSupport.Zip(
            ("ffmpeg.exe", "ffmpeg"), ("docs/readme.txt", "readme"))));
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([".version", "ffmpeg.exe"], Entries(dir.Path));
    }

    [Fact]
    public async Task NothingCached_WritesTheFixedMarker()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("latest", await File.ReadAllTextAsync(CachePath(dir.Path, ".version"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task NothingCached_ReportsEachStageOnce()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;
        var progress = new SpeechMediaSupport.InlineProgress();

        await Ensure(downloader, dir.Path, progress, TestContext.Current.CancellationToken);

        Assert.Equal(
            ["ダウンロード開始: ffmpeg-master-latest-win64-gpl.zip", "FFmpegをダウンロード中...", "展開中..."],
            progress.Updates.Select(u => u.StatusMessage).Distinct());
    }

    [Fact]
    public async Task AStaleCacheAndDownloadAllowed_ReplacesTheBinary()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, "old");
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("ffmpeg", await File.ReadAllTextAsync(CachePath(dir.Path, "ffmpeg.exe"), TestContext.Current.CancellationToken));
    }

    // ── 失敗 ──

    [Fact]
    public async Task AnHttpFailure_LeavesNothingBehind()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var owner = client;

        await Assert.ThrowsAsync<HttpRequestException>(
            () => Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(Entries(dir.Path));
    }

    [Fact]
    public async Task ACorruptArchive_LeavesNothingBehind()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(_ => SpeechMediaSupport.Bytes([1, 2, 3]));
        using var owner = client;

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(Entries(dir.Path));
    }

    [Fact]
    public async Task ACancelledToken_LeavesNothingBehind()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Ensure(downloader, dir.Path, cancellationToken: cts.Token));

        Assert.Empty(Entries(dir.Path));
    }
}
