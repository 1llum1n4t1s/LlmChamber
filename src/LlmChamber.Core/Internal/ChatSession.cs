using System.Runtime.CompilerServices;
using System.Text;
using LlmChamber.Internal.Api;

namespace LlmChamber.Internal;

/// <summary>IChatSessionの実装。</summary>
internal sealed class ChatSession : IChatSession
{
    private readonly OllamaApiClient _apiClient;
    private readonly string _model;
    private readonly Func<CancellationToken, Task>? _ensureInitialized;
    private readonly List<ChatMessage> _history = [];
    private readonly object _historyLock = new();
    /// <summary>ClearHistory のたびに増やし、クリア前に始まった送信の応答だけが履歴へ残るのを防ぐ。</summary>
    private int _historyGeneration;

    public ChatSession(OllamaApiClient apiClient, string model, ChatOptions? options = null,
        Func<CancellationToken, Task>? ensureInitialized = null)
    {
        _apiClient = apiClient;
        _model = model;
        _ensureInitialized = ensureInitialized;
        Options = options ?? new ChatOptions();

        // システムプロンプトがあれば履歴に追加
        if (Options.SystemPrompt is not null)
        {
            _history.Add(ChatMessage.FromSystem(Options.SystemPrompt));
        }
    }

    public ChatOptions Options { get; }

    public IReadOnlyList<ChatMessage> History
    {
        get
        {
            lock (_historyLock)
            {
                return _history.ToList();
            }
        }
    }

    public IAsyncEnumerable<string> SendAsync(
        string message,
        CancellationToken cancellationToken = default)
        => SendAsync(message, images: null, cancellationToken);

    public async IAsyncEnumerable<string> SendAsync(
        string message,
        IReadOnlyList<byte[]>? images,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_ensureInitialized is not null)
            await _ensureInitialized(cancellationToken);

        var (userMessage, generation, messages) = AddUserMessage(message, images);
        bool success = false;

        try
        {
            var sb = new StringBuilder();

            await foreach (string chunk in _apiClient.ChatStreamAsync(
                _model, messages, ResolveInferenceOptions(), cancellationToken))
            {
                sb.Append(chunk);
                yield return chunk;
            }

            AddAssistantMessage(sb.ToString(), generation);
            success = true;
        }
        finally
        {
            // API失敗・キャンセル時はユーザーメッセージをロールバック
            if (!success) RemoveMessage(userMessage);
        }
    }

    public Task<string> SendCompleteAsync(
        string message,
        CancellationToken cancellationToken = default)
        => SendCompleteAsync(message, images: null, cancellationToken);

    public async Task<string> SendCompleteAsync(
        string message,
        IReadOnlyList<byte[]>? images,
        CancellationToken cancellationToken = default)
    {
        if (_ensureInitialized is not null)
            await _ensureInitialized(cancellationToken);

        var (userMessage, generation, messages) = AddUserMessage(message, images);

        try
        {
            string response = await _apiClient.ChatCompleteAsync(
                _model, messages, ResolveInferenceOptions(), cancellationToken);

            AddAssistantMessage(response, generation);
            return response;
        }
        catch
        {
            // API失敗時はユーザーメッセージをロールバック
            RemoveMessage(userMessage);
            throw;
        }
    }

    public void ClearHistory()
    {
        lock (_historyLock)
        {
            // システムプロンプトは保持
            _history.RemoveAll(static m => m.Role != ChatRole.System);
            _historyGeneration++;
        }
    }

    /// <summary>ユーザーの発言を履歴へ加え、その時点の送信内容を返す（並行する送信の発言が混ざらないよう一体で行う）。</summary>
    private (ChatMessage Message, int Generation, IReadOnlyList<OllamaRequestMessage> Messages) AddUserMessage(string content, IReadOnlyList<byte[]>? images)
    {
        ChatMessage message = images is { Count: > 0 }
            ? ChatMessage.FromUser(content, images)
            : ChatMessage.FromUser(content);
        lock (_historyLock)
        {
            _history.Add(message);
            return (message, _historyGeneration, BuildOllamaMessages());
        }
    }

    /// <summary>この送信が追加したメッセージだけを取り除く（同じ内容の別の発言は残すため参照で比べる）。</summary>
    private void RemoveMessage(ChatMessage message)
    {
        lock (_historyLock)
        {
            _history.RemoveAll(m => ReferenceEquals(m, message));
        }
    }

    private void AddAssistantMessage(string content, int generation)
    {
        lock (_historyLock)
        {
            if (generation != _historyGeneration) return;
            _history.Add(ChatMessage.FromAssistant(content));
            TrimHistory();
        }
    }

    private void TrimHistory()
    {
        if (Options.MaxHistoryMessages is not { } max) return;

        int systemCount = _history.Count(m => m.Role == ChatRole.System);
        int excess = _history.Count - systemCount - max;
        if (excess <= 0) return;

        int removed = 0;
        for (int i = 0; removed < excess && i < _history.Count;)
        {
            if (_history[i].Role != ChatRole.System)
            {
                _history.RemoveAt(i);
                removed++;
            }
            else
            {
                i++;
            }
        }
    }

    /// <summary>ユーザー指定のInferenceOptionsがなければプリセットデフォルトを返す。</summary>
    private InferenceOptions? ResolveInferenceOptions()
    {
        if (Options.InferenceOptions is not null) return Options.InferenceOptions;

        // プリセットのデフォルト推論パラメータを適用
        var preset = OllamaModels.FindPreset(_model);
        return preset?.DefaultInferenceOptions;
    }

    /// <summary>履歴を送信形式へ変換する。_historyLock を取得して呼ぶ。</summary>
    private IReadOnlyList<OllamaRequestMessage> BuildOllamaMessages()
        => _history.Select(m => new OllamaRequestMessage
        {
            Role = m.Role switch
            {
                ChatRole.System => "system",
                ChatRole.User => "user",
                ChatRole.Assistant => "assistant",
                _ => "user",
            },
            Content = m.Content,
            Images = OllamaApiClient.FilterImages(m.Images),
        }).ToList();
}
