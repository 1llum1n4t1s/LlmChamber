using System.ComponentModel;
using System.Diagnostics;
using LlmChamber.Internal;
using Xunit;

namespace LlmChamber.Tests;

public class ProcessRunnerTests
{
    private static readonly Func<string, Exception, Exception> CreateException = (reason, ex) => new InvalidOperationException(reason, ex);

    [Fact]
    public async Task RunAsync_ASilentSuccess()
    {
        var result = await ProcessRunner.RunAsync(
            ShellChild.Silent(), CreateException, stdinWriter: null, TestContext.Current.CancellationToken);

        Assert.Equal((0, ""), result);
    }

    [Fact]
    public async Task RunAsync_NonZeroExit_ReturnsExitCodeAndStandardError()
    {
        var result = await ProcessRunner.RunAsync(
            ShellChild.Exit(7, "runner-error"), CreateException, stdinWriter: null, TestContext.Current.CancellationToken);

        Assert.Equal((7, ShellChild.Line("runner-error")), result);
    }

    [Fact]
    public async Task RunAsync_AStdinWriter_FeedsTheChildBeforeWaiting()
    {
        var result = await ProcessRunner.RunAsync(
            ShellChild.EchoStandardInputToStandardError(),
            CreateException,
            async (process, token) =>
            {
                await process.StandardInput.WriteLineAsync("from-stdin".AsMemory(), token);
                process.StandardInput.Close();
            },
            TestContext.Current.CancellationToken);

        Assert.Equal((0, ShellChild.Line("from-stdin")), result);
    }

    [Fact]
    public async Task RunAsync_ALotOfStandardOutput_DoesNotStallTheChild()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));

        var result = await ProcessRunner.RunAsync(
            ShellChild.FloodStandardOutput(lines: 600, text: "stdout-filler-line-stdout-filler-line"),
            CreateException,
            stdinWriter: null,
            timeout.Token);

        Assert.Equal((0, ""), result);
    }

    [Fact]
    public async Task RunAsync_Cancellation_KillsProcessAndThrows()
    {
        using var cancellation = new CancellationTokenSource();
        int processId = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ProcessRunner.RunAsync(
                ShellChild.Hang(),
                CreateException,
                (process, _) =>
                {
                    processId = process.Id;
                    cancellation.Cancel();
                    return Task.CompletedTask;
                },
                cancellation.Token));

        Assert.True(await WaitUntilGoneAsync(processId));
    }

    [Fact]
    public async Task RunAsync_AStdinWriterThatIsCancelled_KillsProcessAndRethrows()
    {
        int processId = 0;

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => ProcessRunner.RunAsync(
                ShellChild.Hang(),
                CreateException,
                (process, _) =>
                {
                    processId = process.Id;
                    throw new OperationCanceledException();
                },
                TestContext.Current.CancellationToken));

        Assert.True(await WaitUntilGoneAsync(processId));
    }

    [Fact]
    public async Task RunAsync_ACommandThatCannotStart_ThrowsTheCreatedException()
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProcessRunner.RunAsync(startInfo, CreateException, stdinWriter: null, TestContext.Current.CancellationToken));

        Assert.IsType<Win32Exception>(exception.InnerException);
    }

    [Fact]
    public async Task RunAsync_AFailedStdinWriteOfAFailingChild_ReturnsTheExitCodeAndStandardError()
    {
        var result = await ProcessRunner.RunAsync(
            ShellChild.Exit(7, "runner-error"),
            CreateException,
            (_, _) => throw new IOException("broken pipe"),
            TestContext.Current.CancellationToken);

        Assert.Equal((7, ShellChild.Line("runner-error")), result);
    }

    [Fact]
    public async Task RunAsync_AFailedStdinWriteOfASuccessfulChild_ThrowsTheCreatedException()
    {
        var failure = new IOException("broken pipe");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ProcessRunner.RunAsync(
                ShellChild.Silent(), CreateException, (_, _) => throw failure, TestContext.Current.CancellationToken));

        Assert.Same(failure, exception.InnerException);
    }

    private static async Task<bool> WaitUntilGoneAsync(int processId)
    {
        for (int i = 0; i < 100; i++)
        {
            try
            {
                using Process process = Process.GetProcessById(processId);
                if (process.HasExited) return true;
            }
            catch (ArgumentException)
            {
                return true;
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        return false;
    }
}
