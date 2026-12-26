using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LlmChamber.Internal;
using Microsoft.Extensions.Options;
using Xunit;

namespace LlmChamber.Tests;

/// <summary>起動済みの偽 ollama プロセスを持つ <see cref="OllamaProcessManager"/>。クラス内のテストで共有する。</summary>
public sealed class RunningOllamaFixture : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
    private FakeHealthServer? _server;

    internal OllamaProcessManager Manager { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        Manager = new OllamaProcessManager(Options.Create(new LlmChamberOptions
        {
            CacheDirectory = Path.Combine(_dir, "cache"),
        }));
        _server = FakeHealthServer.Healthy(Manager);
        await Manager.StartAsync(FakeOllama.Serving(_dir));
    }

    public async ValueTask DisposeAsync()
    {
        Manager.Dispose();
        if (_server is not null) await _server.DisposeAsync();
        for (int attempt = 0; attempt < 100 && Directory.Exists(_dir); attempt++)
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 終了処理中の実行ファイルは、削除がアクセス拒否になることがある。
                await Task.Delay(10);
            }
        }
    }
}

public sealed class RuntimeManagerTests : IClassFixture<RunningOllamaFixture>, IDisposable
{
    private const string TagsPath = "/api/tags";
    private const string PullPath = "/api/pull";

    private readonly RunningOllamaFixture _running;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
    private readonly List<OllamaProcessManager> _managers = [];

