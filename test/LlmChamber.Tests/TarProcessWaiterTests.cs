using System.Diagnostics;
using LlmChamber.Internal;
using Xunit;

namespace LlmChamber.Tests;

public class TarProcessWaiterTests
{
    private sealed record Failure(int ExitCode, string StandardError);

    private sealed class FailureException(Failure failure) : Exception("tar failed")
    {
        public Failure Failure { get; } = failure;
    }

    private static Func<int, string, Exception> RecordFailure(List<Failure> failures) =>
        (exitCode, error) =>
        {
            var failure = new Failure(exitCode, error);
            failures.Add(failure);
            return new FailureException(failure);
        };

    [Fact]
    public async Task WaitAsync_ASuccessfulExit_CompletesWithoutBuildingAFailure()
    {
        var failures = new List<Failure>();
        using Process process = Process.Start(ShellChild.Silent(redirectStandardOutput: false))!;

        await TarProcessWaiter.WaitAsync(process, RecordFailure(failures), TestContext.Current.CancellationToken);

        Assert.Empty(failures);
    }

    [Fact]
    public async Task WaitAsync_ANonZeroExit_ThrowsTheCreatedFailureWithExitCodeAndStandardError()
    {
        using Process process = Process.Start(ShellChild.Exit(7, "tar-test-error", redirectStandardOutput: false))!;

        FailureException exception = await Assert.ThrowsAsync<FailureException>(
            () => TarProcessWaiter.WaitAsync(process, RecordFailure([]), TestContext.Current.CancellationToken));

        Assert.Equal(new Failure(7, ShellChild.Line("tar-test-error")), exception.Failure);
    }

    [Fact]
    public async Task WaitAsync_ALotOfStandardError_IsFullyCollectedWithoutStalling()
    {
        const int lines = 400;
        const string text = "stderr-filler-line-stderr-filler-line-stderr-filler-line";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using Process process = Process.Start(ShellChild.FloodStandardError(lines, text, exitCode: 1, redirectStandardOutput: false))!;

        FailureException exception = await Assert.ThrowsAsync<FailureException>(
            () => TarProcessWaiter.WaitAsync(process, RecordFailure([]), timeout.Token));

        Assert.Equal(
            new Failure(1, string.Concat(Enumerable.Repeat(ShellChild.Line(text), lines))),
            exception.Failure);
    }

    [Fact]
    public async Task WaitAsync_Cancellation_KillsTheProcessAndRethrowsTheCancellation()
    {
        var failures = new List<Failure>();
        using var cancellation = new CancellationTokenSource();
        using Process process = Process.Start(ShellChild.Hang(redirectStandardOutput: false))!;
        cancellation.Cancel();

        Task wait = TarProcessWaiter.WaitAsync(process, RecordFailure(failures), cancellation.Token);
        // Kill しないと、子プロセスが自然に終わる（約 30 秒）まで待つことになる。
        Task finished = await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        if (!process.HasExited) process.Kill(entireProcessTree: true);

        Assert.Same(wait, finished);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Empty(failures);
    }
}
