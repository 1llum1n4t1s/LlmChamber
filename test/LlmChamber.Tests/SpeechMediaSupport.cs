using System.IO.Compression;
using System.Net;
using System.Text;
using LlmChamber.Internal;

namespace LlmChamber.Tests;

/// <summary>Speech / Media 系テストが共有する fake と補助（ネットワーク・実バイナリを使わない）。</summary>
internal static class SpeechMediaSupport
{
    /// <summary>OsPlatform / CpuArchitecture が internal のため、判定はここで行う。</summary>
    internal static bool IsWindowsX64 =>
        PlatformInfo.GetCurrentOs() == OsPlatform.Windows && PlatformInfo.GetCurrentArchitecture() == CpuArchitecture.X64;

    internal static bool IsWindows => PlatformInfo.GetCurrentOs() == OsPlatform.Windows;

    internal static HttpResponseMessage Bytes(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    /// <summary>エントリ（パス, 内容）から zip のバイト列を作る。</summary>
    internal static byte[] Zip(params (string Path, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                var entry = archive.CreateEntry(path);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }

        return stream.ToArray();
    }

    /// <summary>
    /// 終了コード・標準エラー・追加処理だけを持つ偽の実行ファイルを作り、そのパスを返す。
    /// Windows は .cmd、それ以外は sh スクリプト。
    /// </summary>
    internal static string FakeExecutable(
        string directory, string name, int exitCode, string stderr = "", bool readsStdin = false,
        string windowsBody = "", string unixBody = "")
    {
        if (IsWindows)
        {
            string path = Path.Combine(directory, name + ".cmd");
            var lines = new List<string> { "@echo off" };
            if (readsStdin) lines.Add("more >nul");
            if (windowsBody.Length > 0) lines.Add(windowsBody);
            if (stderr.Length > 0) lines.Add($"echo {stderr}>&2");
            lines.Add($"exit /b {exitCode}");
            File.WriteAllText(path, string.Join("\r\n", lines) + "\r\n");
            return path;
        }
        else
        {
            string path = Path.Combine(directory, name);
            var lines = new List<string> { "#!/bin/sh" };
            if (readsStdin) lines.Add("cat >/dev/null");
            if (unixBody.Length > 0) lines.Add(unixBody);
            if (stderr.Length > 0) lines.Add($"echo {stderr} 1>&2");
            lines.Add($"exit {exitCode}");
            File.WriteAllText(path, string.Join("\n", lines) + "\n");
            UnixFileModes.MakeExecutable(path);
            return path;
        }
    }

    /// <summary>
    /// 第9引数（-of の値）へ JSON を書く偽の whisper-cli。受け取った -of の値を base.txt、-f の値を audio.txt に残す。
    /// </summary>
    internal static string FakeWhisper(string directory, string json) => FakeExecutable(
        directory, "whisper", exitCode: 0,
        windowsBody: $"echo %~9 >\"%~dp0base.txt\"\r\necho %~4 >\"%~dp0audio.txt\"\r\necho {json} >\"%~9.json\"",
        unixBody: $"printf '%s' \"$9\" > \"$(dirname \"$0\")/base.txt\"\nprintf '%s' \"$4\" > \"$(dirname \"$0\")/audio.txt\"\nprintf '%s' '{json}' > \"$9.json\"");

    /// <summary>
    /// 標準入力を読み、第4引数（--output_file の値）へ "RIFF" を書く偽の piper。
    /// 受け取った --model の値を model.txt に残す。
    /// </summary>
    internal static string FakePiper(string directory) => FakeExecutable(
        directory, "piper", exitCode: 0, readsStdin: true,
        windowsBody: "echo %~2 >\"%~dp0model.txt\"\r\necho RIFF>\"%~4\"",
        unixBody: "printf '%s' \"$2\" > \"$(dirname \"$0\")/model.txt\"\nprintf RIFF > \"$4\"");

    /// <summary>テストごとの一時ディレクトリ。破棄で中身ごと消す。</summary>
    internal sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"llmchamber-sm-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }

    /// <summary>要求 URL を記録し、URL から応答を決める HTTP ハンドラー。</summary>
    internal sealed class StubHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string url = request.RequestUri!.ToString();
            Urls.Add(url);
            return Task.FromResult(respond(url));
        }
    }

    /// <summary>応答の途中でエラーになるボディ（先頭のバイトを返した後に IOException）。</summary>
    internal static HttpResponseMessage BrokenAfter(byte[] firstBytes) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream(firstBytes)) };

    private sealed class BrokenStream(byte[] firstBytes) : Stream
    {
        private bool _served;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_served) throw new IOException("connection reset");
            _served = true;
            firstBytes.CopyTo(buffer);
            return ValueTask.FromResult(firstBytes.Length);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>同期的に記録する IProgress（Progress&lt;T&gt; の非同期投稿を避ける）。</summary>
    internal sealed class InlineProgress : IProgress<DownloadProgress>
    {
        public List<DownloadProgress> Updates { get; } = [];

        public void Report(DownloadProgress value) => Updates.Add(value);
    }
}
