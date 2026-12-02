using System.Net;
using LlmChamber.SuperResolution;
using Xunit;

namespace LlmChamber.SuperResolution.Tests;

public sealed class ModelCacheTests
{
    private static readonly byte[] Data = [1, 2, 3, 4];
    private static readonly ModelInfo Model = Models.Describe(Data);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string[] FileNames(string directory) => [.. Directory.GetFiles(directory).Select(Path.GetFileName).Cast<string>()];

    public sealed class GetAsync
    {
        [Fact]
        public async Task AValidCachedModel()
        {
            using var dir = new TempDirectory();
            await File.WriteAllBytesAsync(Path.Combine(dir.Path, Model.FileName), Data, Token);
            var handler = new ResponseHandler(Data);
            using var client = new HttpClient(handler);

            string path = await ModelCache.GetAsync(dir.Path, Model, null, Token, client);

            Assert.Equal(Path.Combine(dir.Path, Model.FileName), path);
            Assert.Equal(0, handler.Count);
        }

        [Fact]
        public async Task AMissingModelIsDownloadedAndVerified()
        {
            using var dir = new TempDirectory();
            using var client = new HttpClient(new ResponseHandler(Data));

            string path = await ModelCache.GetAsync(dir.Path, Model, null, Token, client);

            Assert.Equal(Data, await File.ReadAllBytesAsync(path, Token));
            Assert.Equal(["model.onnx"], FileNames(dir.Path));
        }

        [Fact]
        public async Task AMissingCacheDirectoryIsCreated()
        {
            using var dir = new TempDirectory(create: false);
            using var client = new HttpClient(new ResponseHandler(Data));

            await ModelCache.GetAsync(dir.Path, Model, null, Token, client);

            Assert.Equal(["model.onnx"], FileNames(dir.Path));
        }

        [Fact]
        public async Task ADownloadReportsItsFraction()
        {
            using var dir = new TempDirectory();
            using var client = new HttpClient(new ResponseHandler(Data));
            var progress = new RecordingProgress();

            await ModelCache.GetAsync(dir.Path, Model, progress, Token, client);

            Assert.Equal([new SuperResolutionProgress(SuperResolutionStage.DownloadingModel, 1, 0, 0)], progress.Reports);
        }

        [Fact]
        public async Task ACorruptCacheIsReplaced()
        {
            using var dir = new TempDirectory();
            string path = Path.Combine(dir.Path, Model.FileName);
            await File.WriteAllBytesAsync(path, [9, 9, 9, 9], Token);
            using var client = new HttpClient(new ResponseHandler(Data));

            await ModelCache.GetAsync(dir.Path, Model, null, Token, client);

            Assert.Equal(Data, await File.ReadAllBytesAsync(path, Token));
        }

        [Fact]
        public async Task ConcurrentRequestsDownloadOnce()
        {
            using var dir = new TempDirectory();
            var handler = new ResponseHandler(Data);
            using var client = new HttpClient(handler);

            await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => ModelCache.GetAsync(dir.Path, Model, null, Token, client)));

            Assert.Equal(1, handler.Count);
        }

        [Fact]
        public async Task ConcurrentRequestsAllReceiveTheModelPath()
        {
            using var dir = new TempDirectory();
            using var client = new HttpClient(new ResponseHandler(Data));

            string[] paths = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => ModelCache.GetAsync(dir.Path, Model, null, Token, client)));

            Assert.Equal(Enumerable.Repeat(Path.Combine(dir.Path, Model.FileName), 3), paths);
        }

        [Fact]
        public async Task ADownloadWithTheWrongHashKeepsTheExistingCache()
        {
            using var dir = new TempDirectory();
            byte[] corrupt = [9, 9, 9, 4];
            string path = Path.Combine(dir.Path, Model.FileName);
            await File.WriteAllBytesAsync(path, [8, 8, 8, 8], Token);
            using var client = new HttpClient(new ResponseHandler(corrupt));

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => ModelCache.GetAsync(dir.Path, Model, null, Token, client));

            Assert.Equal("モデルのサイズまたはハッシュが一致しません。", error.Message);
            Assert.Equal([8, 8, 8, 8], await File.ReadAllBytesAsync(path, Token));
            Assert.Equal(["model.onnx"], FileNames(dir.Path));
        }

        [Fact]
        public async Task ADownloadLongerThanTheModelSize()
        {
            using var dir = new TempDirectory();
            using var client = new HttpClient(new ResponseHandler([1, 2, 3, 4, 5]));

            var error = await Assert.ThrowsAsync<InvalidDataException>(() => ModelCache.GetAsync(dir.Path, Model, null, Token, client));

            Assert.Equal("モデルのサイズが一致しません。", error.Message);
            Assert.Empty(FileNames(dir.Path));
        }

        [Fact]
        public async Task ADownloadShorterThanTheModelSize()
        {
            using var dir = new TempDirectory();
            using var client = new HttpClient(new ResponseHandler([1, 2, 3]));

            await Assert.ThrowsAsync<InvalidDataException>(() => ModelCache.GetAsync(dir.Path, Model, null, Token, client));

            Assert.Empty(FileNames(dir.Path));
        }

        [Fact]
        public async Task AServerError()
        {
            using var dir = new TempDirectory();
            using var client = new HttpClient(new ResponseHandler([], HttpStatusCode.InternalServerError));

            var error = await Assert.ThrowsAsync<HttpRequestException>(() => ModelCache.GetAsync(dir.Path, Model, null, Token, client));

            Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
            Assert.Empty(FileNames(dir.Path));
        }

        [Fact]
        public async Task ARetryAfterAFailedDownload()
        {
            using var dir = new TempDirectory();
            using var failing = new HttpClient(new ResponseHandler([], HttpStatusCode.InternalServerError));
            using var working = new HttpClient(new ResponseHandler(Data));
            await Assert.ThrowsAsync<HttpRequestException>(() => ModelCache.GetAsync(dir.Path, Model, null, Token, failing));

            string path = await ModelCache.GetAsync(dir.Path, Model, null, Token, working);

            Assert.Equal(Data, await File.ReadAllBytesAsync(path, Token));
        }

        [Fact]
        public async Task ACancelledDownload()
        {
            using var dir = new TempDirectory();
            using var client = new HttpClient(new ResponseHandler(Data));
            using var source = new CancellationTokenSource();
            var progress = new RecordingProgress(_ => source.Cancel());

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ModelCache.GetAsync(dir.Path, Model, progress, source.Token, client));

            Assert.Empty(FileNames(dir.Path));
        }

        [Fact]
        public async Task ACallerCancelledWhileWaitingForAnotherDownload()
        {
            using var dir = new TempDirectory();
            using var blocking = new BlockingHandler();
            using var client = new HttpClient(blocking);
            var first = ModelCache.GetAsync(dir.Path, Model, null, Token, client);
            await blocking.Started.Task;
            using var source = new CancellationTokenSource();
            var second = ModelCache.GetAsync(dir.Path, Model, null, source.Token, client);
            await source.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

            blocking.Release(Data);
            Assert.Equal(Path.Combine(dir.Path, Model.FileName), await first);
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<byte[]> _response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release(byte[] data) => _response.SetResult(data);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.SetResult();
            byte[] data = await _response.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        }
    }
}
