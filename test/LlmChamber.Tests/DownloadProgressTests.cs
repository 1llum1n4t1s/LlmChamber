using Xunit;

namespace LlmChamber.Tests;

public sealed class DownloadProgressTests
{
    [Theory]
    [InlineData(long.MaxValue, long.MaxValue, null, true)]
    [InlineData(200L, 100L, null, true)]
    [InlineData(0L, 0L, 0.0, true)]
    [InlineData(1000L, null, null, false)]
    [InlineData(0L, null, 100.0, true)]
    [InlineData(0L, null, -50.0, false)]
    public void IsCompleted_ReflectsTheBytesAndThePercentage(
        long downloaded, long? total, double? percentage, bool expected)
    {
        var progress = new DownloadProgress(downloaded, total, percentage, "テスト");

        Assert.Equal(expected, progress.IsCompleted);
    }
}
