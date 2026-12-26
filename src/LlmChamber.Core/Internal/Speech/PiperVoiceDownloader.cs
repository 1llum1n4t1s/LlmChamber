using System.IO;
using System.Net.Http;
using LlmChamber.Speech;

namespace LlmChamber.Internal.Speech;

/// <summary>
/// HuggingFace から Piper voice (.onnx + .onnx.json) をダウンロードする。
/// Voice 命名規則: {locale}-{name}-{quality} 例: "en_US-amy-medium", "de_DE-thorsten-medium"
/// </summary>
internal sealed class PiperVoiceDownloader
{
    /// <summary>
    /// 2026-10-30 時点に固定する。以後の main は voice の再学習で複数文字の音素（"aɪ" など）を使うようになり、
    /// 取得する piper（PiperBinaryDownloader.DefaultPiperVersion）が異常終了するため、piper を替えるまで更新しない。
    /// </summary>
    private const string HuggingFaceUrlTemplate =
        "https://huggingface.co/rhasspy/piper-voices/resolve/b4e358ffcb232591bf73a540e70f7de528e4174a/{0}";

    private readonly HttpClient _httpClient;

    public PiperVoiceDownloader(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>
    /// 指定 voice の .onnx ファイルパスを返す。必要なら .onnx と .onnx.json をダウンロードする。
    /// </summary>
    public async Task<string> EnsureVoiceAsync(
        string voicesDirectory,
        string voiceName,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool allowDownload = true)
    {
        var (lang, quality) = ParseVoiceName(voiceName);
        string fullVoicesDirectory = Path.GetFullPath(voicesDirectory);

        string onnxFileName = $"{voiceName}.onnx";
        string jsonFileName = $"{voiceName}.onnx.json";
        string onnxPath = GetContainedPath(fullVoicesDirectory, onnxFileName);
        string jsonPath = GetContainedPath(fullVoicesDirectory, jsonFileName);

        if (File.Exists(onnxPath) && File.Exists(jsonPath))
        {
            return onnxPath;
        }

        if (!allowDownload)
        {
            throw new SpeechModelNotFoundException(
                voiceName,
                $"Piper voice がキャッシュに見つかりません: {voiceName}。" +
                "SpeechOptions.AutoDownload を有効にするか、PiperVoicesDirectory に voice ファイルを配置してください。");
        }

        Directory.CreateDirectory(fullVoicesDirectory);

        // HuggingFace 上のパス: {lang_short}/{lang}/{name}/{quality}/{voiceName}.onnx
        // 例: en/en_US/amy/medium/en_US-amy-medium.onnx
        string hfBase = BuildHuggingFaceVoicePath(voiceName, lang, quality);

        // 片方だけ残っていても、版の違う組み合わせにならないよう両方を取り直す。
        // 途中で失敗しても次回また取り直せるよう、欠けているファイルを最後に置く。
        string[] fileNames = File.Exists(onnxPath) || !File.Exists(jsonPath)
            ? [onnxFileName, jsonFileName]
            : [jsonFileName, onnxFileName];
        foreach (string fileName in fileNames)
        {
            await DownloadOneAsync(
                string.Format(System.Globalization.CultureInfo.InvariantCulture, HuggingFaceUrlTemplate, $"{hfBase}/{fileName}"),
                fileName == onnxFileName ? onnxPath : jsonPath,
                $"Voice {voiceName} ({(fileName == onnxFileName ? ".onnx" : ".onnx.json")})", progress, cancellationToken);
        }

        return onnxPath;
    }

    /// <summary>"en_US-amy-medium" → ("en_US", "medium")。</summary>
    internal static (string Language, string Quality) ParseVoiceName(string voiceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceName);
        if (voiceName.Contains("..", StringComparison.Ordinal) ||
            voiceName.IndexOfAny(['/', '\\']) >= 0 ||
            voiceName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException(
                $"Piper voice 名にパスとして解釈される文字は使用できません: '{voiceName}'。",
                nameof(voiceName));
        }

        // 形式: {locale}-{name}-{quality}
        // 注意: name 自体にハイフンを含むこともある (例: "en_GB-southern_english_female-low")
        int lastDash = voiceName.LastIndexOf('-');
        if (lastDash <= 0)
            throw new ArgumentException(
                $"Piper voice 名の形式が不正です: '{voiceName}'。期待形式: 'locale-name-quality' (例: 'en_US-amy-medium')",
                nameof(voiceName));

        string quality = voiceName[(lastDash + 1)..];
        string rest = voiceName[..lastDash];

        int firstDash = rest.IndexOf('-');
        if (firstDash <= 0)
            throw new ArgumentException(
                $"Piper voice 名の形式が不正です: '{voiceName}'。期待形式: 'locale-name-quality' (例: 'en_US-amy-medium')",
                nameof(voiceName));

        string language = rest[..firstDash];
        string speakerName = rest[(firstDash + 1)..];
        if (speakerName.Length == 0 || quality.Length == 0)
        {
            throw new ArgumentException(
                $"Piper voice 名の形式が不正です: '{voiceName}'。期待形式: 'locale-name-quality' (例: 'en_US-amy-medium')",
                nameof(voiceName));
        }
        return (language, quality);
    }

    private static string GetContainedPath(string directory, string fileName)
    {
        string fullDirectory = Path.GetFullPath(directory);
        string fullPath = Path.GetFullPath(Path.Combine(fullDirectory, fileName));
        string directoryPrefix = Path.EndsInDirectorySeparator(fullDirectory)
            ? fullDirectory
            : fullDirectory + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPath.StartsWith(directoryPrefix, comparison))
        {
            throw new ArgumentException("Piper voice の保存先が voice ディレクトリ外を指しています。", nameof(fileName));
        }

        return fullPath;
    }

    /// <summary>HuggingFace 上の voice ディレクトリパス: en/en_US/amy/medium/</summary>
    internal static string BuildHuggingFaceVoicePath(string voiceName, string language, string quality)
    {
        // 例: en_US-amy-medium → en/en_US/amy/medium
        // 言語コード短縮 (en_US → en)
        string shortLang = language.Split('_')[0];

        // voice 名から locale と quality を除いた部分が voice 個体名
        // "en_US-amy-medium" → "amy"
        string remaining = voiceName.Substring(language.Length + 1);
        int lastDash = remaining.LastIndexOf('-');
        string speakerName = lastDash > 0 ? remaining[..lastDash] : remaining;

        return $"{shortLang}/{language}/{speakerName}/{quality}";
    }

    private Task DownloadOneAsync(
        string url, string targetPath, string label,
        IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
        => HttpFileDownloader.DownloadAtomicallyAsync(
            _httpClient, url, targetPath, progress, $"{label} ダウンロード中...", cancellationToken);
}
