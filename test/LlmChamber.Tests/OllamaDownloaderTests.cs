using System.IO.Compression;
using System.Net;
using System.Net.Http;
using LlmChamber.Internal;
using Xunit;

namespace LlmChamber.Tests;

public sealed class OllamaDownloaderTests : IDisposable
{
    private const string Version = "0.20.2";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
    private readonly string _executableName = PlatformInfo.GetOllamaExecutableName(PlatformInfo.GetCurrentOs());

    public OllamaDownloaderTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private string BinaryPath => Path.Combine(_dir, "runtime", _executableName);

    private void WriteInstalled(string? marker)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "runtime"));
        File.WriteAllText(BinaryPath, "dummy");
        if (marker is not null) File.WriteAllText(Path.Combine(_dir, ".version"), marker);
    }

    private static OllamaDownloader NewDownloader(HttpMessageHandler? handler = null) =>
        new(handler is null ? new HttpClient() : new HttpClient(handler));

    // --- FindExistingBinary ---

    [Fact]
    public void FindExistingBinary_NoVersionMarker_ReturnsNull()
    {
        Assert.Null(NewDownloader().FindExistingBinary(_dir));
    }

    [Fact]
    public void FindExistingBinary_VersionMarkerWithoutBinary_ReturnsNull()
    {
        File.WriteAllText(Path.Combine(_dir, ".version"), $"{Version}:Full");

        Assert.Null(NewDownloader().FindExistingBinary(_dir, Version, RuntimeVariant.Full));
    }

    [Fact]
    public void FindExistingBinary_BinaryWithoutVersionMarker_ReturnsNull()
    {
        WriteInstalled(marker: null);

        Assert.Null(NewDownloader().FindExistingBinary(_dir, Version));
    }

    [Fact]
    public void FindExistingBinary_WithMatchingVersion_ReturnsBinaryPath()
    {
        WriteInstalled(Version);

        Assert.Equal(BinaryPath, NewDownloader().FindExistingBinary(_dir, Version));
    }

    [Fact]
    public void FindExistingBinary_VersionMismatch_ReturnsNull()
    {
        WriteInstalled("0.19.0");

        Assert.Null(NewDownloader().FindExistingBinary(_dir, Version));
    }

    [Fact]
    public void FindExistingBinary_WithoutVariant_IgnoresTheVariantPartOfTheMarker()
    {
        WriteInstalled($"{Version}:Rocm");

        Assert.Equal(BinaryPath, NewDownloader().FindExistingBinary(_dir, Version));
    }

    [Fact]
    public void FindExistingBinary_WithoutVariant_ComparesTheWholeVersion()
    {
        WriteInstalled("0.20.21");

        Assert.Null(NewDownloader().FindExistingBinary(_dir, Version));
    }

    [Fact]
    public void FindExistingBinary_WithoutAVersion_UsesTheDefaultVersion()
    {
        WriteInstalled(OllamaDownloader.DefaultOllamaVersion);

        Assert.Equal(BinaryPath, NewDownloader().FindExistingBinary(_dir));
    }

    [Fact]
    public void FindExistingBinary_TheMarkerIsTrimmed()
    {
        WriteInstalled($"  {Version}:Full\r\n");

        Assert.Equal(BinaryPath, NewDownloader().FindExistingBinary(_dir, Version, RuntimeVariant.Full));
    }

    /// <summary>バリアントを指定した場合は「バージョン:バリアント」の完全一致だけを既存とみなす。</summary>
    [Theory]
    [InlineData("0.20.2:Full", RuntimeVariant.Full, true)]
    [InlineData("0.20.2:Full", RuntimeVariant.Rocm, false)]
    [InlineData("0.19.0:Full", RuntimeVariant.Full, false)]
    [InlineData("0.20.2", RuntimeVariant.Full, false)] // 旧形式（バリアントなし）は不一致
    [InlineData("", RuntimeVariant.Full, false)]
    [InlineData("   ", RuntimeVariant.Full, false)]
    [InlineData("garbage-not-a-version", RuntimeVariant.Full, false)]
    [InlineData("::::", RuntimeVariant.Full, false)]
    [InlineData("\0\0\0", RuntimeVariant.Full, false)]
    public void FindExistingBinary_WithVariant_RequiresExactMarker(string marker, RuntimeVariant variant, bool expectFound)
    {
        WriteInstalled(marker);

        Assert.Equal(expectFound ? BinaryPath : null, NewDownloader().FindExistingBinary(_dir, Version, variant));
    }

    // --- DownloadAsync（Windows の zip を使う） ---

    private static void RequireWindows() =>
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "ダウンロードするアーカイブが zip の経路は Windows だけで作れる。");

    private static string UrlFor(string version, bool rocm = false)
    {
        string arch = PlatformInfo.GetCurrentArchitecture() == CpuArchitecture.Arm64 ? "arm64" : "amd64";
        return $"https://github.com/ollama/ollama/releases/download/v{version}/ollama-windows-{arch}{(rocm ? "-rocm" : "")}.zip";
    }

    private static byte[] Zip(params (string Path, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(content);
            }
        }

        return stream.ToArray();
    }

    private sealed class StubHandler(Func<string, byte[]?> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string url = request.RequestUri!.ToString();
            Requests.Add(url);
            byte[]? body = respond(url);
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
    }

    private sealed class ListProgress : IProgress<DownloadProgress>
    {
        public List<DownloadProgress> Items { get; } = [];

        public void Report(DownloadProgress value) => Items.Add(value);
    }

    private static StubHandler Serving(byte[] archive) => new(_ => archive);

    private static readonly byte[] SimpleArchive = Zip(("ollama.exe", "binary"));

    [Fact]
    public async Task DownloadAsync_ReturnsTheRuntimeBinaryPath()
    {
        RequireWindows();

        string path = await NewDownloader(Serving(SimpleArchive)).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(BinaryPath, path);
    }

    [Fact]
    public async Task DownloadAsync_ExtractsTheBinaryIntoTheRuntimeDirectory()
    {
        RequireWindows();

        await NewDownloader(Serving(SimpleArchive)).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("binary", await File.ReadAllTextAsync(BinaryPath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DownloadAsync_WritesTheVersionAndVariantMarker()
    {
        RequireWindows();

        await NewDownloader(Serving(SimpleArchive)).DownloadAsync(
            _dir, RuntimeVariant.CpuOnly, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal($"{Version}:CpuOnly", await File.ReadAllTextAsync(Path.Combine(_dir, ".version"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DownloadAsync_RequestsTheUrlForTheVersionAndVariant()
    {
        RequireWindows();
        StubHandler handler = Serving(SimpleArchive);

        await NewDownloader(handler).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([UrlFor(Version)], handler.Requests);
    }

    [Fact]
    public async Task DownloadAsync_WithoutAVersion_RequestsTheDefaultVersion()
    {
        RequireWindows();
        StubHandler handler = Serving(SimpleArchive);

        await NewDownloader(handler).DownloadAsync(
            _dir, RuntimeVariant.Full, version: null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([UrlFor(OllamaDownloader.DefaultOllamaVersion)], handler.Requests);
    }

    [Fact]
    public async Task DownloadAsync_LeavesOnlyTheRuntimeAndTheMarker()
    {
        RequireWindows();

        await NewDownloader(Serving(SimpleArchive)).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            [".version", "runtime"],
            Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).Order().ToArray());
    }

    [Fact]
    public async Task DownloadAsync_CopiesTheWholeDirectoryThatHoldsTheBinary()
    {
        RequireWindows();
        byte[] archive = Zip(("bin/ollama.exe", "binary"), ("bin/lib/a.dll", "lib"), ("readme.txt", "outside"));

        await NewDownloader(Serving(archive)).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            ["lib\\a.dll", "ollama.exe"],
            Directory.GetFiles(Path.Combine(_dir, "runtime"), "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(Path.Combine(_dir, "runtime"), file))
                .Order()
                .ToArray());
    }

    [Fact]
    public async Task DownloadAsync_WithoutAnExecutableInTheArchive_CopiesEverything()
    {
        RequireWindows();
        byte[] archive = Zip(("pack/readme.txt", "text"));

        await NewDownloader(Serving(archive)).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(Path.Combine(_dir, "runtime", "pack", "readme.txt")));
    }

    [Fact]
    public async Task DownloadAsync_MergesOverAnExistingRuntimeDirectory()
    {
        RequireWindows();
        Directory.CreateDirectory(Path.Combine(_dir, "runtime"));
        await File.WriteAllTextAsync(Path.Combine(_dir, "runtime", "old.dll"), "old", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(BinaryPath, "stale", TestContext.Current.CancellationToken);

        await NewDownloader(Serving(SimpleArchive)).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            ["binary", "old"],
            [
                await File.ReadAllTextAsync(BinaryPath, TestContext.Current.CancellationToken),
                await File.ReadAllTextAsync(Path.Combine(_dir, "runtime", "old.dll"), TestContext.Current.CancellationToken),
            ]);
    }

    [Fact]
    public async Task DownloadAsync_WithAnInstalledMatchingVersion_DownloadsNothing()
    {
        RequireWindows();
        WriteInstalled($"{Version}:Full");
        StubHandler handler = Serving(SimpleArchive);

        string path = await NewDownloader(handler).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal((BinaryPath, 0), (path, handler.Requests.Count));
    }

    [Fact]
    public async Task DownloadAsync_WithAnInstalledOtherVariant_Downloads()
    {
        RequireWindows();
        WriteInstalled($"{Version}:Full");
        StubHandler handler = Serving(SimpleArchive);

        await NewDownloader(handler).DownloadAsync(
            _dir, RuntimeVariant.CpuOnly, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task DownloadAsync_CalledTwice_DownloadsOnce()
    {
        RequireWindows();
        StubHandler handler = Serving(SimpleArchive);
        OllamaDownloader downloader = NewDownloader(handler);

        await downloader.DownloadAsync(_dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);
        await downloader.DownloadAsync(_dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task DownloadAsync_Rocm_DownloadsTheBaseRuntimeThenTheRocmLibraries()
    {
        RequireWindows();
        var handler = new StubHandler(url => url == UrlFor(Version) ? Zip(("ollama.exe", "base")) : Zip(("rocm/lib.dll", "rocm")));

        await NewDownloader(handler).DownloadAsync(
            _dir, RuntimeVariant.Rocm, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([UrlFor(Version), UrlFor(Version, rocm: true)], handler.Requests);
    }

    [Fact]
    public async Task DownloadAsync_Rocm_KeepsTheBaseBinaryAndAddsTheLibraries()
    {
        RequireWindows();
        var handler = new StubHandler(url => url == UrlFor(Version) ? Zip(("ollama.exe", "base")) : Zip(("rocm/lib.dll", "rocm")));

        await NewDownloader(handler).DownloadAsync(
            _dir, RuntimeVariant.Rocm, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            ["base", "rocm"],
            [
                await File.ReadAllTextAsync(BinaryPath, TestContext.Current.CancellationToken),
                await File.ReadAllTextAsync(Path.Combine(_dir, "runtime", "rocm", "lib.dll"), TestContext.Current.CancellationToken),
            ]);
    }

    [Fact]
    public async Task DownloadAsync_Rocm_WhenTheSecondDownloadFails_WritesNoMarker()
    {
        RequireWindows();
        var handler = new StubHandler(url => url == UrlFor(Version) ? SimpleArchive : null);

        await Assert.ThrowsAsync<RuntimeInstallException>(() => NewDownloader(handler).DownloadAsync(
            _dir, RuntimeVariant.Rocm, Version, cancellationToken: TestContext.Current.CancellationToken));

        Assert.False(File.Exists(Path.Combine(_dir, ".version")));
    }

    [Fact]
    public async Task DownloadAsync_Progress_ReportsEachPhaseInOrder()
    {
        RequireWindows();
        var progress = new ListProgress();
        string fileName = Path.GetFileName(new Uri(UrlFor(Version)).AbsolutePath);

        await NewDownloader(Serving(SimpleArchive)).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, progress, TestContext.Current.CancellationToken);

        Assert.Equal(
            [$"ダウンロード開始: {fileName}", "ダウンロード中...", $"展開中: {fileName}", "インストール完了"],
            progress.Items.Select(item => item.StatusMessage).ToArray());
    }

    [Fact]
    public async Task DownloadAsync_Progress_EndsWithAFullPercentage()
    {
        RequireWindows();
        var progress = new ListProgress();

        await NewDownloader(Serving(SimpleArchive)).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, progress, TestContext.Current.CancellationToken);

        Assert.Equal(new DownloadProgress(0, null, 100, "インストール完了"), progress.Items[^1]);
    }

    [Fact]
    public async Task DownloadAsync_Progress_ReportsTheBytesOfTheDownload()
    {
        RequireWindows();
        var progress = new ListProgress();

        await NewDownloader(Serving(SimpleArchive)).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, progress, TestContext.Current.CancellationToken);

        Assert.Equal(
            new DownloadProgress(SimpleArchive.Length, SimpleArchive.Length, 100.0, "ダウンロード中..."),
            progress.Items.Single(item => item.StatusMessage == "ダウンロード中..."));
    }

    [Fact]
    public async Task DownloadAsync_Rocm_Progress_LabelsEachPhase()
    {
        RequireWindows();
        var progress = new ListProgress();
        var handler = new StubHandler(url => url == UrlFor(Version) ? SimpleArchive : Zip(("rocm/lib.dll", "rocm")));

        await NewDownloader(handler).DownloadAsync(
            _dir, RuntimeVariant.Rocm, Version, progress, TestContext.Current.CancellationToken);

        Assert.Equal(
            ["ダウンロード開始: ベースランタイム (Full)", "ダウンロード開始: ROCmライブラリ"],
            progress.Items.Select(item => item.StatusMessage).Where(message => message.StartsWith("ダウンロード開始", StringComparison.Ordinal)).ToArray());
    }

    /// <summary>ダウンロードURLは「版・OS・アーキテクチャ・バリアント」から組み立てられ、失敗時の例外に完全なURLが載る。</summary>
    [Theory]
    [InlineData("0.20.2", RuntimeVariant.Full)]
    [InlineData("0.20.2", RuntimeVariant.CpuOnly)]
    [InlineData("1.2.3", RuntimeVariant.Full)]
    [InlineData("0.20.2", RuntimeVariant.Rocm)] // ROCmは先にFull版を取得する
    public async Task DownloadAsync_NotFound_ExceptionCarriesFullDownloadUrl(string version, RuntimeVariant variant)
    {
        RequireWindows();

        var ex = await Assert.ThrowsAsync<RuntimeInstallException>(() =>
            NewDownloader(new StubHandler(_ => null)).DownloadAsync(
                _dir, variant, version, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(UrlFor(version), ex.DownloadUrl);
    }

    [Fact]
    public async Task DownloadAsync_ADownloadFailure_IsWrappedWithTheReason()
    {
        RequireWindows();

        var ex = await Assert.ThrowsAsync<RuntimeInstallException>(() =>
            NewDownloader(new StubHandler(_ => null)).DownloadAsync(
                _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken));

        Assert.StartsWith("Ollamaランタイムのダウンロードに失敗しました: ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DownloadAsync_ADownloadFailure_LeavesNoTemporaryFilesAndNoMarker()
    {
        RequireWindows();

        await Assert.ThrowsAsync<RuntimeInstallException>(() =>
            NewDownloader(new StubHandler(_ => null)).DownloadAsync(
                _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(["runtime"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public async Task DownloadAsync_ACorruptArchive_IsWrappedWithTheReason()
    {
        RequireWindows();

        var ex = await Assert.ThrowsAsync<RuntimeInstallException>(() =>
            NewDownloader(Serving("not a zip"u8.ToArray())).DownloadAsync(
                _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken));

        Assert.StartsWith("アーカイブの展開に失敗しました: ", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DownloadAsync_ACorruptArchive_CarriesTheArchivePath()
    {
        RequireWindows();

        var ex = await Assert.ThrowsAsync<RuntimeInstallException>(() =>
            NewDownloader(Serving("not a zip"u8.ToArray())).DownloadAsync(
                _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(_dir, Path.GetDirectoryName(ex.ArchivePath));
    }

    [Fact]
    public async Task DownloadAsync_ACorruptArchive_LeavesNoTemporaryFilesAndNoMarker()
    {
        RequireWindows();

        await Assert.ThrowsAsync<RuntimeInstallException>(() =>
            NewDownloader(Serving("not a zip"u8.ToArray())).DownloadAsync(
                _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(["runtime"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public async Task DownloadAsync_ACancelledToken_ThrowsTheCancellationUnwrapped()
    {
        RequireWindows();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NewDownloader(Serving(SimpleArchive)).DownloadAsync(
                _dir, RuntimeVariant.Full, Version, cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task DownloadAsync_ACancelledToken_WritesNoMarker()
    {
        RequireWindows();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NewDownloader(Serving(SimpleArchive)).DownloadAsync(
                _dir, RuntimeVariant.Full, Version, cancellationToken: cancellation.Token));

        Assert.False(File.Exists(Path.Combine(_dir, ".version")));
    }
}
