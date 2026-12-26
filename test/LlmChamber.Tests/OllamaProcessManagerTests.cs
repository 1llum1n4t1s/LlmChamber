using LlmChamber.Internal;
using Microsoft.Extensions.Options;
using Xunit;

namespace LlmChamber.Tests;

public sealed class OllamaProcessManagerTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"llmchamber-test-{Guid.NewGuid():N}");
    private readonly List<OllamaProcessManager> _managers = [];
    private readonly List<FakeHealthServer> _servers = [];

    public OllamaProcessManagerTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (OllamaProcessManager manager in _managers) manager.Dispose();
        foreach (FakeHealthServer server in _servers) await server.DisposeAsync();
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

    private string CacheDirectory => Path.Combine(_dir, "cache");

    private OllamaProcessManager NewManager(
        TimeSpan? startupTimeout = null, string? sharedModelDirectory = null)
    {
        var manager = new OllamaProcessManager(Options.Create(new LlmChamberOptions
        {
            CacheDirectory = CacheDirectory,
            SharedModelDirectory = sharedModelDirectory,
            StartupTimeout = startupTimeout ?? TimeSpan.FromSeconds(10),
        }));
        _managers.Add(manager);
        return manager;
    }

    private FakeHealthServer Serve(OllamaProcessManager manager, Func<int, int?> respond, int ignoredPort = 0)
    {
        var server = new FakeHealthServer(manager, respond, ignoredPort);
        _servers.Add(server);
        return server;
    }

    private FakeHealthServer ServeHealthy(OllamaProcessManager manager, int ignoredPort = 0) =>
        Serve(manager, _ => 200, ignoredPort);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 1000 && !condition(); i++)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private async Task<string[]> ReadFileLinesAsync(string name)
    {
        string path = Path.Combine(_dir, name);
        int expectedLines = name == "env.txt" ? 2 : 1;
        string[] lines = [];
        // 読み取りが子プロセスの追記（>>）を妨げないよう、書き込みを許す共有で開く。
        await WaitUntilAsync(() =>
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
            catch (IOException)
            {
                return false;
            }

            return lines.Length >= expectedLines;
        });
        return lines;
    }

    private string AliveLock => Path.Combine(_dir, "alive.lock");

    private static bool IsHeldOpen(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static void RequireWindows() =>
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "子プロセスの生存を、開いたままのファイルで確かめる手段は Windows だけ。");

    private async Task<OllamaProcessManager> StartServingAsync(string? sharedModelDirectory = null)
    {
        OllamaProcessManager manager = NewManager(sharedModelDirectory: sharedModelDirectory);
        ServeHealthy(manager);
        await manager.StartAsync(FakeOllama.Serving(_dir), TestContext.Current.CancellationToken);
        return manager;
    }

    // --- 状態 ---

    [Fact]
    public void IsRunning_BeforeStart_IsFalse()
    {
        OllamaProcessManager manager = NewManager();

        Assert.False(manager.IsRunning);
    }

    [Fact]
    public async Task StartAsync_WhenTheServerBecomesHealthy_IsRunning()
    {
        OllamaProcessManager manager = await StartServingAsync();

        Assert.True(manager.IsRunning);
    }

    [Fact]
    public async Task StartAsync_ExposesTheBaseUrlOfTheChosenPort()
    {
        OllamaProcessManager manager = await StartServingAsync();

        Assert.Equal($"http://localhost:{manager.Port}", manager.BaseUrl);
    }

    [Fact]
    public async Task StartAsync_StartsTheBinaryWithTheServeArgument()
    {
        await StartServingAsync();

        Assert.Equal(["serve"], await ReadFileLinesAsync("args.txt"));
    }

    [Fact]
    public async Task StartAsync_PassesTheHostAndTheDefaultModelDirectoryToTheProcess()
    {
        OllamaProcessManager manager = await StartServingAsync();

        Assert.Equal(
            [$"localhost:{manager.Port}", Path.Combine(CacheDirectory, "models")],
            await ReadFileLinesAsync("env.txt"));
    }

    [Fact]
    public async Task StartAsync_WithASharedModelDirectory_PassesItAsTheModelDirectory()
    {
        string shared = Path.Combine(_dir, "shared-models");

        OllamaProcessManager manager = await StartServingAsync(shared);

        Assert.Equal([$"localhost:{manager.Port}", shared], await ReadFileLinesAsync("env.txt"));
    }

    [Fact]
    public async Task StartAsync_CreatesTheModelDirectory()
    {
        string shared = Path.Combine(_dir, "shared-models");

        await StartServingAsync(shared);

        Assert.True(Directory.Exists(shared));
    }

    [Fact]
    public async Task StartAsync_WhenAlreadyRunning_KeepsTheSamePort()
    {
        OllamaProcessManager manager = await StartServingAsync();
        int port = manager.Port;

        await manager.StartAsync(FakeOllama.Serving(_dir), TestContext.Current.CancellationToken);

        Assert.Equal(port, manager.Port);
    }

    // --- 起動の失敗 ---

    [Fact]
    public async Task StartAsync_WhenTheProcessCrashes_ReportsTheExitCode()
    {
        OllamaProcessManager manager = NewManager();
        Serve(manager, _ => 503);

        ProcessStartException exception = await Assert.ThrowsAsync<ProcessStartException>(
            () => manager.StartAsync(FakeOllama.Crashing(_dir, "boom", 3), TestContext.Current.CancellationToken));

        Assert.Equal("Ollamaプロセスがクラッシュしました (exit code: 3)。", exception.Message);
    }

    [Fact]
    public async Task StartAsync_WhenTheProcessCrashes_CarriesTheStandardError()
    {
        OllamaProcessManager manager = NewManager();
        Serve(manager, _ => 503);

        ProcessStartException exception = await Assert.ThrowsAsync<ProcessStartException>(
            () => manager.StartAsync(FakeOllama.Crashing(_dir, "boom", 3), TestContext.Current.CancellationToken));

        Assert.Equal("boom", exception.StandardError);
    }

    [Fact]
    public async Task StartAsync_WhenTheProcessCrashes_IsNotRunning()
    {
        OllamaProcessManager manager = NewManager();
        Serve(manager, _ => 503);

        await Assert.ThrowsAsync<ProcessStartException>(
            () => manager.StartAsync(FakeOllama.Crashing(_dir, "boom", 3), TestContext.Current.CancellationToken));

        Assert.False(manager.IsRunning);
    }

    [Fact]
    public async Task StartAsync_WhenTheProcessCrashesWithALotOfOutput_KeepsOnlyTheFirst64KiBOfStandardError()
    {
        OllamaProcessManager manager = NewManager();
        Serve(manager, _ => 503);

        ProcessStartException exception = await Assert.ThrowsAsync<ProcessStartException>(
            () => manager.StartAsync(FakeOllama.Flooding(_dir, lines: 800, lineLength: 100), TestContext.Current.CancellationToken));

        Assert.Equal(64 * 1024, exception.StandardError!.Length);
    }

    [Fact]
    public async Task StartAsync_WhenTheHealthCheckTimesOut_ReportsTheTimeout()
    {
        OllamaProcessManager manager = NewManager(TimeSpan.FromMilliseconds(200));
        Serve(manager, _ => 503);

        ProcessStartException exception = await Assert.ThrowsAsync<ProcessStartException>(
            () => manager.StartAsync(FakeOllama.Hanging(_dir, "starting-up"), TestContext.Current.CancellationToken));

        Assert.Equal(
            $"Ollamaプロセスのヘルスチェックがタイムアウトしました ({TimeSpan.FromMilliseconds(200).TotalSeconds}秒)。",
            exception.Message);
    }

    [Fact]
    public async Task StartAsync_WhenTheHealthCheckTimesOut_CarriesTheStandardErrorSoFar()
    {
        OllamaProcessManager manager = NewManager(TimeSpan.FromMilliseconds(500));
        Serve(manager, _ => 503);

        ProcessStartException exception = await Assert.ThrowsAsync<ProcessStartException>(
            () => manager.StartAsync(FakeOllama.Hanging(_dir, "starting-up"), TestContext.Current.CancellationToken));

        Assert.Equal("starting-up", exception.StandardError);
    }

    [Fact]
    public async Task StartAsync_WhenTheHealthCheckTimesOut_StopsTheProcess()
    {
        RequireWindows();
        OllamaProcessManager manager = NewManager(TimeSpan.FromSeconds(5));
        Serve(manager, _ => 503);
        string script = ShellChild.WriteScript(
            _dir, "ollama-locking",
            "> \"%~dp0alive.lock\" ping -n 30 127.0.0.1", "exec sleep 30");

        Task start = manager.StartAsync(script, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => IsHeldOpen(AliveLock) || start.IsCompleted);
        bool wasAlive = IsHeldOpen(AliveLock);
        await Assert.ThrowsAsync<ProcessStartException>(() => start);
        await WaitUntilAsync(() => !IsHeldOpen(AliveLock));

        Assert.Equal((true, false), (wasAlive, IsHeldOpen(AliveLock)));
    }

    [Fact]
    public async Task StartAsync_AfterAFailedStart_CanStartAgain()
    {
        OllamaProcessManager manager = NewManager(TimeSpan.FromMilliseconds(200));
        Serve(manager, _ => 503);
        await Assert.ThrowsAsync<ProcessStartException>(
            () => manager.StartAsync(FakeOllama.Hanging(_dir, "starting-up"), TestContext.Current.CancellationToken));
        ServeHealthy(manager, ignoredPort: manager.Port);

        await manager.StartAsync(FakeOllama.Serving(_dir), TestContext.Current.CancellationToken);

        Assert.True(manager.IsRunning);
    }

    [Fact]
    public async Task StartAsync_WhenTheServerAnswersNotReadyFirst_PollsAgain()
    {
        OllamaProcessManager manager = NewManager();
        FakeHealthServer server = Serve(manager, request => request == 0 ? 503 : 200);

        await manager.StartAsync(FakeOllama.Serving(_dir), TestContext.Current.CancellationToken);

        Assert.Equal(2, server.Requests);
    }

    [Fact]
    public async Task StartAsync_WhenTheFirstConnectionIsDropped_PollsAgain()
    {
        OllamaProcessManager manager = NewManager();
        FakeHealthServer server = Serve(manager, request => request == 0 ? null : 200);

        await manager.StartAsync(FakeOllama.Serving(_dir), TestContext.Current.CancellationToken);

        Assert.Equal(2, server.Requests);
    }

    [Fact]
    public async Task StartAsync_WhenCancelledWhileWaiting_ThrowsTheCancellation()
    {
        OllamaProcessManager manager = NewManager();
        Serve(manager, _ => 503);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(100);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.StartAsync(FakeOllama.Hanging(_dir, "starting-up"), cancellation.Token));
    }

    [Fact]
    public async Task StartAsync_WhenCancelledWhileWaiting_IsNotRunning()
    {
        OllamaProcessManager manager = NewManager();
        Serve(manager, _ => 503);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.StartAsync(FakeOllama.Hanging(_dir, "starting-up"), cancellation.Token));

        Assert.False(manager.IsRunning);
    }

    [Fact]
    public async Task StartAsync_WithACancelledToken_ThrowsBeforeStartingAnything()
    {
        OllamaProcessManager manager = NewManager();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.StartAsync(FakeOllama.Serving(_dir), cancellation.Token));
    }

    [Fact]
    public async Task StartAsync_WithACancelledToken_ChoosesNoPort()
    {
        OllamaProcessManager manager = NewManager();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.StartAsync(FakeOllama.Serving(_dir), cancellation.Token));

        Assert.Equal(0, manager.Port);
    }

    // --- 起動できない実行ファイル ---

    [Fact]
    public async Task StartAsync_WhenTheBinaryCannotBeStarted_ThrowsTheStartFailure()
    {
        OllamaProcessManager manager = NewManager();

        await Assert.ThrowsAsync<ProcessStartException>(
            () => manager.StartAsync(Path.Combine(_dir, "missing-ollama"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StartAsync_WhenTheBinaryCannotBeStarted_IsNotRunning()
    {
        OllamaProcessManager manager = NewManager();
        await Assert.ThrowsAsync<ProcessStartException>(
            () => manager.StartAsync(Path.Combine(_dir, "missing-ollama"), TestContext.Current.CancellationToken));

        Assert.False(manager.IsRunning);
    }

    [Fact]
    public async Task StartAsync_AfterTheBinaryCouldNotBeStarted_CanStartAgain()
    {
        OllamaProcessManager manager = NewManager();
        await Assert.ThrowsAsync<ProcessStartException>(
            () => manager.StartAsync(Path.Combine(_dir, "missing-ollama"), TestContext.Current.CancellationToken));
        ServeHealthy(manager, ignoredPort: manager.Port);

        await manager.StartAsync(FakeOllama.Serving(_dir), TestContext.Current.CancellationToken);

        Assert.True(manager.IsRunning);
    }

    // --- 起動待ちの間の停止と破棄 ---

    [Fact]
    public async Task IsRunning_BeforeTheHealthCheckPasses_IsFalse()
    {
        OllamaProcessManager manager = NewManager();
        bool? isRunning = null;
        Serve(manager, request =>
        {
            if (request > 0) return 200;
            isRunning = manager.IsRunning;
            return 503;
        });

        await manager.StartAsync(FakeOllama.Serving(_dir), TestContext.Current.CancellationToken);

        Assert.False(isRunning);
    }

    [Fact]
    public async Task StartAsync_WhenDisposedWhileWaiting_ThrowsObjectDisposed()
    {
        OllamaProcessManager manager = NewManager();
        Serve(manager, _ =>
        {
            manager.Dispose();
            return 503;
        });

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => manager.StartAsync(FakeOllama.Serving(_dir), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StartAsync_WhenStoppedWhileWaiting_ThrowsAndIsNotRunning()
    {
        OllamaProcessManager manager = NewManager();
        Task stop = Task.CompletedTask;
        Serve(manager, _ =>
        {
            stop = manager.StopAsync();
            return 200;
        });

        await Assert.ThrowsAsync<ProcessStartException>(
            () => manager.StartAsync(FakeOllama.Serving(_dir), TestContext.Current.CancellationToken));
        await stop;

        Assert.False(manager.IsRunning);
    }

    // --- 停止と破棄 ---

    [Fact]
    public async Task StopAsync_StopsTheProcess()
    {
        RequireWindows();
        OllamaProcessManager manager = await StartServingAsync();
        await WaitUntilAsync(() => IsHeldOpen(AliveLock));

        await manager.StopAsync();
        await WaitUntilAsync(() => !IsHeldOpen(AliveLock));

        Assert.False(IsHeldOpen(AliveLock));
    }

    [Fact]
    public async Task StopAsync_MakesIsRunningFalse()
    {
        OllamaProcessManager manager = await StartServingAsync();

        await manager.StopAsync();

        Assert.False(manager.IsRunning);
    }

    [Fact]
    public async Task StopAsync_BeforeStart_DoesNotThrow()
    {
        OllamaProcessManager manager = NewManager();

        Exception? thrown = await Record.ExceptionAsync(() => manager.StopAsync());

        Assert.Null(thrown);
    }

    [Fact]
    public async Task StopAsync_AfterDispose_DoesNotThrow()
    {
        OllamaProcessManager manager = NewManager();
        manager.Dispose();

        Exception? thrown = await Record.ExceptionAsync(() => manager.StopAsync());

        Assert.Null(thrown);
    }

    [Fact]
    public async Task StopAsync_CalledTwice_DoesNotThrow()
    {
        OllamaProcessManager manager = await StartServingAsync();
        await manager.StopAsync();

        await manager.StopAsync();

        Assert.False(manager.IsRunning);
    }

    [Fact]
    public async Task StartAsync_AfterStop_StartsANewProcess()
    {
        OllamaProcessManager manager = await StartServingAsync();
        int firstPort = manager.Port;
        await manager.StopAsync();
        ServeHealthy(manager, ignoredPort: firstPort);

        await manager.StartAsync(FakeOllama.Serving(_dir), TestContext.Current.CancellationToken);

        Assert.True(manager.IsRunning);
    }

    [Fact]
    public async Task Dispose_StopsTheProcess()
    {
        RequireWindows();
        OllamaProcessManager manager = await StartServingAsync();
        await WaitUntilAsync(() => IsHeldOpen(AliveLock));

        manager.Dispose();
        await WaitUntilAsync(() => !IsHeldOpen(AliveLock));

        Assert.False(IsHeldOpen(AliveLock));
    }

    [Fact]
    public async Task DisposeAsync_StopsTheProcess()
    {
        RequireWindows();
        OllamaProcessManager manager = await StartServingAsync();
        await WaitUntilAsync(() => IsHeldOpen(AliveLock));

        await manager.DisposeAsync();
        await WaitUntilAsync(() => !IsHeldOpen(AliveLock));

        Assert.False(IsHeldOpen(AliveLock));
    }

    [Fact]
    public async Task Dispose_MakesIsRunningFalse()
    {
        OllamaProcessManager manager = await StartServingAsync();

        manager.Dispose();

        Assert.False(manager.IsRunning);
    }

    [Fact]
    public async Task Dispose_CalledTwice_DoesNotThrow()
    {
        OllamaProcessManager manager = await StartServingAsync();
        manager.Dispose();

        manager.Dispose();

        Assert.False(manager.IsRunning);
    }

    [Fact]
    public async Task StartAsync_AfterDispose_ThrowsObjectDisposed()
    {
        OllamaProcessManager manager = NewManager();
        await manager.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => manager.StartAsync(FakeOllama.Serving(_dir), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StartAsync_WhenTheModelDirectoryCannotBeCreated_ThrowsProcessStartException()
    {
        string blocked = Path.Combine(_dir, "models");
        await File.WriteAllTextAsync(blocked, "file", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ProcessStartException>(() =>
            NewManager(sharedModelDirectory: blocked).StartAsync("ollama", TestContext.Current.CancellationToken));
    }
}
