using System.Diagnostics;

namespace LlmChamber.Internal;

/// <summary>tar 子プロセスの完了待機の共通処理。</summary>
internal static class TarProcessWaiter
{
    /// <summary>
    /// stderr を先に吸い出して終了を待つ。キャンセル時はプロセスを終了させて元のキャンセルを再スローし、
    /// 非0終了では createFailure が返す例外を投げる。
    /// </summary>
    internal static async Task WaitAsync(
        Process process,
        Func<int, string, Exception> createFailure,
        CancellationToken cancellationToken)
    {
        // Wait後の読み取りでは、tarが大量にstderrを出力したときに
        // pipeバッファが埋まりデッドロックするため、先に非同期で吸い出す。
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // 呼び出し元のキャンセルを優先する。
            }

            // 終了・stderrの回収失敗で、元のキャンセルを置き換えない。
            try { await process.WaitForExitAsync(CancellationToken.None); } catch { /* ベストエフォート */ }
            try { await stderrTask; } catch { /* ベストエフォート */ }

            throw;
        }

        string error = await stderrTask;
        if (process.ExitCode != 0)
        {
            throw createFailure(process.ExitCode, error);
        }
    }
}
