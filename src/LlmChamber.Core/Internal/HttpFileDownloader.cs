using System.IO;
using System.Net.Http;

namespace LlmChamber.Internal;

/// <summary>HTTP 応答をファイルへ転送する。</summary>
internal static class HttpFileDownloader
{
    private const int BufferSize = 81920;

    /// <summary>URL を取得して targetPath へ書き込む。部分ファイルの削除・例外の包み直しは呼び出し側が行う。</summary>
    public static async Task DownloadAsync(
        HttpClient client, string url, string targetPath, IProgress<DownloadProgress>? progress,
        string progressMessage, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await SendAsync(client, request, cancellationToken);
        response.EnsureSuccessStatusCode();

        long? totalBytes = response.Content.Headers.ContentLength;
        await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await DownloadAsync(contentStream, totalBytes, targetPath, progress, progressMessage, cancellationToken);
    }

    /// <summary>
    /// ヘッダーまでを受信する。HttpClient の Timeout による中断は、呼び出し元のキャンセルと区別できるよう
    /// HttpRequestException に変換する。
    /// </summary>
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            throw new HttpRequestException($"サーバーの応答が時間内に得られませんでした: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// URL を一意名の一時ファイルへ取得し、完了後に targetPath へ置き換える。失敗時は一時ファイルを削除する。
    /// </summary>
    public static async Task DownloadAtomicallyAsync(
        HttpClient client, string url, string targetPath, IProgress<DownloadProgress>? progress,
        string progressMessage, CancellationToken cancellationToken)
    {
        DeleteStaleTemporaryFiles(targetPath);
        string tmpPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await DownloadAsync(client, url, tmpPath, progress, progressMessage, cancellationToken);
            try
            {
                File.Move(tmpPath, targetPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && File.Exists(targetPath))
            {
                // 別のプロセスが先に同じファイルを完成させて使用中。そのまま使う。
            }
        }
        finally
        {
            TemporaryFiles.TryDeleteFile(tmpPath);
        }
    }

    /// <summary>強制終了で残った古い一時ファイルを消す。取得中のものに触れないよう、1日以上更新のないものに限る。</summary>
    private static void DeleteStaleTemporaryFiles(string targetPath)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(targetPath))!;
        foreach (string path in Directory.EnumerateFiles(directory, Path.GetFileName(targetPath) + "*.tmp"))
        {
            if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-1)) TemporaryFiles.TryDeleteFile(path);
        }
    }

    public static async Task DownloadAsync(
        Stream contentStream, long? totalBytes, string targetPath, IProgress<DownloadProgress>? progress,
        string progressMessage, CancellationToken cancellationToken)
    {
        await using (var fileStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
        {
            byte[] buffer = new byte[BufferSize];
            long totalRead = 0;
            int bytesRead;
            while ((bytesRead = await contentStream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                totalRead += bytesRead;
                double? percentage = totalBytes.HasValue ? (double)totalRead / totalBytes.Value * 100.0 : null;
                progress?.Report(new DownloadProgress(totalRead, totalBytes, percentage, progressMessage));
            }
        }
    }
}
