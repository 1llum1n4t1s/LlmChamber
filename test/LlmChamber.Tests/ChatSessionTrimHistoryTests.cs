using LlmChamber.Internal;
using Xunit;

namespace LlmChamber.Tests;

/// <summary>
/// ChatSession の履歴の切り詰め（MaxHistoryMessages）。
/// 切り詰めは応答の追加後に走る private 処理なので、本来の入口である SendCompleteAsync から確かめる。
/// 応答は a1, a2, ... の順に返る（<see cref="ChatSessionStubHandler"/>）。
/// </summary>
public sealed class ChatSessionTrimHistoryTests
{
    [Fact]
    public async Task NoLimit_KeepsEveryMessage()
    {
        (ChatRole, string)[] history = await SendAndGetHistoryAsync(new ChatOptions(), "u1", "u2");

        Assert.Equal(
            [(ChatRole.User, "u1"), (ChatRole.Assistant, "a1"), (ChatRole.User, "u2"), (ChatRole.Assistant, "a2")],
            history);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public async Task LimitNotExceeded_KeepsEveryMessage(int limit)
    {
        (ChatRole, string)[] history = await SendAndGetHistoryAsync(
            new ChatOptions { MaxHistoryMessages = limit }, "u1");

        Assert.Equal([(ChatRole.User, "u1"), (ChatRole.Assistant, "a1")], history);
    }

    [Fact]
    public async Task OneOverTheLimit_DropsTheOldestMessage()
    {
        (ChatRole, string)[] history = await SendAndGetHistoryAsync(
            new ChatOptions { MaxHistoryMessages = 3 }, "u1", "u2");

        Assert.Equal([(ChatRole.Assistant, "a1"), (ChatRole.User, "u2"), (ChatRole.Assistant, "a2")], history);
    }

    [Fact]
    public async Task ManyOverTheLimit_KeepsOnlyTheNewestMessages()
    {
        (ChatRole, string)[] history = await SendAndGetHistoryAsync(
            new ChatOptions { MaxHistoryMessages = 1 }, "u1", "u2", "u3");

        Assert.Equal([(ChatRole.Assistant, "a3")], history);
    }

    [Fact]
    public async Task WithSystemPrompt_KeepsTheSystemMessageAndTheNewestMessages()
    {
        (ChatRole, string)[] history = await SendAndGetHistoryAsync(
            new ChatOptions { SystemPrompt = "sys", MaxHistoryMessages = 2 }, "u1", "u2");

        Assert.Equal([(ChatRole.System, "sys"), (ChatRole.User, "u2"), (ChatRole.Assistant, "a2")], history);
    }

    [Fact]
    public async Task ZeroLimit_DropsEveryMessage()
    {
        (ChatRole, string)[] history = await SendAndGetHistoryAsync(
            new ChatOptions { MaxHistoryMessages = 0 }, "u1");

        Assert.Empty(history);
    }

    [Fact]
    public async Task ZeroLimitWithSystemPrompt_KeepsOnlyTheSystemMessage()
    {
        (ChatRole, string)[] history = await SendAndGetHistoryAsync(
            new ChatOptions { SystemPrompt = "sys", MaxHistoryMessages = 0 }, "u1");

        Assert.Equal([(ChatRole.System, "sys")], history);
    }

    [Fact]
    public async Task NegativeLimit_DropsEveryMessage()
    {
        (ChatRole, string)[] history = await SendAndGetHistoryAsync(
            new ChatOptions { MaxHistoryMessages = -1 }, "u1");

        Assert.Empty(history);
    }

    private static async Task<(ChatRole, string)[]> SendAndGetHistoryAsync(
        ChatOptions options,
        params string[] messages)
    {
        using HttpClient httpClient = ChatSessionStubHandler.CreateHttpClient();
        ChatSession session = ChatSessionStubHandler.CreateSession(options, httpClient);

        foreach (string message in messages)
        {
            await session.SendCompleteAsync(message, TestContext.Current.CancellationToken);
        }

        return session.History.Select(m => (m.Role, m.Content)).ToArray();
    }
}
