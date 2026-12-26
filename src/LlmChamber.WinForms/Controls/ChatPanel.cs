using System.ComponentModel;

namespace LlmChamber.WinForms.Controls;

/// <summary>
/// チャットインターフェースを提供するPanel。
/// メッセージ表示、入力、ストリーミング応答をサポートする。
/// </summary>
public class ChatPanel : Panel
{
    private readonly RichTextBox _chatDisplay;
    private readonly TextBox _inputBox;
    private readonly Button _sendButton;
    private readonly Panel _inputPanel;

    private ILocalLlm? _llmInstance;
    private IChatSession? _chatSession;
    private CancellationTokenSource? _currentCts;
    private bool _isSending;
    private int _sessionVersion;

    /// <summary>LLMインスタンス。設定時にChatSessionが自動作成される。</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ILocalLlm? LlmInstance
    {
        get => _llmInstance;
        set
        {
            _llmInstance = value;
            // LlmInstance変更時は常に新しいChatSessionを作成
            ChatSession = _llmInstance?.CreateChatSession();
        }
    }

    /// <summary>チャットセッション。nullの場合、LlmInstance設定時に自動作成される。</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public IChatSession? ChatSession
    {
        get => _chatSession;
        set
        {
            if (ReferenceEquals(_chatSession, value)) return;
            _sessionVersion++;
            _currentCts?.Cancel();
            _chatSession = value;
        }
    }

    public ChatPanel()
    {
        // チャット表示エリア
        _chatDisplay = new RichTextBox
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            BackColor = Color.White,
            Font = new Font("Segoe UI", 10f),
            ScrollBars = RichTextBoxScrollBars.Vertical,
        };

