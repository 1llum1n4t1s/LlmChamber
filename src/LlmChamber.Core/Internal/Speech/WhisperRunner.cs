using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using LlmChamber.Speech;

namespace LlmChamber.Internal.Speech;

/// <summary>
/// whisper-cli プロセスを起動して文字起こしを実行する。
/// 入力は whisper-cli が読める WAV / MP3 / OGG / FLAC（形式の判定と 16kHz への変換は whisper-cli が行う）。
/// </summary>
internal sealed class WhisperRunner
{
    private readonly string _binaryPath;
    private readonly string _modelPath;

    public WhisperRunner(string binaryPath, string modelPath)
    {
        _binaryPath = binaryPath;
        _modelPath = modelPath;
    }

    /// <summary>
    /// 音声ファイルを文字起こしする。
    /// </summary>
    public async Task<TranscriptionResult> TranscribeAsync(
        string audioFilePath,
        TranscribeOptions? options,
        CancellationToken cancellationToken = default)
    {
        options ??= new TranscribeOptions();

        // JSON 出力用の一時ファイル
        string outputBase = Path.Combine(Path.GetTempPath(), $"whisper-{Guid.NewGuid():N}");
        string jsonOutputPath = outputBase + ".json";

        var args = BuildArguments(_modelPath, audioFilePath, outputBase, options);

        var psi = new ProcessStartInfo
        {
            FileName = _binaryPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_binaryPath) ?? Environment.CurrentDirectory,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        try
        {
            var (exitCode, stderr) = await ProcessRunner.RunAsync(
                psi,
                (reason, ex) => new SpeechRuntimeException($"whisper-cli {reason}", null, null, ex),
                stdinWriter: null,
                cancellationToken);

            if (exitCode != 0)
            {
                throw new SpeechRuntimeException(
                    $"whisper-cli の実行に失敗しました (exit {exitCode})。",
                    exitCode, stderr);
            }

            if (!File.Exists(jsonOutputPath))
            {
                throw new SpeechRuntimeException(
                    "whisper-cli の出力JSONが見つかりません。",
                    exitCode, stderr);
            }

            string json = await File.ReadAllTextAsync(jsonOutputPath, cancellationToken);
            try
            {
                return ParseWhisperJson(json, options.IncludeSegments);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                throw new SpeechRuntimeException("whisper-cli の出力JSONを解析できません。", exitCode, stderr, ex);
            }
        }
        finally
        {
            // 一時ファイルクリーンアップ
            if (File.Exists(jsonOutputPath))
            {
                try { File.Delete(jsonOutputPath); } catch { /* ignore */ }
            }
        }
    }

    /// <summary>whisper-cli に渡す引数を組み立てる。</summary>
    internal static List<string> BuildArguments(
        string modelPath, string audioFilePath, string outputBase, TranscribeOptions options)
    {
        var args = new List<string>
        {
            "-m", modelPath,
            "-f", audioFilePath,
            "-t", options.Threads.ToString(CultureInfo.InvariantCulture),
            "-oj", // JSON 出力
            "-of", outputBase,
            "--no-prints", // verbose ログを抑制
        };

        bool hasExplicitLanguage = !string.IsNullOrWhiteSpace(options.Language) &&
            !options.Language.Equals("auto", StringComparison.OrdinalIgnoreCase);
        args.Add("-l");
        args.Add(hasExplicitLanguage ? options.Language! : "auto");

        if (options.TranslateToEnglish)
        {
            args.Add("-tr");
        }

        return args;
    }

    /// <summary>
    /// whisper.cpp の JSON 出力をパースする。
    /// 構造例: { "transcription": [ { "timestamps": { "from": "00:00:00,000", "to": "..." }, "text": "..." } ] }
    /// </summary>
    internal static TranscriptionResult ParseWhisperJson(string json, bool includeSegments)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // 言語検出結果
        string? language = null;
        if (root.TryGetProperty("result", out var resultEl) &&
            resultEl.TryGetProperty("language", out var langEl) &&
            langEl.ValueKind == JsonValueKind.String)
        {
            language = langEl.GetString();
        }

        var segments = new List<TranscriptionSegment>();
        var fullText = new StringBuilder();

        if (root.TryGetProperty("transcription", out var transcriptionEl) &&
            transcriptionEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in transcriptionEl.EnumerateArray())
            {
                string text = item.TryGetProperty("text", out var textEl) ? textEl.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(text)) continue;

                fullText.Append(text);

                if (includeSegments && item.TryGetProperty("timestamps", out var tsEl))
                {
                    TimeSpan start = ParseTimestamp(tsEl.TryGetProperty("from", out var fromEl) ? fromEl.GetString() : null);
                    TimeSpan end = ParseTimestamp(tsEl.TryGetProperty("to", out var toEl) ? toEl.GetString() : null);
                    segments.Add(new TranscriptionSegment(start, end, text.Trim()));
                }
            }
        }

        TimeSpan? duration = segments.Count > 0 ? segments[^1].End : null;

        return new TranscriptionResult(
            fullText.ToString().Trim(),
            duration,
            includeSegments && segments.Count > 0 ? segments : null,
            language);
    }

    /// <summary>"00:00:01,500" 形式のタイムスタンプを TimeSpan に変換する。</summary>
    internal static TimeSpan ParseTimestamp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return TimeSpan.Zero;

        // "00:00:01,500" → hh:mm:ss,fff
        string normalized = value.Replace(',', '.');
        if (TimeSpan.TryParseExact(normalized, @"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture, out var ts))
            return ts;
        // 24時間以上は時の部分が23を超えるため、時だけを分けて読む
        int colon = normalized.IndexOf(':');
        if (colon > 0 &&
            int.TryParse(normalized[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out int hours) &&
            TimeSpan.TryParseExact(normalized[(colon + 1)..], @"mm\:ss\.fff", CultureInfo.InvariantCulture, out ts))
            return ts + TimeSpan.FromHours(hours);
        if (TimeSpan.TryParse(normalized, CultureInfo.InvariantCulture, out ts))
            return ts;

        return TimeSpan.Zero;
    }
}