    public RuntimeManagerTests(RunningOllamaFixture running)
    {
        _running = running;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        foreach (OllamaProcessManager manager in _managers) manager.Dispose();
        for (int attempt = 0; attempt < 100 && Directory.Exists(_dir); attempt++)
        {
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 終了処理中の実行ファイルは、削除がアクセス拒否になることがある。
                Thread.Sleep(10);
            }
        }
    }

    private sealed record Request(string Method, string Path, string Body);

    private sealed class ApiStub(Func<Request, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Request> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var seen = new Request(request.Method.Method, request.RequestUri!.AbsolutePath, body);
            Requests.Add(seen);
            HttpResponseMessage response = respond(seen);
            response.RequestMessage = request;
            return response;
        }
    }

    private sealed class ListProgress : IProgress<DownloadProgress>
    {
        public List<DownloadProgress> Items { get; } = [];

        public void Report(DownloadProgress value) => Items.Add(value);
    }

    private sealed class CanceledHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromCanceled<HttpResponseMessage>(new CancellationToken(canceled: true));
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string Tags(params string[] names) =>
        "{\"models\":[" + string.Join(",", names.Select(name => $"{{\"name\":\"{name}\"}}")) + "]}";

    private static HttpResponseMessage Ok(Request request) =>
        request.Path == TagsPath ? Json(Tags()) : Json("{\"status\":\"success\"}");

    private OllamaProcessManager NotRunning()
    {
        var manager = new OllamaProcessManager(Options.Create(MakeOptions()));
        _managers.Add(manager);
        return manager;
    }

    private LlmChamberOptions MakeOptions() => new()
    {
        CacheDirectory = _dir,
        RuntimeVariant = RuntimeVariant.CpuOnly,
        AutoDownloadRuntime = false,
    };

    private RuntimeManager NewManager(OllamaProcessManager processManager, HttpMessageHandler api) =>
        new(
            new OllamaDownloader(new HttpClient()),
            new OllamaApiClient(new HttpClient(api) { BaseAddress = new Uri("http://localhost:1") }),
            processManager,
            Options.Create(MakeOptions()));

    private RuntimeManager Running(HttpMessageHandler api) => NewManager(_running.Manager, api);

    private void WriteMarker(string marker) => File.WriteAllText(Path.Combine(_dir, ".version"), marker);

    // --- GetRuntimeVersionAsync ---

    [Fact]
    public async Task GetRuntimeVersionAsync_WhenRunning_ReturnsTheVersionFromTheApi()
    {
        var api = new ApiStub(_ => Json("{\"version\":\"0.5.1\"}"));

        string? version = await Running(api).GetRuntimeVersionAsync(TestContext.Current.CancellationToken);

        Assert.Equal("0.5.1", version);
    }

    [Fact]
    public async Task GetRuntimeVersionAsync_WhenRunning_AsksTheVersionEndpoint()
    {
        var api = new ApiStub(_ => Json("{\"version\":\"0.5.1\"}"));

        await Running(api).GetRuntimeVersionAsync(TestContext.Current.CancellationToken);

        Assert.Equal([new Request("GET", "/api/version", "")], api.Requests);
    }

    [Fact]
    public async Task GetRuntimeVersionAsync_WhenTheApiFails_FallsBackToTheCachedVersion()
    {
        WriteMarker("0.20.2:Full");
        var api = new ApiStub(_ => Json("{}", HttpStatusCode.InternalServerError));

        string? version = await Running(api).GetRuntimeVersionAsync(TestContext.Current.CancellationToken);

        Assert.Equal("0.20.2", version);
    }

    [Fact]
    public async Task GetRuntimeVersionAsync_WhenTheApiThrows_FallsBackToTheCachedVersion()
    {
        WriteMarker("0.20.2:Full");
        var api = new ApiStub(_ => throw new HttpRequestException("down"));

        string? version = await Running(api).GetRuntimeVersionAsync(TestContext.Current.CancellationToken);

        Assert.Equal("0.20.2", version);
    }

    [Fact]
    public async Task GetRuntimeVersionAsync_WhenTheApiFailsAndNothingIsCached_ReturnsNull()
    {
        var api = new ApiStub(_ => Json("{}", HttpStatusCode.InternalServerError));

        Assert.Null(await Running(api).GetRuntimeVersionAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetRuntimeVersionAsync_WhenTheApiRequestIsCancelled_PropagatesTheCancellation()
    {
        WriteMarker("0.20.2:Full");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Running(new CanceledHandler()).GetRuntimeVersionAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetRuntimeVersionAsync_WhenNotRunning_DoesNotCallTheApi()
    {
        WriteMarker("0.20.2:Full");
        var api = new ApiStub(_ => Json("{\"version\":\"9.9.9\"}"));

        await NewManager(NotRunning(), api).GetRuntimeVersionAsync(TestContext.Current.CancellationToken);

        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData("0.20.2:Full", "0.20.2")]
    [InlineData("0.20.2", "0.20.2")]
    [InlineData("  0.20.2:Rocm\r\n", "0.20.2")]
    [InlineData(":Full", "")]
    [InlineData("", "")]
    public async Task GetRuntimeVersionAsync_WhenNotRunning_ReadsTheVersionPartOfTheMarker(string marker, string expected)
    {
        WriteMarker(marker);

        string? version = await NewManager(NotRunning(), new ApiStub(Ok)).GetRuntimeVersionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(expected, version);
    }

    [Fact]
    public async Task GetRuntimeVersionAsync_WhenNotRunningAndNothingIsCached_ReturnsNull()
    {
        Assert.Null(await NewManager(NotRunning(), new ApiStub(Ok)).GetRuntimeVersionAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetRuntimeVersionAsync_WhenNotRunning_ObservesACancelledToken()
    {
        WriteMarker("0.20.2:Full");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => NewManager(NotRunning(), new ApiStub(Ok)).GetRuntimeVersionAsync(cancellation.Token));
    }

    // --- EnsureModelAsync ---

    private static string Pull(params string[] chunks) => string.Join("\n", chunks) + "\n";

    private static HttpResponseMessage Streaming(string ndjson) =>
        new(HttpStatusCode.OK) { Content = new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson") };

    private static ApiStub Installed(params string[] names) =>
        new(request => request.Path == TagsPath ? Json(Tags(names)) : Streaming(Pull("{\"status\":\"success\"}")));

    [Theory]
    [InlineData("llama3:8b", "llama3:8b")]
    [InlineData("llama3", "llama3:latest")]
    [InlineData("llama3:latest", "llama3")]
    [InlineData("LLAMA3:8B", "llama3:8b")]
    public async Task EnsureModelAsync_WhenTheModelIsInstalled_DoesNotPull(string requested, string installed)
    {
        ApiStub api = Installed(installed);

        await Running(api).EnsureModelAsync(requested, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([TagsPath], api.Requests.Select(request => request.Path).ToArray());
    }

    [Theory]
    [InlineData("llama3:8b", "llama3:70b")]
    [InlineData("llama3:8b", "llama3")]
    [InlineData("llama3", "llama3:8b")]
    [InlineData("llama3", "llama31")]
    public async Task EnsureModelAsync_WhenAnotherModelIsInstalled_Pulls(string requested, string installed)
    {
        ApiStub api = Installed(installed);

        await Running(api).EnsureModelAsync(requested, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([TagsPath, PullPath], api.Requests.Select(request => request.Path).ToArray());
    }

    [Fact]
    public async Task EnsureModelAsync_WithoutInstalledModels_PullsTheRequestedTag()
    {
        ApiStub api = Installed();

        await Running(api).EnsureModelAsync("custom:tag", cancellationToken: TestContext.Current.CancellationToken);

        using JsonDocument body = JsonDocument.Parse(api.Requests.Single(request => request.Path == PullPath).Body);
        Assert.Equal("custom:tag", body.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task EnsureModelAsync_WithAPresetId_PullsThePresetTag()
    {
        ModelPreset preset = OllamaModels.Presets[0];
        ApiStub api = Installed();

        await Running(api).EnsureModelAsync(preset.Id, cancellationToken: TestContext.Current.CancellationToken);

        using JsonDocument body = JsonDocument.Parse(api.Requests.Single(request => request.Path == PullPath).Body);
        Assert.Equal(preset.OllamaTag, body.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task EnsureModelAsync_WithAPresetId_AcceptsTheInstalledPresetTag()
    {
        ModelPreset preset = OllamaModels.Presets[0];
        ApiStub api = Installed(preset.OllamaTag);

        await Running(api).EnsureModelAsync(preset.Id, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([TagsPath], api.Requests.Select(request => request.Path).ToArray());
    }

    [Fact]
    public async Task EnsureModelAsync_ReportsThePullProgress()
    {
        var progress = new ListProgress();
        var api = new ApiStub(request => request.Path == TagsPath
            ? Json(Tags())
            : Streaming(Pull(
                "{\"status\":\"pulling manifest\"}",
                "{\"status\":\"downloading\",\"total\":200,\"completed\":50}",
                "{\"status\":\"success\"}")));

        await Running(api).EnsureModelAsync("m:1", progress, TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                new DownloadProgress(0, null, null, "pulling manifest"),
                new DownloadProgress(50, 200, 25.0, "downloading"),
                new DownloadProgress(0, null, null, "success"),
            ],
            progress.Items);
    }

    [Fact]
    public async Task EnsureModelAsync_ACompletedWithoutATotal_IsReportedWithoutBytes()
    {
        var progress = new ListProgress();
        var api = new ApiStub(request => request.Path == TagsPath
            ? Json(Tags())
            : Streaming(Pull("{\"status\":\"verifying\",\"completed\":50}", "{\"status\":\"success\"}")));

        await Running(api).EnsureModelAsync("m:1", progress, TestContext.Current.CancellationToken);

        Assert.Equal(new DownloadProgress(0, null, null, "verifying"), progress.Items[0]);
    }

    [Fact]
    public async Task EnsureModelAsync_WithoutAProgressObserver_Completes()
    {
        ApiStub api = Installed();

        await Running(api).EnsureModelAsync("m:1", progress: null, TestContext.Current.CancellationToken);

        Assert.Equal(2, api.Requests.Count);
    }

    [Fact]
    public async Task EnsureModelAsync_WhenThePullStreamEndsWithoutSuccess_Throws()
    {
        var api = new ApiStub(request => request.Path == TagsPath
            ? Json(Tags())
            : Streaming(Pull("{\"status\":\"downloading\",\"total\":2,\"completed\":1}")));

        await Assert.ThrowsAsync<OllamaApiException>(
            () => Running(api).EnsureModelAsync("m:1", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EnsureModelAsync_WhenListingModelsFails_ThrowsTheApiError()
    {
        var api = new ApiStub(_ => Json("{\"error\":\"boom\"}", HttpStatusCode.InternalServerError));

        await Assert.ThrowsAsync<OllamaApiException>(
            () => Running(api).EnsureModelAsync("m:1", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EnsureModelAsync_WhenListingModelsFails_DoesNotPull()
    {
        var api = new ApiStub(_ => Json("{\"error\":\"boom\"}", HttpStatusCode.InternalServerError));
        await Assert.ThrowsAsync<OllamaApiException>(
            () => Running(api).EnsureModelAsync("m:1", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal([TagsPath], api.Requests.Select(request => request.Path).ToArray());
    }

    [Fact]
    public async Task EnsureModelAsync_WithACancelledToken_ThrowsTheCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Running(Installed()).EnsureModelAsync("m:1", cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task EnsureModelAsync_WhenTheRuntimeIsMissing_ThrowsRuntimeNotFound()
    {
        var api = new ApiStub(Ok);

        await Assert.ThrowsAsync<RuntimeNotFoundException>(
            () => NewManager(NotRunning(), api).EnsureModelAsync("m:1", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EnsureModelAsync_WhenTheRuntimeIsMissing_DoesNotCallTheApi()
    {
        var api = new ApiStub(Ok);
        await Assert.ThrowsAsync<RuntimeNotFoundException>(
            () => NewManager(NotRunning(), api).EnsureModelAsync("m:1", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task EnsureModelAsync_WhenNotRunning_StartsTheRuntimeAndTalksToItsPort()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "偽のランタイムに使う waitfor.exe は Windows だけにある。");
        Directory.CreateDirectory(Path.Combine(_dir, "runtime"));
        File.Copy(
            Path.Combine(Environment.SystemDirectory, "waitfor.exe"),
            Path.Combine(_dir, "runtime", "ollama.exe"));
        WriteMarker($"{OllamaDownloader.DefaultOllamaVersion}:CpuOnly");
        OllamaProcessManager processManager = NotRunning();
        await using FakeHealthServer server = FakeHealthServer.Healthy(processManager);
        var observed = new List<Uri>();
        var apiClient = new OllamaApiClient(new HttpClient(new UriRecorder(Installed("m:1"), observed)) { BaseAddress = new Uri("http://localhost:1") });
        var manager = new RuntimeManager(
            new OllamaDownloader(new HttpClient()), apiClient, processManager, Options.Create(MakeOptions()));

        await manager.EnsureModelAsync("m:1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal($"http://localhost:{processManager.Port}/api/tags", observed.Single().ToString());
    }

    // --- GetCacheSizeBytesAsync ---

    private RuntimeManager CacheManager(string cacheDirectory) =>
        new(
            new OllamaDownloader(new HttpClient()),
            new OllamaApiClient(new HttpClient()),
            NotRunning(),
            Options.Create(new LlmChamberOptions { CacheDirectory = cacheDirectory }));

    [Fact]
    public async Task GetCacheSizeBytesAsync_WithAnEmptyDirectory_ReturnsZero()
    {
        long size = await CacheManager(_dir).GetCacheSizeBytesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0L, size);
    }

    [Fact]
    public async Task GetCacheSizeBytesAsync_WithAMissingDirectory_ReturnsZero()
    {
        long size = await CacheManager(Path.Combine(_dir, "missing"))
            .GetCacheSizeBytesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0L, size);
    }

    [Fact]
    public async Task GetCacheSizeBytesAsync_AddsUpFilesInNestedDirectories()
    {
        string subDirectory = Path.Combine(_dir, "sub1", "sub2");
        Directory.CreateDirectory(subDirectory);
        await File.WriteAllTextAsync(Path.Combine(_dir, "root.bin"), "12345", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(subDirectory, "nested.bin"), "abcdefghij", TestContext.Current.CancellationToken);

        long size = await CacheManager(_dir).GetCacheSizeBytesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(15L, size);
    }

    [Fact]
    public async Task GetCacheSizeBytesAsync_WithACancelledToken_ThrowsTheCancellation()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "file.bin"), "x", TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CacheManager(_dir).GetCacheSizeBytesAsync(cts.Token));
    }

    private sealed class UriRecorder(HttpMessageHandler inner, List<Uri> uris) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            uris.Add(request.RequestUri!);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
