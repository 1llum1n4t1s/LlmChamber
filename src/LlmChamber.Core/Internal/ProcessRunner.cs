using System.Diagnostics;
using System.Text;

namespace LlmChamber.Internal;

/// <summary>
/// 外部プロセスを起動し、stderr を収集して終了を待つ共通処理。
/// 例外の型・文言と終了コードの判定は呼び出し側が決める。
/// </summary>
internal static class ProcessRunner
{
    /// <summary>
    /// プロセスを起動して終了を待ち、終了コードと stderr を返す。
    /// キャンセル時は子プロセスツリーを強制終了して <see cref="OperationCanceledException"/> を再スローする（終了は待たない）。
    /// </summary>
    /// <param name="startInfo">stdout / stderr をリダイレクトした起動情報。</param>
    /// <param name="startFailed"><see cref="Process.Start(ProcessStartInfo)"/> が null を返したときにスローする例外の生成関数。</param>
    /// <param name="stdinWriter">起動後、終了待ちの前に実行する stdin 書き込み処理（任意）。</param>
    /// <param name="cancellationToken">キャンセルトークン。</param>
    internal static async Task<(int ExitCode, string StandardError)> RunAsync(
        ProcessStartInfo startInfo,
        Func<Exception> startFailed,
        Func<Process, CancellationToken, Task>? stdinWriter,
        CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo) ?? throw startFailed();

        var stderrBuilder = new StringBuilder();
        process.OutputDataReceived += (_, _) => { /* stdout を drain（パイプ詰まり防止） */ };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderrBuilder.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            if (stdinWriter is not null)
            {
                await stdinWriter(process, cancellationToken);
            }

            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // キャンセル時に子プロセスが孤児化しないように強制終了
            try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
            throw;
        }

        // 非同期出力ハンドラが完全にフラッシュされるよう、同期 WaitForExit() で確実に待つ
        try { process.WaitForExit(); } catch { /* ignore */ }

        return (process.ExitCode, stderrBuilder.ToString());
    }
}
