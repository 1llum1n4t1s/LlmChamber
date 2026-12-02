using System.IO;

namespace LlmChamber.Internal;

/// <summary>Unix 系のファイル権限操作。</summary>
internal static class UnixFileModes
{
    /// <summary>Unix 系で所有者・グループ・その他に実行権限（0755）を付与する。Windows では何もしない。</summary>
    internal static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return;

        File.SetUnixFileMode(path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }
}
