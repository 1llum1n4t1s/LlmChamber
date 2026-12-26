using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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

    /// <summary>CpuOnly 以外は「バージョン:バリアント」の完全一致だけを既存とみなす。CpuOnly の内容は他のバリアントにも含まれるため、バージョンだけで判定する。</summary>
    [Theory]
    [InlineData("0.20.2:Full", RuntimeVariant.Full, true)]
    [InlineData("0.20.2:Full", RuntimeVariant.Rocm, false)]
    [InlineData("0.20.2:CpuOnly", RuntimeVariant.Full, false)]
    [InlineData("0.20.2:Full", RuntimeVariant.CpuOnly, true)]
    [InlineData("0.20.2:Rocm", RuntimeVariant.CpuOnly, true)]
    [InlineData("0.19.0:Full", RuntimeVariant.CpuOnly, false)]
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
        WriteInstalled($"{Version}:CpuOnly");
        StubHandler handler = Serving(SimpleArchive);

        await NewDownloader(handler).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);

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

        // 本体は Range の確認で同じ URL を 2 回要求する。
        Assert.Equal([UrlFor(Version), UrlFor(Version, rocm: true)], handler.Requests.Distinct());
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadAsync_Rocm_WhenTheSecondDownloadDoesNotFinish_KeepsTheInstalledRuntime(bool cancelled)
    {
        RequireWindows();
        WriteInstalled("0.19.0:Full");
        using var cancellation = new CancellationTokenSource();
        var handler = new StubHandler(url =>
        {
            if (url == UrlFor(Version)) return SimpleArchive;
            if (cancelled)
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
            return null;
        });

        Exception? error = await Record.ExceptionAsync(() => NewDownloader(handler).DownloadAsync(
            _dir, RuntimeVariant.Rocm, Version, cancellationToken: cancellation.Token));

        Assert.Equal(cancelled, error is OperationCanceledException);
        Assert.Equal(!cancelled, error is RuntimeInstallException);
        Assert.Equal([".version", "runtime"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).Order().ToArray());
        Assert.Equal("0.19.0:Full", await File.ReadAllTextAsync(Path.Combine(_dir, ".version"), TestContext.Current.CancellationToken));
        Assert.Equal("dummy", await File.ReadAllTextAsync(BinaryPath, TestContext.Current.CancellationToken));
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
            ["ダウンロード開始: ベースランタイム", "ダウンロード開始: ROCmライブラリ"],
            progress.Items.Select(item => item.StatusMessage).Where(message => message.StartsWith("ダウンロード開始", StringComparison.Ordinal)).ToArray());
    }

    /// <summary>ダウンロードURLは「版・OS・アーキテクチャ・バリアント」から組み立てられ、失敗時の例外に完全なURLが載る。</summary>
    [Theory]
    [InlineData("0.20.2", RuntimeVariant.Full)]
    [InlineData("0.20.2", RuntimeVariant.CpuOnly)]
    [InlineData("1.2.3", RuntimeVariant.Full)]
    [InlineData("0.20.2", RuntimeVariant.Rocm)] // ROCmは先に本体を取得する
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

    // --- CUDA を除いた部分取得 ---

    /// <summary>Range 要求に応じるサーバー。本体の範囲は <paramref name="bodyLimit"/> バイトで切れる。</summary>
    private sealed class RangeHandler(byte[] archive, int bodyLimit = int.MaxValue) : HttpMessageHandler
    {
        public long BytesRead { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RangeItemHeaderValue range = Assert.Single(request.Headers.Range!.Ranges);
            // 配布元と同じく、末尾指定（bytes=-N）には応じない。
            if (range.From is not { } from) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotImplemented));

            long to = Math.Min(range.To ?? long.MaxValue, archive.Length - 1);
            int length = (int)(to - from + 1);
            bool isBody = length > 1 && to < archive.Length - 1;
            var body = new CountingStream(
                archive.AsSpan((int)from, isBody ? Math.Min(length, bodyLimit) : length).ToArray(), count => BytesRead += count);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(body) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, archive.Length);
            return Task.FromResult(response);
        }
    }

    private sealed class CountingStream(byte[] content, Action<int> onRead) : MemoryStream(content)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            onRead(read);
            return read;
        }
    }

    private static string Incompressible(int length) =>
        string.Create(length, new Random(1), (span, random) => random.GetItems<char>("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/", span));

    private static readonly string VulkanLibrary = Incompressible(300_000);

    private static readonly byte[] ArchiveWithCuda = Zip(
        ("ollama.exe", "binary"),
        ("lib/ollama/cuda_v13/ggml-cuda.dll", Incompressible(2_000_000)),
        ("lib/ollama/vulkan/ggml-vulkan.dll", VulkanLibrary),
        ("lib/ollama/ggml-base.dll", "base"));

    private string[] RuntimeFiles() =>
        Directory.GetFiles(Path.Combine(_dir, "runtime"), "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(Path.Combine(_dir, "runtime"), path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();

    [Fact]
    public async Task DownloadAsync_CpuOnly_InstallsEverythingExceptCuda()
    {
        RequireWindows();

        await NewDownloader(new RangeHandler(ArchiveWithCuda)).DownloadAsync(
            _dir, RuntimeVariant.CpuOnly, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            ["lib/ollama/ggml-base.dll", "lib/ollama/vulkan/ggml-vulkan.dll", "ollama.exe"],
            RuntimeFiles());
        Assert.Equal(VulkanLibrary, await File.ReadAllTextAsync(
            Path.Combine(_dir, "runtime", "lib", "ollama", "vulkan", "ggml-vulkan.dll"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DownloadAsync_CpuOnly_DoesNotFetchTheCudaLibraries()
    {
        RequireWindows();
        var handler = new RangeHandler(ArchiveWithCuda);

        await NewDownloader(handler).DownloadAsync(
            _dir, RuntimeVariant.CpuOnly, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.InRange(handler.BytesRead, 1, 600_000);
    }

    [Fact]
    public async Task DownloadAsync_CpuOnly_WithoutRangeSupport_FallsBackToTheWholeArchive()
    {
        RequireWindows();

        await NewDownloader(Serving(ArchiveWithCuda)).DownloadAsync(
            _dir, RuntimeVariant.CpuOnly, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("lib/ollama/vulkan/ggml-vulkan.dll", RuntimeFiles());
    }

    [Fact]
    public async Task DownloadAsync_CpuOnly_ATruncatedBody_FailsAndKeepsTheInstalledRuntime()
    {
        RequireWindows();
        WriteInstalled("0.19.0:Full");

        await Assert.ThrowsAsync<RuntimeInstallException>(() =>
            NewDownloader(new RangeHandler(ArchiveWithCuda, bodyLimit: 1000)).DownloadAsync(
                _dir, RuntimeVariant.CpuOnly, Version, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal([".version", "runtime"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).Order().ToArray());
        Assert.Equal("0.19.0:Full", await File.ReadAllTextAsync(Path.Combine(_dir, ".version"), TestContext.Current.CancellationToken));
        Assert.Equal("dummy", await File.ReadAllTextAsync(BinaryPath, TestContext.Current.CancellationToken));
    }

    // --- 配備 ---

    [Fact]
    public async Task DownloadAsync_RemovesTheLibrariesOfThePreviousRuntime()
    {
        RequireWindows();
        WriteInstalled("0.19.0:Full");
        string oldLibrary = Path.Combine(_dir, "runtime", "lib", "ollama", "cuda_v12", "old.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(oldLibrary)!);
        await File.WriteAllTextAsync(oldLibrary, "old", TestContext.Current.CancellationToken);

        await NewDownloader(Serving(Zip(("ollama.exe", "binary"), ("lib/ollama/new.dll", "new")))).DownloadAsync(
            _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["lib/ollama/new.dll", "ollama.exe"], RuntimeFiles());
    }

    [Fact]
    public async Task DownloadAsync_WhileTheRuntimeIsInUse_FailsBeforeDownloadingAndKeepsTheMarker()
    {
        RequireWindows();
        WriteInstalled("0.19.0:Full");
        using var inUse = new FileStream(BinaryPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        StubHandler handler = Serving(SimpleArchive);

        await Assert.ThrowsAsync<RuntimeInstallException>(() =>
            NewDownloader(handler).DownloadAsync(
                _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);

        Assert.Equal("0.19.0:Full", await File.ReadAllTextAsync(Path.Combine(_dir, ".version"), TestContext.Current.CancellationToken));
    }

    private sealed class CallbackProgress(Action<DownloadProgress> onReport) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => onReport(value);
    }

    [Fact]
    public async Task DownloadAsync_WhenTheTemporaryArchiveCannotBeDeleted_StillSucceeds()
    {
        RequireWindows();
        FileStream? scanner = null;
        var progress = new CallbackProgress(item =>
        {
            // ウイルス対策ソフトのように、削除を許さない共有で開いたままにする。
            if (item.StatusMessage!.StartsWith("展開中", StringComparison.Ordinal))
            {
                scanner = new FileStream(
                    Directory.GetFiles(_dir, "download.*").Single(), FileMode.Open, FileAccess.Read, FileShare.Read);
            }
        });

        string path;
        try
        {
            path = await NewDownloader(Serving(SimpleArchive)).DownloadAsync(
                _dir, RuntimeVariant.Full, Version, progress, TestContext.Current.CancellationToken);
        }
        finally
        {
            scanner?.Dispose();
        }

        Assert.NotNull(scanner);
        Assert.Equal("binary", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DownloadAsync_WhenTheRuntimeDirectoryCannotBeCreated_ThrowsRuntimeInstallException()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "runtime"), "file", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<RuntimeInstallException>(() =>
            NewDownloader(Serving(SimpleArchive)).DownloadAsync(
                _dir, RuntimeVariant.Full, Version, cancellationToken: TestContext.Current.CancellationToken));
    }

    private sealed class NeverRespondingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    [Theory]
    [InlineData(RuntimeVariant.CpuOnly)]
    [InlineData(RuntimeVariant.Full)]
    public async Task DownloadAsync_WhenTheHttpClientTimesOut_ThrowsRuntimeInstallException(RuntimeVariant variant)
    {
        using var client = new HttpClient(new NeverRespondingHandler()) { Timeout = TimeSpan.FromMilliseconds(50) };

        await Assert.ThrowsAsync<RuntimeInstallException>(() => new OllamaDownloader(client).DownloadAsync(
            _dir, variant, Version, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExtractAsync_TarZst_ExtractsTheFiles()
    {
        string archivePath = Path.Combine(_dir, "ollama archive.tar.zst");
        await using (var zstd = new ZstandardStream(File.Create(archivePath), CompressionMode.Compress))
        await using (var tar = new TarWriter(zstd))
        {
            await tar.WriteEntryAsync(
                new PaxTarEntry(TarEntryType.RegularFile, "bin/ollama") { DataStream = new MemoryStream("binary"u8.ToArray()) },
                TestContext.Current.CancellationToken);
        }

        string extractDir = Path.Combine(_dir, "extract");
        await OllamaDownloader.ExtractAsync(archivePath, extractDir, OsPlatform.Linux, TestContext.Current.CancellationToken);

        Assert.Equal("binary", await File.ReadAllTextAsync(Path.Combine(extractDir, "bin", "ollama"), TestContext.Current.CancellationToken));
    }
}
