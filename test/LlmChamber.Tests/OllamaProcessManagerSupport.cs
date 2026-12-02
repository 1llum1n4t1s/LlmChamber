using System.Net;
using System.Net.Sockets;
using System.Text;
using LlmChamber.Internal;

namespace LlmChamber.Tests;

/// <summary>
/// <see cref="OllamaProcessManager"/> が選んだポートに素早く待ち受けるヘルスチェック用サーバー。
/// localhost への接続は IPv6 → IPv4 の順に試され、閉じたポートへの失敗は Windows で 1 回あたり約 1 秒かかる。
/// そのためデュアルスタック（IPv6Any + DualMode）で、Process.Start より前に決まるポートへ先に bind する。
/// </summary>
internal sealed class FakeHealthServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _requests;

    /// <summary>manager がポートを決めたら待ち受けを始める。<paramref name="respond"/> は 0 始まりの要求番号から状態コードを返し、null なら接続を切る。</summary>
    public FakeHealthServer(OllamaProcessManager manager, Func<int, int?> respond, int ignoredPort = 0)
    {
        _loop = Task.Run(() => RunAsync(manager, respond, ignoredPort));
    }

    public int Requests => Volatile.Read(ref _requests);

    public static FakeHealthServer Healthy(OllamaProcessManager manager, int ignoredPort = 0) =>
        new(manager, _ => 200, ignoredPort);

    private async Task RunAsync(OllamaProcessManager manager, Func<int, int?> respond, int ignoredPort)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        int port;
        while ((port = manager.Port) == 0 || port == ignoredPort)
        {
            if (_stop.IsCancellationRequested || DateTime.UtcNow > deadline) return;
            await Task.Yield();
        }

        TcpListener listener = Listen(port);
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using TcpClient client = await listener.AcceptTcpClientAsync(_stop.Token);
                await ServeAsync(client, respond(Interlocked.Increment(ref _requests) - 1));
            }
        }
        catch (OperationCanceledException)
        {
            // 停止要求。
        }
        finally
        {
            listener.Stop();
        }
    }

    private static TcpListener Listen(int port)
    {
        try
        {
            var dual = new TcpListener(IPAddress.IPv6Any, port);
            dual.Server.DualMode = true;
            dual.Start();
            return dual;
        }
        catch (SocketException)
        {
            var ipv4 = new TcpListener(IPAddress.Any, port);
            ipv4.Start();
            return ipv4;
        }
    }

    private async Task ServeAsync(TcpClient client, int? status)
    {
        if (status is null) return;

        NetworkStream stream = client.GetStream();
        var buffer = new byte[4096];
        // 要求は 1 回の読み取りで届く大きさ。内容は見ずに、届いたら応答する。
        int received = await stream.ReadAsync(buffer, _stop.Token);
        if (received == 0) return;

        byte[] response = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(response, _stop.Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
    }
}

/// <summary>偽の ollama 実行ファイル（引数 serve を受けるスクリプト）を作る。</summary>
internal static class FakeOllama
{
    /// <summary>起動引数・環境変数を env.txt / args.txt へ書き、alive.lock を開いたまま約 30 秒生き続ける。</summary>
    public static string Serving(string directory) => ShellChild.WriteScript(
        directory,
        "ollama-serving",
        windowsBody:
            "> \"%~dp0args.txt\" echo %*\r\n" +
            "(echo %OLLAMA_HOST%&echo %OLLAMA_MODELS%) > \"%~dp0env.txt\"\r\n" +
            "> \"%~dp0alive.lock\" ping -n 30 127.0.0.1",
        unixBody:
            "d=$(dirname \"$0\")\n" +
            "echo \"$@\" > \"$d/args.txt\"\n" +
            "echo \"$OLLAMA_HOST\" > \"$d/env.txt\"\n" +
            "echo \"$OLLAMA_MODELS\" >> \"$d/env.txt\"\n" +
            "exec sleep 30");

    /// <summary>標準エラーに <paramref name="text"/> を書いて <paramref name="exitCode"/> で終了する。</summary>
    public static string Crashing(string directory, string text, int exitCode) => ShellChild.WriteScript(
        directory,
        "ollama-crashing",
        windowsBody: $"1>&2 echo {text}\r\nexit /b {exitCode}",
        unixBody: $"echo '{text}' >&2\nexit {exitCode}");

    /// <summary>標準エラーに 1 行 <paramref name="text"/> を書いてから約 30 秒生き続ける。</summary>
    public static string Hanging(string directory, string text) => ShellChild.WriteScript(
        directory,
        "ollama-hanging",
        windowsBody: $"1>&2 echo {text}\r\nping -n 30 127.0.0.1 >nul",
        unixBody: $"echo '{text}' >&2\nexec sleep 30");

    /// <summary>標準エラーへ 1 行 <paramref name="lineLength"/> 文字の行を <paramref name="lines"/> 行書いて終了コード 1 で終了する。</summary>
    public static string Flooding(string directory, int lines, int lineLength) => ShellChild.WriteScript(
        directory,
        "ollama-flooding",
        windowsBody:
            $"set \"line={new string('x', lineLength)}\"\r\n" +
            $"for /L %%i in (1,1,{lines}) do 1>&2 echo %line%\r\n" +
            "exit /b 1",
        unixBody:
            $"line={new string('x', lineLength)}\n" +
            $"i=0; while [ $i -lt {lines} ]; do echo \"$line\" >&2; i=$((i+1)); done\n" +
            "exit 1");
}
