using System.Net;
using System.Text;
using System.Text.Json;
using LlmChamber.Internal;
using LlmChamber.Internal.Api;
using Xunit;

namespace LlmChamber.Tests;

public sealed class OllamaApiClientTests
{
    [Fact]
    public async Task SetBaseUrl_AfterFirstRequest_UsesNewUriWithoutMutatingHttpClient()
    {
        var handler = new StubHandler(_ => JsonResponse("{\"version\":\"1.0\"}"));
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost:11434"),
        };
        var apiClient = new OllamaApiClient(httpClient);

        await apiClient.GetVersionAsync(TestContext.Current.CancellationToken);
        apiClient.SetBaseUrl("http://localhost:22468");
        await apiClient.GetVersionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [new Uri("http://localhost:11434/api/version"), new Uri("http://localhost:22468/api/version")],
            handler.RequestUris);
        Assert.Equal(new Uri("http://localhost:11434"), httpClient.BaseAddress);
    }

    [Fact]
    public async Task GenerateStreamAsync_HttpError_ThrowsOllamaApiExceptionWithResponseDetails()
    {
        const string responseBody = "{\"error\":\"model not found\"}";
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
        });
        using var httpClient = CreateHttpClient(handler);
        var apiClient = new OllamaApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<OllamaApiException>(async () =>
        {
            await foreach (string _ in apiClient.GenerateStreamAsync(
                "missing", "prompt", cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal((int)HttpStatusCode.NotFound, exception.StatusCode);
        Assert.Equal(responseBody, exception.ResponseBody);
    }

    [Theory]
    [InlineData("generate")]
    [InlineData("chat")]
    [InlineData("pull")]
    public async Task StreamingApi_ErrorChunk_ThrowsOllamaApiException(string api)
    {
        const string errorLine = "{\"error\":\"stream failed\"}";
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(errorLine + "\n", Encoding.UTF8, "application/x-ndjson"),
        });
        using var httpClient = CreateHttpClient(handler);
        var apiClient = new OllamaApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<OllamaApiException>(
            () => DrainStreamingApiAsync(apiClient, api));

        Assert.Equal((int)HttpStatusCode.OK, exception.StatusCode);
        Assert.Equal(errorLine, exception.ResponseBody);
        Assert.Contains("stream failed", exception.Message);
    }

    [Fact]
    public async Task GenerateCompleteAsync_ErrorBodyWithSuccessStatus_ThrowsOllamaApiException()
    {
        const string responseBody = "{\"error\":\"generation failed\"}";
        var handler = new StubHandler(_ => JsonResponse(responseBody));
        using var httpClient = CreateHttpClient(handler);
        var apiClient = new OllamaApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<OllamaApiException>(() =>
            apiClient.GenerateCompleteAsync(
                "model", "prompt", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal((int)HttpStatusCode.OK, exception.StatusCode);
        Assert.Equal(responseBody, exception.ResponseBody);
    }

    [Fact]
    public async Task PullModelAsync_StreamEndsBeforeSuccess_ThrowsOllamaApiException()
    {
        const string progressLine = "{\"status\":\"pulling manifest\"}";
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(progressLine + "\n", Encoding.UTF8, "application/x-ndjson"),
        });
        using var httpClient = CreateHttpClient(handler);
        var apiClient = new OllamaApiClient(httpClient);

        var exception = await Assert.ThrowsAsync<OllamaApiException>(async () =>
        {
            await foreach (PullResponse _ in apiClient.PullModelAsync(
                "model", TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal((int)HttpStatusCode.OK, exception.StatusCode);
        Assert.Contains("正常完了通知", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PullModelAsync_SuccessChunk_CompletesNormally()
    {
        const string responseBody = "{\"status\":\"pulling manifest\"}\n{\"status\":\"success\"}\n";
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/x-ndjson"),
        });
        using var httpClient = CreateHttpClient(handler);
        var apiClient = new OllamaApiClient(httpClient);
        var statuses = new List<string>();

        await foreach (PullResponse response in apiClient.PullModelAsync(
            "model", TestContext.Current.CancellationToken))
        {
            statuses.Add(response.Status);
        }

        Assert.Equal(["pulling manifest", "success"], statuses);
    }

    [Theory]
    [InlineData("post")]
    [InlineData("delete")]
    public async Task ApiRequest_DisposesRequestResponseAndContent(string operation)
    {
        string responseJson = operation == "post"
            ? "{\"response\":\"done\",\"done\":true}"
            : "";
        var responseContent = new TrackingContent(responseJson);
        var response = new TrackingResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };
        var handler = new StubHandler(_ => response, trackRequestContent: true);
        using var httpClient = CreateHttpClient(handler);
        var apiClient = new OllamaApiClient(httpClient);

        if (operation == "post")
        {
            await apiClient.GenerateCompleteAsync(
                "model", "prompt", cancellationToken: TestContext.Current.CancellationToken);
        }
        else
        {
            await apiClient.DeleteModelAsync("model", TestContext.Current.CancellationToken);
        }

        Assert.True(response.IsDisposed);
        Assert.True(responseContent.IsDisposed);
        Assert.NotNull(handler.RequestContent);
        Assert.True(handler.RequestContent.IsDisposed);
    }

    [Fact]
    public async Task GenerateStreamAsync_GiantSingleLine_ReturnsTheWholeResponse()
    {
        string value = new('X', 10 * 1024 * 1024);

        List<string> items = await ReadGenerateStreamAsync(
            NdjsonContent($"{{\"response\":\"{value}\",\"done\":true}}"), TestContext.Current.CancellationToken);

        Assert.Equal([value], items);
    }

    [Fact]
    public async Task GenerateStreamAsync_TheFinalChunkWithoutText_ReturnsNothing()
    {
        List<string> items = await ReadGenerateStreamAsync(
            NdjsonContent("{\"response\":\"\",\"done\":true}\n"), TestContext.Current.CancellationToken);

        Assert.Empty(items);
    }

    /// <summary>完了通知（done）の前に終わった応答は、途中で切れたものとして失敗にする。</summary>
    [Theory]
    [InlineData("generate", "")]
    [InlineData("generate", "{\"response\":\"partial\",\"done\":false}\n")]
    [InlineData("chat", "{\"message\":{\"role\":\"assistant\",\"content\":\"partial\"},\"done\":false}\n")]
    public async Task StreamingApi_EndsBeforeDone_ThrowsOllamaApiException(string api, string body)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = NdjsonContent(body) });
        using var httpClient = CreateHttpClient(handler);

        await Assert.ThrowsAsync<OllamaApiException>(() => DrainStreamingApiAsync(new OllamaApiClient(httpClient), api));
    }

    private sealed class NeverRespondingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task ApiRequests_WhenTheHttpClientTimesOut_ThrowOllamaApiException()
    {
        using var httpClient = new HttpClient(new NeverRespondingHandler())
        {
            BaseAddress = new Uri("http://localhost:1"),
            Timeout = TimeSpan.FromMilliseconds(50),
        };
        var apiClient = new OllamaApiClient(httpClient);
        CancellationToken token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<OllamaApiException>(() => apiClient.GetVersionAsync(token));
        await Assert.ThrowsAsync<OllamaApiException>(() => apiClient.GetEmbeddingAsync("m", "text", token));
        await Assert.ThrowsAsync<OllamaApiException>(() => apiClient.DeleteModelAsync("m", token));
        await Assert.ThrowsAsync<OllamaApiException>(async () =>
        {
            await foreach (var _ in apiClient.PullModelAsync("m", token)) { }
        });
    }

    [Fact]
    public async Task GetVersionAsync_AConnectionFailure_IsWrapped()
    {
        var failure = new HttpRequestException("refused");
        using var httpClient = CreateHttpClient(new StubHandler(_ => throw failure));

        var exception = await Assert.ThrowsAsync<OllamaApiException>(
            () => new OllamaApiClient(httpClient).GetVersionAsync(TestContext.Current.CancellationToken));

        Assert.Same(failure, exception.InnerException);
    }

    [Theory]
    [InlineData("{\"key\":\"value\"\n{\"incomplete\n")]
    [InlineData("{\"key\":\"value\",}\n")]
    [InlineData("}{}{not json at all}{{\n")]
    public async Task GenerateStreamAsync_MalformedJson_ThrowsOllamaApiException(string malformedNdjson)
    {
        var exception = await Assert.ThrowsAsync<OllamaApiException>(
            () => ReadGenerateStreamAsync(NdjsonContent(malformedNdjson), TestContext.Current.CancellationToken));

        Assert.IsAssignableFrom<JsonException>(exception.InnerException);
    }

    [Fact]
    public async Task GenerateStreamAsync_WithACancelledToken_ThrowsTheCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ReadGenerateStreamAsync(NdjsonContent("{\"response\":\"a\"}\n"), cts.Token));
    }

    [Fact]
    public async Task GenerateStreamAsync_ReturnsTheFirstResponseBeforeTheCancellation()
    {
        (IAsyncEnumerator<string> enumerator, CancellationTokenSource cts) = await StartTwoLineStreamAsync();
        await using (enumerator)
        using (cts)
        {
            Assert.Equal("first", enumerator.Current);
        }
    }

    [Fact]
    public async Task GenerateStreamAsync_CancelledAfterTheFirstResponse_ThrowsTheCancellation()
    {
        (IAsyncEnumerator<string> enumerator, CancellationTokenSource cts) = await StartTwoLineStreamAsync();
        await using (enumerator)
        using (cts)
        {
            await cts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
        }
    }

    private static async Task<(IAsyncEnumerator<string>, CancellationTokenSource)> StartTwoLineStreamAsync()
    {
        const string firstLine = "{\"response\":\"first\"}\n";
        var content = new StreamContent(new LineSeparatedStream(
            Encoding.UTF8.GetBytes(firstLine + "{\"response\":\"second\"}\n"),
            Encoding.UTF8.GetByteCount(firstLine)));
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        var httpClient = CreateHttpClient(handler);
        var apiClient = new OllamaApiClient(httpClient);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        IAsyncEnumerator<string> enumerator = apiClient.GenerateStreamAsync(
            "model", "prompt", cancellationToken: cts.Token).GetAsyncEnumerator(cts.Token);
        await enumerator.MoveNextAsync();
        return (enumerator, cts);
    }

    private static StringContent NdjsonContent(string body) => new(body, Encoding.UTF8, "application/x-ndjson");

    private static async Task<List<string>> ReadGenerateStreamAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        using var httpClient = CreateHttpClient(handler);
        var apiClient = new OllamaApiClient(httpClient);
        var items = new List<string>();

        await foreach (string item in apiClient.GenerateStreamAsync(
            "model", "prompt", cancellationToken: cancellationToken))
        {
            items.Add(item);
        }

        return items;
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler handler) => new(handler)
    {
        BaseAddress = new Uri("http://localhost:11434"),
    };

    /// <summary>最初の行と次の行が別々の非同期読み取りになるストリーム。</summary>
    private sealed class LineSeparatedStream(byte[] content, int firstLineLength) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (Position < firstLineLength)
                buffer = buffer[..Math.Min(buffer.Length, firstLineLength - (int)Position)];

            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static async Task DrainStreamingApiAsync(OllamaApiClient apiClient, string api)
    {
        switch (api)
        {
            case "generate":
                await foreach (string _ in apiClient.GenerateStreamAsync(
                    "model", "prompt", cancellationToken: TestContext.Current.CancellationToken))
                {
                }
                break;
            case "chat":
                await foreach (string _ in apiClient.ChatStreamAsync(
                    "model",
                    [new OllamaRequestMessage { Role = "user", Content = "prompt" }],
                    cancellationToken: TestContext.Current.CancellationToken))
                {
                }
                break;
            case "pull":
                await foreach (PullResponse _ in apiClient.PullModelAsync(
                    "model", TestContext.Current.CancellationToken))
                {
                }
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(api));
        }
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responseFactory,
        bool trackRequestContent = false) : HttpMessageHandler
    {
        public List<Uri> RequestUris { get; } = [];
        public TrackingContent? RequestContent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestUris.Add(request.RequestUri!);
            if (trackRequestContent && request.Content is not null)
            {
                request.Content.Dispose();
                RequestContent = new TrackingContent("{}");
                request.Content = RequestContent;
            }

            return Task.FromResult(responseFactory(request));
        }
    }

    private sealed class TrackingResponseMessage(HttpStatusCode statusCode)
        : HttpResponseMessage(statusCode)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class TrackingContent(string value) : HttpContent
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(value);

        public bool IsDisposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