        // 入力パネル（下部に配置）
        _inputPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 40,
            Padding = new Padding(0, 4, 0, 0),
        };

        // ユーザー入力ボックス
        _inputBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Font = new Font("Segoe UI", 10f),
            PlaceholderText = "メッセージを入力...",
        };
        _inputBox.KeyDown += InputBox_KeyDown;

        // 送信ボタン
        _sendButton = new Button
        {
            Dock = DockStyle.Right,
            Text = "送信",
            Width = 70,
            Font = new Font("Segoe UI", 9f),
            FlatStyle = FlatStyle.System,
        };
        _sendButton.Click += SendButton_Click;

        // 入力パネルにコントロールを追加
        _inputPanel.Controls.Add(_inputBox);
        _inputPanel.Controls.Add(_sendButton);

        // メインパネルに追加
        Controls.Add(_chatDisplay);
        Controls.Add(_inputPanel);
    }

    private void InputBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter && !e.Shift)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            _ = SendMessageAsync();
        }
    }

    private void SendButton_Click(object? sender, EventArgs e)
    {
        _ = SendMessageAsync();
    }

    private async Task SendMessageAsync()
    {
        if (_isSending) return;

        var message = _inputBox.Text.Trim();
        if (string.IsNullOrEmpty(message)) return;

        var session = _chatSession;
        if (session == null)
        {
            AppendMessage("System", "LLMインスタンスが設定されていません。", Color.Red);
            return;
        }

        var sessionVersion = _sessionVersion;
        _isSending = true;
        _inputBox.Clear();
        _inputBox.Enabled = false;
        _sendButton.Enabled = false;

        try
        {
            // ユーザーメッセージを表示
            AppendMessage("User", message, Color.DarkBlue);

            // アシスタントのヘッダーを追加
            AppendAssistantHeader();

            _currentCts = new CancellationTokenSource();

            // ストリーミング応答を処理
            await foreach (var token in session.SendAsync(message, _currentCts.Token))
            {
                if (InvokeRequired)
                {
                    Invoke(() => { if (sessionVersion == _sessionVersion) AppendStreamToken(token); });
                }
                else
                {
                    if (sessionVersion == _sessionVersion) AppendStreamToken(token);
                }
            }

            // 応答の末尾に改行を追加
            if (sessionVersion == _sessionVersion) AppendStreamEnd();
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed && sessionVersion == _sessionVersion) AppendMessageAfterResponse("System", "応答がキャンセルされました。", Color.Gray);
        }
        catch (Exception ex)
        {
            if (!IsDisposed && sessionVersion == _sessionVersion) AppendMessageAfterResponse("System", $"エラー: {ex.Message}", Color.Red);
        }
        finally
        {
            _currentCts?.Dispose();
            _currentCts = null;
            _isSending = false;

            if (IsDisposed)
            {
                // 送信中に破棄されたため、戻す入力欄はない。
            }
            else if (InvokeRequired)
            {
                Invoke(() =>
                {
                    _inputBox.Enabled = true;
                    _sendButton.Enabled = true;
                    _inputBox.Focus();
                });
            }
            else
            {
                _inputBox.Enabled = true;
                _sendButton.Enabled = true;
                _inputBox.Focus();
            }
        }
    }

    /// <summary>送信中の処理をキャンセルする。</summary>
    public void CancelCurrentRequest()
    {
        _currentCts?.Cancel();
    }

    /// <summary>応答の途中で終わったとき、改行してからメッセージを表示する。</summary>
    private void AppendMessageAfterResponse(string role, string text, Color color)
    {
        AppendStreamEnd();
        AppendMessage(role, text, color);
    }

    private void AppendMessage(string role, string text, Color color)
    {
        void DoAppend()
        {
            var startPos = _chatDisplay.TextLength;
            _chatDisplay.AppendText($"{role}: ");
            _chatDisplay.Select(startPos, role.Length + 2);
            _chatDisplay.SelectionColor = color;
            using var boldFont = new Font(_chatDisplay.Font, FontStyle.Bold);
            _chatDisplay.SelectionFont = boldFont;

            _chatDisplay.Select(_chatDisplay.TextLength, 0);
            _chatDisplay.SelectionFont = _chatDisplay.Font;
            _chatDisplay.SelectionColor = _chatDisplay.ForeColor;
            _chatDisplay.AppendText(text);
            _chatDisplay.AppendText(Environment.NewLine + Environment.NewLine);

            _chatDisplay.ScrollToCaret();
        }

        if (InvokeRequired)
            Invoke(DoAppend);
        else
            DoAppend();
    }

    private void AppendAssistantHeader()
    {
        void DoAppend()
        {
            var startPos = _chatDisplay.TextLength;
            _chatDisplay.AppendText("Assistant: ");
            _chatDisplay.Select(startPos, "Assistant: ".Length);
            _chatDisplay.SelectionColor = Color.DarkGreen;
            using var boldFont = new Font(_chatDisplay.Font, FontStyle.Bold);
            _chatDisplay.SelectionFont = boldFont;
            _chatDisplay.Select(_chatDisplay.TextLength, 0);
            _chatDisplay.SelectionFont = _chatDisplay.Font;
            _chatDisplay.SelectionColor = _chatDisplay.ForeColor;
        }

        if (InvokeRequired)
            Invoke(DoAppend);
        else
            DoAppend();
    }

    private void AppendStreamToken(string token)
    {
        _chatDisplay.AppendText(token);
        _chatDisplay.ScrollToCaret();
    }

    private void AppendStreamEnd()
    {
        void DoAppend()
        {
            _chatDisplay.AppendText(Environment.NewLine + Environment.NewLine);
            _chatDisplay.ScrollToCaret();
        }

        if (InvokeRequired)
            Invoke(DoAppend);
        else
            DoAppend();
    }

    /// <summary>チャット表示をクリアする。</summary>
    public void ClearChat()
    {
        _chatDisplay.Clear();
        _chatSession?.ClearHistory();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // 解放は送信処理の finally が行う。
            _currentCts?.Cancel();
        }
        base.Dispose(disposing);
    }
}
