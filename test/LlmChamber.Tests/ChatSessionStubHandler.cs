using System.Net;
using System.Text;
using System.Text.Json;
using LlmChamber.Internal;

namespace LlmChamber.Tests;

/// <summary>
/// Chat API の一括応答を順番に返すテスト用ハンドラー。ネットワークには出ない。
/// 応答の本文は呼び出し順に <c>a1</c>, <c>a2</c>, ... となる。
/// </summary>
internal sealed class ChatSessionStubHandler : HttpMessageHandler
{
    private int _calls;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        int call = Interlocked.Increment(ref _calls);
        string json = JsonSerializer.Serialize(new
        {
            model = "test-model",
            message = new { role = "assistant", content = $"a{call}" },
            done = true,
        });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
    }

    /// <summary>このハンドラーへ向く ChatSession を作る。</summary>
    public static ChatSession CreateSession(ChatOptions? options, HttpClient httpClient) =>
        new(new OllamaApiClient(httpClient), "test-model", options);

    public static HttpClient CreateHttpClient() => new(new ChatSessionStubHandler())
    {
        BaseAddress = new Uri("http://localhost:11434"),
    };
}
