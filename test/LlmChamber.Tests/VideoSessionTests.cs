using LlmChamber.Internal.Media;
using LlmChamber.Media;
using Xunit;

namespace LlmChamber.Tests;

public class VideoSessionExtractFramesTests
{
    [Fact]
    public async Task AutoDownloadDisabledWithoutFFmpeg_ThrowsWithoutHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var handler = new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1]));
        using var client = new HttpClient(handler);
        await using var session = new VideoSession(
            new MediaOptions { AutoDownload = false },
            dir.Path,
            new FFmpegBinaryDownloader(client),
            (_, _, _) => Task.FromResult(string.Empty));

        await Assert.ThrowsAsync<FFmpegBinaryNotFoundException>(async () =>
        {
            await using var enumerator = session.ExtractFramesAsync(
                Path.Combine(dir.Path, "video.mp4"), cancellationToken: TestContext.Current.CancellationToken)
                .GetAsyncEnumerator(TestContext.Current.CancellationToken);
            await enumerator.MoveNextAsync();
        });

        Assert.Empty(handler.Urls);
    }
}
