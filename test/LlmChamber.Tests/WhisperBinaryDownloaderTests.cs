using System.Net;
using LlmChamber.Internal;
using LlmChamber.Internal.Speech;
using LlmChamber.Speech;
using Xunit;

namespace LlmChamber.Tests;

public class WhisperBinaryDownloaderGetReleaseAssetNameTests
{
    // OsPlatform / CpuArchitecture が internal のため、テストパラメータには int を使う
    [Theory]
    [InlineData((int)OsPlatform.Windows, (int)CpuArchitecture.X64, "whisper-bin-x64.zip")]
    [InlineData((int)OsPlatform.Linux, (int)CpuArchitecture.X64, null)]
    [InlineData((int)OsPlatform.MacOS, (int)CpuArchitecture.Arm64, null)]
    [InlineData((int)OsPlatform.Windows, (int)CpuArchitecture.Arm64, null)]
    public void APlatform(int os, int arch, string? expected)
    {
        Assert.Equal(expected, WhisperBinaryDownloader.GetReleaseAssetName((OsPlatform)os, (CpuArchitecture)arch));
    }
}

public class WhisperBinaryDownloaderGetExecutableNameTests
{
    [Theory]
    [InlineData((int)OsPlatform.Windows, "whisper-cli.exe")]
    [InlineData((int)OsPlatform.Linux, "whisper-cli")]
    [InlineData((int)OsPlatform.MacOS, "whisper-cli")]
    public void APlatform(int os, string expected)
    {
        Assert.Equal(expected, WhisperBinaryDownloader.GetExecutableName((OsPlatform)os));
    }
}

public class WhisperBinaryDownloaderEnsureBinaryTests
{
    private const string Version = WhisperBinaryDownloader.DefaultWhisperVersion;
    private const string ReleaseUrl = "https://github.com/ggerganov/whisper.cpp/releases/download/" + Version + "/whisper-bin-x64.zip";

    private static string ExecutableName => WhisperBinaryDownloader.GetExecutableName(PlatformInfo.GetCurrentOs());

    private static string CachePath(string directory, string name) => Path.Combine(directory, "whisper", name);

    private static void Cache(string directory, string? marker, bool binary = true)
    {
        Directory.CreateDirectory(Path.Combine(directory, "whisper"));
        if (binary) File.WriteAllText(CachePath(directory, ExecutableName), "old");
        if (marker is not null) File.WriteAllText(CachePath(directory, ".version"), marker);
    }

    private static string[] Entries(string directory) =>
        [.. Directory.GetFileSystemEntries(Path.Combine(directory, "whisper")).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal)];

    private static (WhisperBinaryDownloader Downloader, SpeechMediaSupport.StubHandler Handler, HttpClient Client) Setup(
        Func<string, HttpResponseMessage>? respond = null)
    {
        var handler = new SpeechMediaSupport.StubHandler(respond ?? (_ => SpeechMediaSupport.Bytes(
            SpeechMediaSupport.Zip(("Release/whisper-cli.exe", "exe"), ("Release/whisper.dll", "dll")))));
        var client = new HttpClient(handler);
        return (new WhisperBinaryDownloader(client), handler, client);
    }

    private static Task<string> Ensure(WhisperBinaryDownloader downloader, string directory,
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
    public async Task ACurrentCacheWithATrailingNewline_IsStillCurrent()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, Version + "\n");
        var (downloader, _, client) = Setup();
        using var owner = client;

        string path = await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false);

        Assert.Equal(CachePath(dir.Path, ExecutableName), path);
    }

    [Fact]
    public async Task AStaleCacheAndDownloadNotAllowed_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, "v0.0.1");
        var (downloader, handler, client) = Setup();
        using var owner = client;

        var ex = await Assert.ThrowsAsync<SpeechBinaryNotFoundException>(
            () => Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken, allowDownload: false));

        Assert.Equal(
            ($"Whisperバイナリがキャッシュに見つからないか、バージョンが一致しません: {CachePath(dir.Path, ExecutableName)}。SpeechOptions.AutoDownload を有効にするか、WhisperBinaryPath を指定してください。",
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

    // ── 未対応のプラットフォーム ──

    [Fact]
    public async Task AnUnsupportedPlatform_ThrowsWithoutHttp()
    {
        Assert.SkipWhen(SpeechMediaSupport.IsWindowsX64, "Windows x64 以外だけを対象にする");
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, handler, client) = Setup();
        using var owner = client;

        var ex = await Assert.ThrowsAsync<SpeechBinaryNotFoundException>(
            () => Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(
            ($"Whisperバイナリの自動ダウンロードはこのプラットフォーム({PlatformInfo.GetCurrentOs()}/{PlatformInfo.GetCurrentArchitecture()})では未対応です。"
                + "SpeechOptions.WhisperBinaryPath で whisper-cli への絶対パスを明示的に設定してください。"
                + " (whisper.cpp を `make` でビルドしたバイナリへのパスを指定できます)", 0),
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

        Assert.Equal(CachePath(dir.Path, "whisper-cli.exe"), path);
    }

    [Fact]
    public async Task NothingCached_LeavesTheBinaryItsLibrariesAndTheMarkerOnly()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([".version", "whisper-cli.exe", "whisper.dll"], Entries(dir.Path));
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
            ["ダウンロード開始: whisper-bin-x64.zip", "Whisperバイナリをダウンロード中...", "展開中..."],
            progress.Updates.Select(u => u.StatusMessage).Distinct());
    }

    [Fact]
    public async Task AStaleCacheAndDownloadAllowed_ReplacesTheBinary()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        Cache(dir.Path, "v0.0.1");
        var (downloader, _, client) = Setup();
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("exe", await File.ReadAllTextAsync(CachePath(dir.Path, "whisper-cli.exe"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ADuplicateFileName_KeepsTheFirstFoundCopy()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(_ => SpeechMediaSupport.Bytes(SpeechMediaSupport.Zip(
            ("whisper-cli.exe", "exe"), ("dup.dll", "top"), ("sub/dup.dll", "nested"))));
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("top", await File.ReadAllTextAsync(CachePath(dir.Path, "dup.dll"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OnlyTheLegacyMainBinary_IsRenamedToWhisperCli()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(_ => SpeechMediaSupport.Bytes(SpeechMediaSupport.Zip(("Release/main.exe", "legacy"))));
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([".version", "whisper-cli.exe"], Entries(dir.Path));
    }

    [Fact]
    public async Task TheLegacyMainBinary_BecomesTheContentOfWhisperCli()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(_ => SpeechMediaSupport.Bytes(SpeechMediaSupport.Zip(("Release/main.exe", "legacy"))));
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("legacy", await File.ReadAllTextAsync(CachePath(dir.Path, "whisper-cli.exe"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BothWhisperCliAndMain_KeepsBothUntouched()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(_ => SpeechMediaSupport.Bytes(SpeechMediaSupport.Zip(
            ("whisper-cli.exe", "exe"), ("main.exe", "legacy"))));
        using var owner = client;

        await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([".version", "main.exe", "whisper-cli.exe"], Entries(dir.Path));
    }

    [Fact]
    public async Task AnArchiveWithoutTheBinary_StillReturnsThePath()
    {
        RequireWindowsX64();
        using var dir = new SpeechMediaSupport.TempDir();
        var (downloader, _, client) = Setup(_ => SpeechMediaSupport.Bytes(SpeechMediaSupport.Zip(("whisper.dll", "dll"))));
        using var owner = client;

        string path = await Ensure(downloader, dir.Path, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal((CachePath(dir.Path, "whisper-cli.exe"), false), (path, File.Exists(path)));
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
