using Xunit;

namespace LlmChamber.Tests;

public sealed class ModelPresetTests
{
    [Theory]
    [InlineData(0L, "0.0 KB")]
    [InlineData(1L, "0.0 KB")]
    [InlineData(1023L, "1.0 KB")]
    [InlineData(1L << 20, "1.0 MB")]
    [InlineData(1L << 30, "1.0 GB")]
    [InlineData(long.MaxValue, "8589934592.0 GB")]
    public void FormattedDownloadSize_PicksTheUnitFromTheSize(long bytes, string expected)
    {
        var preset = new ModelPreset
        {
            Id = "test",
            OllamaTag = "test:latest",
            DisplayName = "Test",
            Family = "Test",
            ApproximateDownloadSize = bytes,
            RecommendedMinRam = bytes,
        };

        Assert.Equal(expected, preset.FormattedDownloadSize);
    }
}
