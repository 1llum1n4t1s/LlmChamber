using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using LlmChamber.Media;

namespace LlmChamber.Internal.Media;

/// <summary>
/// FFmpeg プロセスで動画からフレーム画像を抽出する。
/// </summary>
internal sealed class FFmpegFrameExtractor
{
    private readonly string _ffmpegBinaryPath;

    public FFmpegFrameExtractor(string ffmpegBinaryPath)
    {
        _ffmpegBinaryPath = ffmpegBinaryPath;
    }

    /// <summary>
    /// 動画からフレームを順次抽出する。フレーム単位で <see cref="VideoFrameAnalysis"/> を返す（Description は null）。
    /// </summary>
    public async IAsyncEnumerable<VideoFrameAnalysis> ExtractAsync(
        string videoFilePath,
        VideoAnalysisOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!File.Exists(videoFilePath))
        {
            throw new FileNotFoundException($"動画ファイルが見つかりません: {videoFilePath}", videoFilePath);
        }

        // 一時ディレクトリにフレームを書き出す
        string uniqueId = Guid.NewGuid().ToString("N")[..8];
        string framesDir = Path.Combine(Path.GetTempPath(), $"llmchamber-frames-{uniqueId}");
        Directory.CreateDirectory(framesDir);

        try
        {
            string formatExt = options.FrameFormat == VideoFrameFormat.Png ? "png" : "jpg";
            string outputPattern = Path.Combine(framesDir, $"frame-%05d.{formatExt}");

            var args = BuildArguments(videoFilePath, outputPattern, options);

            await RunFFmpegAsync(args, cancellationToken);

            // 抽出されたフレームを順に yield
            var frameFiles = Directory.EnumerateFiles(framesDir, $"frame-*.{formatExt}")
                .OrderBy(p => p.Length) // 10万枚目から桁数が増える
                .ThenBy(p => p, StringComparer.Ordinal)
                .ToList();

            int frameIndex = 0;
            foreach (string framePath in frameFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                byte[] imageBytes = await File.ReadAllBytesAsync(framePath, cancellationToken);
                var timestamp = TimeSpan.FromSeconds(frameIndex * options.FrameIntervalSeconds);
                yield return new VideoFrameAnalysis(frameIndex, timestamp, imageBytes, Description: null);
                frameIndex++;
            }
        }
        finally
        {
            // 一時ディレクトリをクリーンアップ
            try { Directory.Delete(framesDir, recursive: true); } catch { /* ignore */ }
        }
    }

    /// <summary>ffmpeg に渡す引数を組み立てる。</summary>
    internal static List<string> BuildArguments(string videoFilePath, string outputPattern, VideoAnalysisOptions options)
    {
        // FFmpeg 引数構築
        // -vf fps=1/interval : 指定秒ごとに1フレーム
        // -frames:v N        : 最大N枚（MaxFrames>0 のとき）
        // -vf scale=...      : 最大幅指定（小さい動画は拡大しない）
        // -q:v               : JPEG品質
        if (!double.IsFinite(options.FrameIntervalSeconds) || options.FrameIntervalSeconds < 0.001)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.FrameIntervalSeconds, "FrameIntervalSeconds には 0.001 以上の有限値を指定してください。");
        }

        var args = new List<string>
        {
            "-nostdin", // 親プロセスの標準入力を読ませない
            "-y", // 上書き許可
            "-i", videoFilePath,
        };

        // フィルタチェイン: fps + scale を 1 つの -vf で渡す
        var filterChain = new List<string>();
        filterChain.Add($"fps=1/{options.FrameIntervalSeconds.ToString("0.#########", CultureInfo.InvariantCulture)}");
        if (options.MaxFrameWidth > 0)
        {
            filterChain.Add($"scale='min({options.MaxFrameWidth},iw)':-2");
        }
        args.Add("-vf");
        args.Add(string.Join(",", filterChain));

        if (options.MaxFrames > 0)
        {
            args.Add("-frames:v");
            args.Add(options.MaxFrames.ToString(CultureInfo.InvariantCulture));
        }

        if (options.FrameFormat == VideoFrameFormat.Jpeg)
        {
            args.Add("-q:v");
            args.Add(options.JpegQuality.ToString(CultureInfo.InvariantCulture));
        }

        args.Add(outputPattern);
        return args;
    }

    private async Task RunFFmpegAsync(IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegBinaryPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_ffmpegBinaryPath) ?? Environment.CurrentDirectory,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        var (exitCode, stderr) = await ProcessRunner.RunAsync(
            psi,
            (reason, ex) => new FFmpegRuntimeException($"ffmpeg {reason}", null, null, ex),
            stdinWriter: null,
            cancellationToken);

        if (exitCode != 0)
        {
            throw new FFmpegRuntimeException(
                $"ffmpeg の実行に失敗しました (exit {exitCode})。",
                exitCode, stderr);
        }
    }
}
