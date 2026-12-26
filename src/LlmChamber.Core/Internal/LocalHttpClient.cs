using System.Net.Http;

namespace LlmChamber.Internal;

/// <summary>自分で起動した localhost の Ollama と通信する HttpClient を作る。</summary>
internal static class LocalHttpClient
{
    /// <summary>環境変数のプロキシ設定は localhost を自動では除外しないため、プロキシを使わない。</summary>
    public static HttpClient Create()
        => new(new HttpClientHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
}
