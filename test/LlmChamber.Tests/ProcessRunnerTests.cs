using System.Diagnostics;
using LlmChamber.Internal;
using Xunit;

namespace LlmChamber.Tests;

public class ProcessRunnerTests
{
    [Fact]
    public async Task RunAsync_NonZeroExit_ReturnsExitCodeAndStandardError()
    {
        ProcessStartInfo startInfo = CreateShellStartInfo("runner-error", exitCode: 7, keepRunning: false);

        var (exitCode, stderr) = await ProcessRunner.RunAsync(
            startInfo,
            () => new InvalidOperationException("start failed"),
            stdinWriter: null,
            CancellationToken.None);

        Assert.Equal(7, exitCode);
        Assert.Contains("runner-error", stderr);
    }

    [Fact]
    public async Task RunAsync_Cancellation_KillsProcessAndThrows()
    {
        ProcessStartInfo startInfo = CreateShellStartInfo(errorText: null, exitCode: 0, keepRunning: true);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        int processId = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ProcessRunner.RunAsync(
                startInfo,
                () => new InvalidOperationException("start failed"),
                (process, _) =>
                {
                    processId = process.Id;
                    return Task.CompletedTask;
                },
                cancellation.Token));

        Assert.NotEqual(0, processId);
        Assert.True(await WaitUntilGoneAsync(processId));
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

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        return false;
    }

    private static ProcessStartInfo CreateShellStartInfo(string? errorText, int exitCode, bool keepRunning)
    {
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = "pwsh";
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(keepRunning
                ? "Start-Sleep -Seconds 30"
                : $"[Console]::Error.Write('{errorText}'); exit {exitCode}");
        }
        else
        {
            startInfo.FileName = "/bin/sh";
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(keepRunning
                ? "sleep 30"
                : $"printf '%s' '{errorText}' >&2; exit {exitCode}");
        }

        return startInfo;
    }
}
