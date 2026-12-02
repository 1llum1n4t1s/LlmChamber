using LlmChamber.SuperResolution;
using Xunit;

namespace LlmChamber.SuperResolution.Tests;

public sealed class SuperResolutionSessionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public sealed class ModelDownloadSizeBytes
    {
        [Theory]
        [InlineData(SuperResolutionModel.RealEsrgan, 67051616L)]
        [InlineData(SuperResolutionModel.RealHatGan, 161884767L)]
        [InlineData(SuperResolutionModel.RealHatGanSharper, 161876133L)]
        public void ReportsModelDownloadSize(SuperResolutionModel model, long expected)
        {
            using var session = new SuperResolutionSession(new() { CacheDirectory = Path.GetTempPath(), Model = model });

            Assert.Equal(expected, session.ModelDownloadSizeBytes);
        }
    }

    public sealed class EnsureModelAsync
    {
        [Fact]
        public async Task AlreadyCancelledDoesNotCreateTheCache()
        {
            using var dir = new TempDirectory(create: false);
            using var session = new SuperResolutionSession(new() { CacheDirectory = dir.Path });
            using var source = new CancellationTokenSource();
            await source.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.EnsureModelAsync(cancellationToken: source.Token));

            Assert.False(Directory.Exists(dir.Path));
        }

        [Fact]
        public async Task AlreadyCancelledDoesNotInitializeInference()
        {
            using var dir = new TempDirectory(create: false);
            using var session = new SuperResolutionSession(new() { CacheDirectory = dir.Path });
            using var source = new CancellationTokenSource();
            await source.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.EnsureModelAsync(cancellationToken: source.Token));

            Assert.Null(session.ExecutionProvider);
        }

        [Fact]
        public async Task AfterDisposeDoesNotCreateTheCache()
        {
            using var dir = new TempDirectory(create: false);
            var session = new SuperResolutionSession(new() { CacheDirectory = dir.Path });
            session.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => session.EnsureModelAsync(cancellationToken: Token));

            Assert.False(Directory.Exists(dir.Path));
        }

        [Fact]
        public async Task AfterDisposeDoesNotInitializeInference()
        {
            using var dir = new TempDirectory(create: false);
            var session = new SuperResolutionSession(new() { CacheDirectory = dir.Path });
            session.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => session.EnsureModelAsync(cancellationToken: Token));

            Assert.Null(session.ExecutionProvider);
        }

        [Fact]
        public async Task ACachedModelIsKeptWithoutInitializingInference()
        {
            byte[] bytes = Models.Resize(4);
            var model = Models.Describe(bytes);
            using var dir = new TempDirectory();
            await File.WriteAllBytesAsync(Path.Combine(dir.Path, model.FileName), bytes, Token);
            using var session = new SuperResolutionSession(new() { CacheDirectory = dir.Path }, model);

            await session.EnsureModelAsync(cancellationToken: Token);

            Assert.Null(session.ExecutionProvider);
        }
    }
}

public sealed class ReflectTests
{
    [Theory]
    [InlineData(-1, 4, 1)]
    [InlineData(-4, 4, 2)]
    [InlineData(4, 4, 2)]
    [InlineData(100, 1, 0)]
    public void ImageEdgesReflect(int coordinate, int length, int expected) => Assert.Equal(expected, SuperResolutionSession.Reflect(coordinate, length));
}

public sealed class AlphaTests
{
    private static readonly byte[] Row = [0, 0, 0, 0, 0, 0, 0, 255];

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 96)]
    [InlineData(7, 255)]
    public void AlphaIsBilinearAndClampedAtEdges(int x, int expected) => Assert.Equal((byte)expected, SuperResolutionSession.Alpha(Row, 2, 1, x, 0));
}
