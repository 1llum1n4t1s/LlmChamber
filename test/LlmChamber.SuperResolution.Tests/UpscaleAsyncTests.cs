using LlmChamber.SuperResolution;
using Xunit;

namespace LlmChamber.SuperResolution.Tests;

public sealed class UpscaleAsyncTests
{
    private const byte Alpha = 200;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>モデルを置いた一時フォルダーと、そのモデルを使うセッションを作る。</summary>
    private static (TempDirectory Dir, SuperResolutionSession Session) Arrange(
        int scale = 4, bool extraInput = false, int tileSize = 128, int padding = 32, long maximumPixels = 64L * 1024 * 1024)
    {
        byte[] bytes = Models.Resize(scale, extraInput);
        var model = Models.Describe(bytes);
        var dir = new TempDirectory();
        File.WriteAllBytes(Path.Combine(dir.Path, model.FileName), bytes);
        var options = new SuperResolutionOptions
        {
            CacheDirectory = dir.Path,
            TileSize = tileSize,
            TilePadding = padding,
            MaximumOutputPixels = maximumPixels,
            PreferGpu = false,
        };
        return (dir, new SuperResolutionSession(options, model));
    }

    /// <summary>画素ごとに値の違う width x height の RGBA32（アルファは一定）。</summary>
    private static byte[] Source(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            rgba[i * 4] = (byte)(i * 7 + 1);
            rgba[i * 4 + 1] = (byte)(i * 11 + 100);
            rgba[i * 4 + 2] = (byte)(255 - i * 5);
            rgba[i * 4 + 3] = Alpha;
        }
        return rgba;
    }

    /// <summary>近傍補間の 4 倍拡大の期待値。各画素を 4x4 に複製する。</summary>
    private static byte[] Replicated(byte[] source, int width, int height)
    {
        byte[] output = new byte[source.Length * 16];
        for (int y = 0; y < height * 4; y++)
            for (int x = 0; x < width * 4; x++)
                Array.Copy(source, ((y / 4) * width + x / 4) * 4, output, (y * width * 4 + x) * 4, 4);
        return output;
    }

    public sealed class Results
    {
        [Fact]
        public async Task AnImageInOneTile()
        {
            var (dir, session) = Arrange();
            using var _ = dir; using var __ = session;
            byte[] source = Source(3, 2);

            var image = await session.UpscaleAsync(source, 3, 2, cancellationToken: Token);

            Assert.Equal(Replicated(source, 3, 2), image.Rgba32);
        }

        [Fact]
        public async Task AnImageInOneTileIsFourTimesLarger()
        {
            var (dir, session) = Arrange();
            using var _ = dir; using var __ = session;

            var image = await session.UpscaleAsync(Source(3, 2), 3, 2, cancellationToken: Token);

            Assert.Equal((12, 8), (image.Width, image.Height));
        }

        [Fact]
        public async Task AnImageSplitIntoPartialTiles()
        {
            var (dir, session) = Arrange(tileSize: 2, padding: 1);
            using var _ = dir; using var __ = session;
            byte[] source = Source(5, 3);

            var image = await session.UpscaleAsync(source, 5, 3, cancellationToken: Token);

            Assert.Equal(Replicated(source, 5, 3), image.Rgba32);
        }

        [Fact]
        public async Task AnImageSplitIntoTilesReportsEachTile()
        {
            var (dir, session) = Arrange(tileSize: 2, padding: 1);
            using var _ = dir; using var __ = session;
            var progress = new RecordingProgress();

            await session.UpscaleAsync(Source(5, 3), 5, 3, progress, Token);

            Assert.Equal(
                Enumerable.Range(1, 6).Select(done => new SuperResolutionProgress(SuperResolutionStage.Upscaling, 1, done, 6)),
                progress.Reports);
        }

        [Fact]
        public async Task TheCpuProviderWhenGpuIsNotPreferred()
        {
            var (dir, session) = Arrange();
            using var _ = dir; using var __ = session;

            await session.UpscaleAsync(Source(1, 1), 1, 1, cancellationToken: Token);

            Assert.Equal("CPU", session.ExecutionProvider);
        }

        [Fact]
        public async Task TwoConcurrentCallsOnOneSession()
        {
            var (dir, session) = Arrange();
            using var _ = dir; using var __ = session;
            byte[] source = Source(3, 2);

            var images = await Task.WhenAll(
                session.UpscaleAsync(source, 3, 2, cancellationToken: Token),
                session.UpscaleAsync(source, 3, 2, cancellationToken: Token));

            Assert.Equal([Replicated(source, 3, 2), Replicated(source, 3, 2)], images.Select(i => i.Rgba32));
        }

        [Fact]
        public async Task AnOutputExactlyAtTheLimit()
        {
            var (dir, session) = Arrange(maximumPixels: 16);
            using var _ = dir; using var __ = session;

            var image = await session.UpscaleAsync(Source(1, 1), 1, 1, cancellationToken: Token);

            Assert.Equal((4, 4), (image.Width, image.Height));
        }
    }

    public sealed class BadModels
    {
        [Fact]
        public async Task AModelWithTwoInputs()
        {
            var (dir, session) = Arrange(extraInput: true);
            using var _ = dir; using var __ = session;

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => session.UpscaleAsync(Source(3, 2), 3, 2, cancellationToken: Token));

            Assert.Equal("モデルの入出力が不正です。", error.Message);
        }

        [Fact]
        public async Task AModelThatScalesByTwo()
        {
            var (dir, session) = Arrange(scale: 2);
            using var _ = dir; using var __ = session;

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => session.UpscaleAsync(Source(3, 2), 3, 2, cancellationToken: Token));

            Assert.Equal("モデル出力の寸法が不正です。", error.Message);
        }
    }

    public sealed class Cancellation
    {
        [Fact]
        public async Task CancelledBetweenTiles()
        {
            var (dir, session) = Arrange(tileSize: 2, padding: 1);
            using var _ = dir; using var __ = session;
            using var source = new CancellationTokenSource();
            var progress = new RecordingProgress(_ => source.Cancel());

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.UpscaleAsync(Source(5, 3), 5, 3, progress, source.Token));
        }

        [Fact]
        public async Task CancelledBetweenTilesStopsAfterTheFirstTile()
        {
            var (dir, session) = Arrange(tileSize: 2, padding: 1);
            using var _ = dir; using var __ = session;
            using var source = new CancellationTokenSource();
            var progress = new RecordingProgress(_ => source.Cancel());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.UpscaleAsync(Source(5, 3), 5, 3, progress, source.Token));

            Assert.Equal([new SuperResolutionProgress(SuperResolutionStage.Upscaling, 1, 1, 6)], progress.Reports);
        }

        [Fact]
        public async Task AlreadyCancelledBeforeTheModelIsFetched()
        {
            using var dir = new TempDirectory(create: false);
            using var session = new SuperResolutionSession(new() { CacheDirectory = dir.Path });
            using var source = new CancellationTokenSource();
            await source.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.UpscaleAsync(new byte[4], 1, 1, cancellationToken: source.Token));
        }

        [Fact]
        public async Task AlreadyCancelledDoesNotCreateTheCacheOrStartInference()
        {
            using var dir = new TempDirectory(create: false);
            using var session = new SuperResolutionSession(new() { CacheDirectory = dir.Path });
            using var source = new CancellationTokenSource();
            await source.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.UpscaleAsync(new byte[4], 1, 1, cancellationToken: source.Token));

            Assert.Equal((false, null), (Directory.Exists(dir.Path), session.ExecutionProvider));
        }
    }

    public sealed class DisposedWhileRunning
    {
        [Fact]
        public async Task StopsWithObjectDisposed()
        {
            var (dir, session) = Arrange(tileSize: 2, padding: 1);
            using var _ = dir;
            var progress = new RecordingProgress(_ => session.Dispose());

            await Assert.ThrowsAsync<ObjectDisposedException>(() => session.UpscaleAsync(Source(5, 3), 5, 3, progress, Token));

            Assert.Single(progress.Reports);
        }

        [Fact]
        public async Task ReleasesTheModelFile()
        {
            var (dir, session) = Arrange(tileSize: 2, padding: 1);
            using var _ = dir;
            await Record.ExceptionAsync(() => session.UpscaleAsync(Source(5, 3), 5, 3, new RecordingProgress(_ => session.Dispose()), Token));

            Exception? error = Record.Exception(() => File.Delete(Directory.GetFiles(dir.Path, "*.onnx").Single()));

            Assert.Null(error);
        }
    }

    public sealed class Validation
    {
        private static Task Upscale(int length, int width, int height, long maximumPixels = 64L * 1024 * 1024)
        {
            using var dir = new TempDirectory(create: false);
            var session = new SuperResolutionSession(new() { CacheDirectory = dir.Path, MaximumOutputPixels = maximumPixels });
            return session.UpscaleAsync(new byte[length], width, height, cancellationToken: Token);
        }

        [Theory]
        [InlineData(0, 1)]
        [InlineData(-1, 1)]
        [InlineData(1, 0)]
        [InlineData(1, -1)]
        public async Task ANonPositiveSize(int width, int height) =>
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Upscale(4, width, height));

        [Fact]
        public async Task ANegativeWidthNamesTheWidth()
        {
            var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Upscale(4, -1, 1));

            Assert.Equal("width", error.ParamName);
        }

        [Fact]
        public async Task ANegativeHeightShouldNameTheHeight()
        {
            var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Upscale(4, 1, -1));

            Assert.Equal("height", error.ParamName);
        }

        [Theory]
        [InlineData(3, 1, 1, 64L * 1024 * 1024)]
        [InlineData(4, 1, 1, 15L)]
        [InlineData(4, int.MaxValue, int.MaxValue, 64L * 1024 * 1024)]
        [InlineData(4, int.MaxValue / 4 + 1, 1, 64L * 1024 * 1024)]
        public async Task AnInvalidImage(int length, int width, int height, long maximumPixels) =>
            await Assert.ThrowsAsync<ArgumentException>(() => Upscale(length, width, height, maximumPixels));

        [Fact]
        public async Task AnInvalidImageDoesNotInitializeInference()
        {
            using var dir = new TempDirectory(create: false);
            using var session = new SuperResolutionSession(new() { CacheDirectory = dir.Path, MaximumOutputPixels = 15 });
            await Assert.ThrowsAsync<ArgumentException>(() => session.UpscaleAsync(new byte[4], 1, 1, cancellationToken: Token));

            Assert.Equal((false, null), (Directory.Exists(dir.Path), session.ExecutionProvider));
        }

        [Fact]
        public async Task ADisposedSession()
        {
            var (dir, session) = Arrange();
            using var _ = dir;
            session.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => session.UpscaleAsync(Source(1, 1), 1, 1, cancellationToken: Token));
        }
    }
}
