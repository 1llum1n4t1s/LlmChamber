using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace LlmChamber.Internal;

/// <summary>
/// 外部プロセスを起動し、stderr を収集して終了を待つ共通処理。
/// 例外の型・文言と終了コードの判定は呼び出し側が決める。
/// </summary>
internal static class ProcessRunner
{
    private static readonly TimeSpan KillWaitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// プロセスを起動して終了を待ち、終了コードと stderr を返す。
    /// キャンセル時は子プロセスツリーを強制終了して <see cref="OperationCanceledException"/> を再スローする。
    /// </summary>
    /// <param name="startInfo">stdout / stderr をリダイレクトした起動情報。</param>
    /// <param name="createException">起動または stdin への書き込みに失敗したときにスローする例外の生成関数（理由と元の例外を受け取る）。</param>
    /// <param name="stdinWriter">起動後、終了待ちの前に実行する stdin 書き込み処理（任意）。</param>
    /// <param name="cancellationToken">キャンセルトークン。</param>
    internal static async Task<(int ExitCode, string StandardError)> RunAsync(
        ProcessStartInfo startInfo,
        Func<string, Exception, Exception> createException,
        Func<Process, CancellationToken, Task>? stdinWriter,
        CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            startInfo.KillOnParentExit = true;
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw createException($"プロセスの起動に失敗しました: {ex.Message}", ex);
        }

        var stderrBuilder = new StringBuilder();
        process.OutputDataReceived += (_, _) => { /* stdout を drain（パイプ詰まり防止） */ };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderrBuilder.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        IOException? stdinError = null;
        try
        {
            if (stdinWriter is not null)
            {
                try
                {
                    await stdinWriter(process, cancellationToken);
                }
                catch (IOException ex)
                {
                    // 子プロセスが入力を読み終える前に終了した。終了コードと stderr を優先して伝える。
                    stdinError = ex;
                    try { process.StandardInput.Close(); } catch { /* ignore */ }
                }
            }

            await process.WaitForExitAsync(cancellationToken);
        }
        catch
        {
            // 子プロセスを残さず、呼び出し側が一時ファイルを削除できるよう終了まで待つ
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(KillWaitTimeout);
            }
            catch { /* ignore */ }
            throw;
        }

        // 非同期出力ハンドラが完全にフラッシュされるよう、同期 WaitForExit() で確実に待つ
        try { process.WaitForExit(); } catch { /* ignore */ }

        if (stdinError is not null && process.ExitCode == 0)
        {
            throw createException($"プロセスへの入力の書き込みに失敗しました: {stdinError.Message}", stdinError);
        }

        return (process.ExitCode, stderrBuilder.ToString());
    }
}
