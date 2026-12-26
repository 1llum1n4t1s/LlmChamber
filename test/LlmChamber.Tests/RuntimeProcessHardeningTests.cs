using System.Diagnostics;
using LlmChamber.Internal;
using LlmChamber.Internal.Media;
using LlmChamber.Media;
using Xunit;

namespace LlmChamber.Tests;

public class RuntimeProcessHardeningTests
{
    [Fact]
    public async Task FFmpegWaitForTarProcessAsync_NonZeroExit_IncludesStandardError()
    {
        using Process process = StartShellProcess("ffmpeg-tar-error", exitCode: 9);

        MediaException exception = await Assert.ThrowsAsync<MediaException>(
            () => FFmpegBinaryDownloader.WaitForTarProcessAsync(process, CancellationToken.None));

        Assert.Contains("exit 9", exception.Message, StringComparison.Ordinal);
        Assert.Contains("ffmpeg-tar-error", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DetectRecommendedVariant_Windows_UsesTheLightweightRuntimeWithoutProbing()
    {
        RuntimeVariant variant = GpuDetector.DetectRecommendedVariant(
            OsPlatform.Windows,
            (_, _) => throw new InvalidOperationException("検出コマンドは不要"));

        Assert.Equal(RuntimeVariant.CpuOnly, variant);
    }

    private static Process StartShellProcess(string errorText, int exitCode) =>
        Process.Start(ShellChild.Exit(exitCode, errorText, redirectStandardOutput: false))
        ?? throw new InvalidOperationException("検証用プロセスを起動できませんでした。");
}
