using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using Microsoft.Extensions.Options;

namespace LlmChamber.Internal;

/// <summary>
/// Ollamaプロセスのライフサイクル管理。
/// アプリローカルに隔離された環境でOllamaを起動・停止する。
/// </summary>
internal sealed class OllamaProcessManager : IAsyncDisposable, IDisposable
{
    private const int MaxStartupStandardErrorChars = 64 * 1024;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly LlmChamberOptions _options;
    /// <summary>_process・_ready・_disposed の変更と、Process オブジェクトの参照を保護する。</summary>
    private readonly object _stateLock = new();
    private Process? _process;
    private bool _ready;
    private volatile int _port;
    private volatile bool _disposed;

    public OllamaProcessManager(IOptions<LlmChamberOptions> options)
    {
        _options = options.Value;
    }

    /// <summary>Ollamaプロセスが使用中のポート。</summary>
    public int Port => _port;

    /// <summary>ヘルスチェックに通ったプロセスが稼働中かどうか。</summary>
    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _ready && _process is { HasExited: false };
            }
        }
    }

    /// <summary>Ollama APIのベースURL。</summary>
    public string BaseUrl => $"http://localhost:{_port}";

    /// <summary>
    /// Ollamaプロセスを起動する。既に稼働中の場合はno-op。
    /// </summary>
    public async Task StartAsync(string binaryPath, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsRunning) return;
            // 自ら終了した前回のプロセスを片付ける。
            TakeProcess()?.Dispose();

            _port = PortFinder.FindAvailablePort();
            string modelDir = _options.SharedModelDirectory
                ?? Path.Combine(_options.CacheDirectory, "models");

            try
            {
                Directory.CreateDirectory(modelDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ProcessStartException(
                    $"モデルの保存先を作成できませんでした: {ex.Message}", standardError: null, ex);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = binaryPath,
                Arguments = "serve",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (OperatingSystem.IsWindows())
            {
                // アプリが強制終了しても、推論プロセスを含めて Ollama を残さない。
                // Linux では直接の子だけが即死し、推論プロセスがモデルを抱えたまま残るため使わない。
                startInfo.KillOnParentExit = true;
            }

            startInfo.Environment["OLLAMA_HOST"] = $"localhost:{_port}";
            startInfo.Environment["OLLAMA_MODELS"] = modelDir;

            var standardErrorLock = new object();
            StringBuilder? standardError = new();
            var process = new Process { StartInfo = startInfo };
            // 子プロセスの停止を防がないよう標準出力は読み捨てる。
            process.OutputDataReceived += static (_, _) => { };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (standardErrorLock)
                {
                    if (standardError is not null)
                    {
                        AppendStartupStandardError(standardError, e.Data);
                    }
                }
            };

            try
            {
                // 起動と登録を一体にし、同時に破棄されても管理外のプロセスを残さない。
                lock (_stateLock)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (!process.Start())
                    {
                        throw new ProcessStartException("Ollamaプロセスの起動に失敗しました。");
                    }

                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    _process = process;
                }
            }
            catch (Exception ex)
            {
                process.Dispose();
                if (ex is Win32Exception)
                {
                    throw new ProcessStartException(
                        $"Ollamaプロセスの起動に失敗しました: {ex.Message}", standardError: null, ex);
                }
                throw;
            }

            // ヘルスチェック
            try
            {
                await WaitForReadyAsync(process, standardError, standardErrorLock, cancellationToken);
                lock (_stateLock)
                {
                    if (!ReferenceEquals(_process, process)) throw new InvalidOperationException();
                    _ready = true;
                }
                lock (standardErrorLock)
                {
                    // 起動成功後は stderr を drain しつつ、内部に保持しない。
                    standardError = null;
                }
            }
            catch (Exception ex)
            {
                if (TakeProcess() is null && ex is not OperationCanceledException)
                {
                    // 起動待ちの間に Dispose / StopAsync がプロセスを片付けた。
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    throw new ProcessStartException("Ollamaプロセスは起動待ちの間に停止されました。", standardError: null, ex);
                }

                // ヘルスチェック失敗時はプロセスをクリーンアップして再試行可能にする
                KillAndDispose(process);
                throw;
            }
        }
        finally
        {
            _startLock.Release();
        }
    }

    /// <summary>Ollamaプロセスを停止する。</summary>
    public async Task StopAsync()
    {
        using Process? process = TakeProcess();
        if (process is null || process.HasExited) return;

        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync().WaitAsync(_options.ShutdownTimeout);
    }

    /// <summary>管理対象のプロセスを外して返す。以後の後始末は呼び出し側だけが行う。</summary>
    private Process? TakeProcess()
    {
        lock (_stateLock)
        {
            Process? process = _process;
            _process = null;
            _ready = false;
            return process;
        }
    }

    private static void KillAndDispose(Process? process)
    {
        try { process?.Kill(entireProcessTree: true); } catch { /* ベストエフォート */ }
        process?.Dispose();
    }

    private async Task WaitForReadyAsync(
        Process process,
        StringBuilder standardError,
        object standardErrorLock,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_options.StartupTimeout);

        using HttpClient client = LocalHttpClient.Create();
        string versionUrl = BaseUrl + "/api/version";

        while (!cts.Token.IsCancellationRequested)
        {
            try
            {
                using var response = await client.GetAsync(versionUrl, cts.Token);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // まだ準備できていない
            }
            catch (TaskCanceledException) when (cts.Token.IsCancellationRequested)
            {
                break;
            }

            if (process.HasExited)
            {
                break;
            }

            try
            {
                await Task.Delay(250, cts.Token);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // StartupTimeoutによるキャンセル → ループを抜けてProcessStartExceptionへ
                break;
            }
        }

        // ユーザーキャンセルはそのまま伝播
        cancellationToken.ThrowIfCancellationRequested();

        // プロセスがクラッシュしていないか確認
        if (process.HasExited)
        {
            await process.WaitForExitAsync(CancellationToken.None);
            // 非同期出力イベントの最終行までフラッシュする。
            process.WaitForExit();
            string? standardErrorText = GetStartupStandardError(standardError, standardErrorLock);

            throw new ProcessStartException(
                $"Ollamaプロセスがクラッシュしました (exit code: {process.ExitCode})。",
                standardErrorText);
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // 起動タイムアウトを主例外として保つため、停止失敗は後段の cleanup に委ねる。
        }

        try
        {
            await process.WaitForExitAsync(CancellationToken.None)
                .WaitAsync(_options.ShutdownTimeout);
            process.WaitForExit();
        }
        catch
        {
            // 終了待機に失敗しても、取得済みの stderr を伴う起動タイムアウトを返す。
        }

        string? timeoutStandardError = GetStartupStandardError(standardError, standardErrorLock);
        throw new ProcessStartException(
            $"Ollamaプロセスのヘルスチェックがタイムアウトしました ({_options.StartupTimeout.TotalSeconds}秒)。",
            timeoutStandardError);
    }

    private static void AppendStartupStandardError(StringBuilder destination, string line)
    {
        int remaining = MaxStartupStandardErrorChars - destination.Length;
        if (remaining <= 0) return;

        int characterCount = Math.Min(line.Length, remaining);
        destination.Append(line.AsSpan(0, characterCount));
        if (characterCount == line.Length && destination.Length < MaxStartupStandardErrorChars)
        {
            destination.AppendLine();
        }
    }

    private static string? GetStartupStandardError(StringBuilder standardError, object standardErrorLock)
    {
        lock (standardErrorLock)
        {
            return standardError.Length == 0
                ? null
                : standardError.ToString().TrimEnd();
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        // _startLock は破棄しない（起動処理が解放する可能性があり、待機ハンドルも確保していない）。
        await StopAsync();
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        KillAndDispose(TakeProcess());
    }
}
