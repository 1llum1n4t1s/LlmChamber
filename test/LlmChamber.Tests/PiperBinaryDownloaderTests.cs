using System.Net;
using LlmChamber.Internal;
using LlmChamber.Internal.Speech;
using LlmChamber.Speech;
using Xunit;

namespace LlmChamber.Tests;

public class PiperBinaryDownloaderGetReleaseAssetTests
{
    // OsPlatform / CpuArchitecture が internal のため、テストパラメータには int を使う
    [Theory]
    [InlineData((int)OsPlatform.Windows, (int)CpuArchitecture.X64, "piper_windows_amd64.zip", ".zip")]
    [InlineData((int)OsPlatform.Linux, (int)CpuArchitecture.X64, "piper_linux_x86_64.tar.gz", ".tar.gz")]
    [InlineData((int)OsPlatform.Linux, (int)CpuArchitecture.Arm64, "piper_linux_aarch64.tar.gz", ".tar.gz")]
    [InlineData((int)OsPlatform.MacOS, (int)CpuArchitecture.X64, "piper_macos_x64.tar.gz", ".tar.gz")]
    [InlineData((int)OsPlatform.MacOS, (int)CpuArchitecture.Arm64, "piper_macos_aarch64.tar.gz", ".tar.gz")]
    public void ASupportedPlatform(int os, int arch, string fileName, string extension)
    {
        Assert.Equal((fileName, extension), PiperBinaryDownloader.GetReleaseAsset((OsPlatform)os, (CpuArchitecture)arch));
    }

    [Fact]
    public void AnUnsupportedPlatform_IsNull()
    {
        Assert.Null(PiperBinaryDownloader.GetReleaseAsset(OsPlatform.Windows, CpuArchitecture.Arm64));
    }
}

public class PiperBinaryDownloaderGetExecutableNameTests
{
    [Theory]
    [InlineData((int)OsPlatform.Windows, "piper.exe")]
    [InlineData((int)OsPlatform.Linux, "piper")]
    [InlineData((int)OsPlatform.MacOS, "piper")]
    public void APlatform(int os, string expected)
    {
        Assert.Equal(expected, PiperBinaryDownloader.GetExecutableName((OsPlatform)os));
    }
}

public class PiperBinaryDownloaderEnsureBinaryTests
{
    private const string Version = PiperBinaryDownloader.DefaultPiperVersion;
    private const string ReleaseUrl = "https://github.com/rhasspy/piper/releases/download/" + Version + "/piper_windows_amd64.zip";

    private static string ExecutableName => PiperBinaryDownloader.GetExecutableName(PlatformInfo.GetCurrentOs());

    private static string CachePath(string directory, string name) => Path.Combine(directory, "piper", name);

    private static void Cache(string directory, string? marker, bool binary = true)
    {
        Directory.CreateDirectory(Path.Combine(directory, "piper"));
        if (binary) File.WriteAllText(CachePath(directory, ExecutableName), "old");
        if (marker is not null) File.WriteAllText(CachePath(directory, ".version"), marker);
    }

    private static string[] Entries(string directory) =>
        [.. Directory.GetFileSystemEntries(Path.Combine(directory, "piper")).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal)];

    private static (PiperBinaryDownloader Downloader, SpeechMediaSupport.StubHandler Handler, HttpClient Client) Setup(
        Func<string, HttpResponseMessage>? respond = null)
    {
        var handler = new SpeechMediaSupport.StubHandler(respond ?? (_ => SpeechMediaSupport.Bytes(
            SpeechMediaSupport.Zip(("piper/piper.exe", "exe"), ("piper/espeak-ng-data/voices/en", "voice")))));
        var client = new HttpClient(handler);
        return (new PiperBinaryDownloader(client), handler, client);
    }

    private static Task<string> Ensure(PiperBinaryDownloader downloader, string directory,
        IProgress<DownloadProgress>? progress = null, CancellationToken cancellationToken = default, bool allowDownload = true) =>
        downloader.EnsureBinaryAsync(directory, progress, cancellationToken, allowDownload);

    private static void RequireWindowsX64() =>
        Assert.SkipUnless(SpeechMediaSupport.IsWindowsX64, "Windows x64 の zip 配信だけを対象にする");

    // ── キャッシュ ──

    [Fact]
    public async Task ACurrentCache_ReturnsThePathWithoutHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, Version);
        var (downloader, handler, client) = Setup();
        using var owner = client;

        string path = await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false);

        Assert.Equal((CachePath(dir.Path, ExecutableName), 0), (path, handler.Urls.Count));
    }

    [Fact]
    public async Task AStaleCacheAndDownloadNotAllowed_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, "2020.01.01-1");
        var (downloader, handler, client) = Setup();
        using var owner = client;

        var ex = await Assert.ThrowsAsync<SpeechBinaryNotFoundException>(
            () => Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false));

        Assert.Equal(
            ($"Piperバイナリがキャッシュに見つからないか、バージョンが一致しません: {CachePath(dir.Path, ExecutableName)}。SpeechOptions.AutoDownload を有効にするか、PiperBinaryPath を指定してください。",
                ExecutableName, 0),
            (ex.Message, ex.BinaryName, handler.Urls.Count));
    }

    [Fact]
    public async Task ABinaryWithoutAMarkerAndDownloadNotAllowed_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, marker: null);
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Assert.ThrowsAsync<SpeechBinaryNotFoundException>(
            () => Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false));
    }

    [Fact]
    public async Task AMarkerWithoutABinaryAndDownloadNotAllowed_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, Version, binary: false);
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Assert.ThrowsAsync<SpeechBinaryNotFoundException>(
            () => Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false));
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

        Assert.Equal(CachePath(dir.Path, "piper.exe"), path);
    }

    [Fact]
    public async Task APiperSubfolder_IsFlattenedIntoThePiperDirectory()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([".version", "espeak-ng-data", "piper.exe"], Entries(dir.Path));
    }

    [Fact]
    public async Task NestedFiles_KeepTheirRelativePath()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("voice",
            await File.ReadAllTextAsync(Path.Combine(dir.Path, "piper", "espeak-ng-data", "voices", "en"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnArchiveWithoutAPiperSubfolder_IsMergedFromItsRoot()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(_ => SpeechMediaSupport.Bytes(SpeechMediaSupport.Zip(
            ("piper.exe", "exe"), ("onnxruntime.dll", "dll"))));
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([".version", "onnxruntime.dll", "piper.exe"], Entries(dir.Path));
    }

    [Fact]
    public async Task NothingCached_WritesTheVersionMarker()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Version, await File.ReadAllTextAsync(CachePath(dir.Path, ".version"), TestContext.Current.CancellationToken));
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
            ["ダウンロード開始: piper_windows_amd64.zip", "Piperバイナリをダウンロード中...", "展開中..."],
            progress.Updates.Select(u => u.StatusMessage).Distinct());
    }

    [Fact]
    public async Task AStaleCacheAndDownloadAllowed_ReplacesTheBinary()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, "2020.01.01-1");
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("exe", await File.ReadAllTextAsync(CachePath(dir.Path, "piper.exe"), TestContext.Current.CancellationToken));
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
