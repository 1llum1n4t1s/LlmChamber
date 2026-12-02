using System.Diagnostics;
using System.Text;

namespace LlmChamber.Tests;

/// <summary>
/// 子プロセスを使うテスト向けの短命な外部コマンド。起動が速い cmd.exe（Windows）と /bin/sh（それ以外）だけを使う。
/// PowerShell は起動に数百 ms かかり、1 件のテスト予算（50 ms）を超えるため使わない。
/// </summary>
internal static class ShellChild
{
    /// <summary>標準エラーに <paramref name="text"/> を 1 行書いて <paramref name="exitCode"/> で終了する。</summary>
    public static ProcessStartInfo Exit(int exitCode, string text, bool redirectStandardOutput = true) =>
        Command(
            $">&2 echo {text}& exit {exitCode}",
            $"echo '{text}' >&2; exit {exitCode}",
            redirectStandardOutput);

    /// <summary>何も出力せず終了コード 0 で終了する。</summary>
    public static ProcessStartInfo Silent(bool redirectStandardOutput = true) =>
        Command("exit 0", "exit 0", redirectStandardOutput);

    /// <summary>約 30 秒生き続ける（呼び出し側が終了させる前提）。</summary>
    public static ProcessStartInfo Hang(bool redirectStandardOutput = true) =>
        Command("ping -n 30 127.0.0.1 >nul", "sleep 30", redirectStandardOutput);

    /// <summary>標準入力を標準エラーへ写して終了する。</summary>
    public static ProcessStartInfo EchoStandardInputToStandardError()
    {
        ProcessStartInfo startInfo = Command(">&2 sort", "cat >&2");
        startInfo.RedirectStandardInput = true;
        return startInfo;
    }

    /// <summary>パイプの容量を超える量を標準エラーへ書き、<paramref name="exitCode"/> で終了する。</summary>
    public static ProcessStartInfo FloodStandardError(int lines, string text, int exitCode, bool redirectStandardOutput = true) =>
        Command(
            $"(for /L %i in (1,1,{lines}) do @>&2 echo {text}) & exit {exitCode}",
            $"i=0; while [ $i -lt {lines} ]; do echo '{text}' >&2; i=$((i+1)); done; exit {exitCode}",
            redirectStandardOutput);

    /// <summary>パイプの容量を超える量を標準出力へ書いて終了コード 0 で終了する。</summary>
    public static ProcessStartInfo FloodStandardOutput(int lines, string text) =>
        Command(
            $"for /L %i in (1,1,{lines}) do @echo {text}",
            $"i=0; while [ $i -lt {lines} ]; do echo '{text}'; i=$((i+1)); done");

    /// <summary>子プロセスの標準エラーが 1 行分書き出す改行付きの文字列。</summary>
    public static string Line(string text) => text + Environment.NewLine;

    /// <summary><paramref name="directory"/> に、引数を無視する実行可能なスクリプトを書いてパスを返す。</summary>
    public static string WriteScript(string directory, string name, string windowsBody, string unixBody)
    {
        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsWindows())
        {
            string path = Path.Combine(directory, name + ".cmd");
            File.WriteAllText(path, "@echo off\r\n" + windowsBody + "\r\n", Encoding.ASCII);
            return path;
        }

        string unixPath = Path.Combine(directory, name);
        File.WriteAllText(unixPath, "#!/bin/sh\n" + unixBody + "\n", new UTF8Encoding(false));
        File.SetUnixFileMode(unixPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return unixPath;
    }

    private static ProcessStartInfo Command(string windowsCommand, string unixCommand, bool redirectStandardOutput = true)
    {
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = redirectStandardOutput,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = "cmd.exe";
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(windowsCommand);
        }
        else
        {
            startInfo.FileName = "/bin/sh";
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(unixCommand);
        }

        return startInfo;
    }
}
