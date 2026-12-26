using System.IO;

namespace LlmChamber.Internal;

/// <summary>一時ファイルの後始末。削除の失敗で、処理の成否や本来の例外を変えない。</summary>
internal static class TemporaryFiles
{
    public static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // ウイルス対策ソフトなどが使用中の場合がある。
        }
    }

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 同上。
        }
    }
}
