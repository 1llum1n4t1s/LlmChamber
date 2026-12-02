using LlmChamber.Internal;
using Xunit;

namespace LlmChamber.Tests;

/// <summary>
/// ChatSession の履歴の状態遷移（ClearHistory、初期化失敗時のロールバック、並行送信）。
/// 応答は a1, a2, ... の順に返る（<see cref="ChatSessionStubHandler"/>）。
/// </summary>
public sealed class ChatSessionHistoryTests
{
    [Fact]
    public void ClearHistory_WithSystemPrompt_KeepsTheSystemMessage()
    {
        using HttpClient httpClient = ChatSessionStubHandler.CreateHttpClient();
        ChatSession session = ChatSessionStubHandler.CreateSession(new ChatOptions { SystemPrompt = "sys" }, httpClient);

        session.ClearHistory();

        Assert.Equal([(ChatRole.System, "sys")], ToPairs(session));
    }

    [Fact]
    public async Task ClearHistory_ThenSend_StartsFromAnEmptyHistory()
    {
        using HttpClient httpClient = ChatSessionStubHandler.CreateHttpClient();
        ChatSession session = ChatSessionStubHandler.CreateSession(null, httpClient);
        await session.SendCompleteAsync("u1", TestContext.Current.CancellationToken);
        session.ClearHistory();

        await session.SendCompleteAsync("u2", TestContext.Current.CancellationToken);

        Assert.Equal([(ChatRole.User, "u2"), (ChatRole.Assistant, "a2")], ToPairs(session));
    }

    [Fact]
    public async Task ClearHistory_WithSystemPrompt_ThenSend_KeepsTheSystemMessageFirst()
    {
        using HttpClient httpClient = ChatSessionStubHandler.CreateHttpClient();
        ChatSession session = ChatSessionStubHandler.CreateSession(new ChatOptions { SystemPrompt = "sys" }, httpClient);
        session.ClearHistory();

        await session.SendCompleteAsync("u1", TestContext.Current.CancellationToken);

        Assert.Equal(
            [(ChatRole.System, "sys"), (ChatRole.User, "u1"), (ChatRole.Assistant, "a1")],
            ToPairs(session));
    }

    [Fact]
    public async Task SendAsync_WhenInitializationFails_ThrowsTheFailure()
    {
        using HttpClient httpClient = ChatSessionStubHandler.CreateHttpClient();
        ChatSession session = CreateFailingSession(httpClient);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (string _ in session.SendAsync("u1", TestContext.Current.CancellationToken))
            {
            }
        });
    }

    [Fact]
    public async Task SendAsync_WhenInitializationFails_RollsBackTheUserMessage()
    {
        using HttpClient httpClient = ChatSessionStubHandler.CreateHttpClient();
        ChatSession session = CreateFailingSession(httpClient);

        await Record.ExceptionAsync(async () =>
        {
            await foreach (string _ in session.SendAsync("u1", TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Empty(session.History);
    }

    [Fact]
    public async Task SendCompleteAsync_WhenInitializationFails_ThrowsTheFailure()
    {
        using HttpClient httpClient = ChatSessionStubHandler.CreateHttpClient();
        ChatSession session = CreateFailingSession(httpClient);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => session.SendCompleteAsync("u1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SendCompleteAsync_WhenInitializationFails_RollsBackTheUserMessage()
    {
        using HttpClient httpClient = ChatSessionStubHandler.CreateHttpClient();
        ChatSession session = CreateFailingSession(httpClient);

        await Record.ExceptionAsync(
            () => session.SendCompleteAsync("u1", TestContext.Current.CancellationToken));

        Assert.Empty(session.History);
    }

    [Fact]
    public async Task ConcurrentSendCompleteAsync_RecordsEveryUserMessage()
    {
        using HttpClient httpClient = ChatSessionStubHandler.CreateHttpClient();
        ChatSession session = ChatSessionStubHandler.CreateSession(null, httpClient);

        await SendConcurrentlyAsync(session, 10);

        Assert.Equal(
            Enumerable.Range(0, 10).Select(i => $"u{i}").Order(StringComparer.Ordinal),
            session.History.Where(m => m.Role == ChatRole.User).Select(m => m.Content).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ConcurrentSendCompleteAsync_RecordsEveryResponse()
    {
        using HttpClient httpClient = ChatSessionStubHandler.CreateHttpClient();
        ChatSession session = ChatSessionStubHandler.CreateSession(null, httpClient);

        await SendConcurrentlyAsync(session, 10);

        Assert.Equal(
            Enumerable.Range(1, 10).Select(i => $"a{i}").Order(StringComparer.Ordinal),
            session.History.Where(m => m.Role == ChatRole.Assistant).Select(m => m.Content).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ConcurrentSendCompleteAsync_WithALimit_KeepsOnlyTheNewestMessages()
    {
        using HttpClient httpClient = ChatSessionStubHandler.CreateHttpClient();
        ChatSession session = ChatSessionStubHandler.CreateSession(new ChatOptions { MaxHistoryMessages = 5 }, httpClient);

        await SendConcurrentlyAsync(session, 10);

        Assert.Equal(5, session.History.Count);
    }

    private static ChatSession CreateFailingSession(HttpClient httpClient) =>
        new(
            new OllamaApiClient(httpClient),
            "test-model",
            ensureInitialized: _ => throw new InvalidOperationException("init failed"));

    private static Task SendConcurrentlyAsync(ChatSession session, int count) =>
        Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(
            () => session.SendCompleteAsync($"u{i}", TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken)));

    private static (ChatRole, string)[] ToPairs(ChatSession session) =>
        session.History.Select(m => (m.Role, m.Content)).ToArray();
}
