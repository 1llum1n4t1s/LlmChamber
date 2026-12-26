using System.IO;
using LlmChamber.Speech;

namespace LlmChamber.Internal.Speech;

/// <summary>ISpeechSession の実装。Whisper/Piper の協調を担当する。</summary>
internal sealed class SpeechSession : ISpeechSession
{
    private readonly SpeechOptions _options;
    private readonly string _cacheDirectory;
    private readonly WhisperBinaryDownloader _whisperBinaryDownloader;
    private readonly WhisperModelDownloader _whisperModelDownloader;
    private readonly PiperBinaryDownloader _piperBinaryDownloader;
    private readonly PiperVoiceDownloader _piperVoiceDownloader;
    private readonly SemaphoreSlim _whisperInitLock = new(1, 1);
    private readonly SemaphoreSlim _piperInitLock = new(1, 1);
    private readonly Dictionary<string, string> _voiceCache = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>DisposeAsync 時に実行中の処理を OperationCanceledException で止めるための CTS。</summary>
    private readonly CancellationTokenSource _shutdownCts = new();
    /// <summary>volatile: lazy init double-check の outer 読み取りで ARM64 などのメモリモデル下でも stale を防ぐ。</summary>
    private volatile WhisperRunner? _whisperRunner;
    private volatile PiperRunner? _piperRunner;
    private int _disposed;

    public SpeechSession(
        SpeechOptions options,
        string cacheDirectory,
        WhisperBinaryDownloader whisperBinaryDownloader,
        WhisperModelDownloader whisperModelDownloader,
        PiperBinaryDownloader piperBinaryDownloader,
        PiperVoiceDownloader piperVoiceDownloader)
    {
        _options = options;
        _cacheDirectory = Path.GetFullPath(cacheDirectory);
        _whisperBinaryDownloader = whisperBinaryDownloader;
        _whisperModelDownloader = whisperModelDownloader;
        _piperBinaryDownloader = piperBinaryDownloader;
        _piperVoiceDownloader = piperVoiceDownloader;
    }

    public event EventHandler<DownloadProgress>? ResourceDownloadProgress;

    public async Task<TranscriptionResult> TranscribeAsync(
        Stream audioStream,
        TranscribeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        // 入力ストリームを一時 WAV に書き出してから Whisper を呼ぶ
        string tmpWav = Path.Combine(Path.GetTempPath(), $"whisper-in-{Guid.NewGuid():N}.wav");
        try
        {
            await using (var fileStream = new FileStream(tmpWav, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await audioStream.CopyToAsync(fileStream, linkedCts.Token);
            }
            return await TranscribeFileAsync(tmpWav, options, cancellationToken);
        }
        finally
        {
            if (File.Exists(tmpWav))
            {
                try { File.Delete(tmpWav); } catch { /* ignore */ }
            }
        }
    }

    public async Task<TranscriptionResult> TranscribeFileAsync(
        string audioFilePath,
        TranscribeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        // 外部プロセスの作業フォルダーは実行ファイルの場所なので、相対パスは先に絶対パスへ直す
        audioFilePath = Path.GetFullPath(audioFilePath);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        var runner = await EnsureWhisperAsync(linkedCts.Token);
        return await runner.TranscribeAsync(audioFilePath, options, linkedCts.Token);
    }

    public async Task<byte[]> SpeakAsync(
        string text,
        SpeakOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentException.ThrowIfNullOrEmpty(text);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        var (runner, voicePath) = await EnsurePiperAsync(options?.Voice, linkedCts.Token);
        return await runner.SpeakAsync(text, voicePath, options, linkedCts.Token);
    }

    public async Task SpeakToFileAsync(
        string text,
        string outputFilePath,
        SpeakOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentException.ThrowIfNullOrEmpty(text);
        outputFilePath = Path.GetFullPath(outputFilePath);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        var (runner, voicePath) = await EnsurePiperAsync(options?.Voice, linkedCts.Token);
        await runner.SpeakToFileAsync(text, voicePath, outputFilePath, options, linkedCts.Token);
    }

    /// <summary>Whisper を初期化（バイナリ + モデルの確保）。1回だけ実行。</summary>
    private async Task<WhisperRunner> EnsureWhisperAsync(CancellationToken cancellationToken)
    {
        if (_whisperRunner is not null) return _whisperRunner;

        await _whisperInitLock.WaitAsync(cancellationToken);
        try
        {
            if (_whisperRunner is not null) return _whisperRunner;

            var progress = new Progress<DownloadProgress>(p => ResourceDownloadProgress?.Invoke(this, p));
            string speechDir = Path.Combine(_cacheDirectory, "speech");
            string modelsDir = Path.Combine(speechDir, "models");

            string binaryPath = ToFullPath(_options.WhisperBinaryPath)
                ?? await _whisperBinaryDownloader.EnsureBinaryAsync(
                    speechDir, progress, cancellationToken, allowDownload: _options.AutoDownload);

            string modelPath = ToFullPath(_options.WhisperModelPath)
                ?? await _whisperModelDownloader.EnsureModelAsync(
                    modelsDir, _options.WhisperModel, progress, cancellationToken, allowDownload: _options.AutoDownload);

            if (!File.Exists(binaryPath))
                throw new SpeechBinaryNotFoundException("whisper-cli", $"Whisperバイナリが見つかりません: {binaryPath}");
            if (!File.Exists(modelPath))
                throw new SpeechModelNotFoundException(_options.WhisperModel.ToString(), $"Whisperモデルが見つかりません: {modelPath}");

            _whisperRunner = new WhisperRunner(binaryPath, modelPath);
            return _whisperRunner;
        }
        finally
        {
            _whisperInitLock.Release();
        }
    }

    /// <summary>Piper を初期化（バイナリ確保 + voice 確保）。バイナリは1回だけ、voiceは要求毎にキャッシュ。</summary>
    private async Task<(PiperRunner Runner, string VoicePath)> EnsurePiperAsync(string? requestedVoice, CancellationToken cancellationToken)
    {
        await _piperInitLock.WaitAsync(cancellationToken);
        try
        {
            var progress = new Progress<DownloadProgress>(p => ResourceDownloadProgress?.Invoke(this, p));
            string speechDir = Path.Combine(_cacheDirectory, "speech");
            string voicesDir = _options.PiperVoicesDirectory ?? Path.Combine(speechDir, "voices");

            if (_piperRunner is null)
            {
                string binaryPath = ToFullPath(_options.PiperBinaryPath)
                    ?? await _piperBinaryDownloader.EnsureBinaryAsync(
                        speechDir, progress, cancellationToken, allowDownload: _options.AutoDownload);

                if (!File.Exists(binaryPath))
                    throw new SpeechBinaryNotFoundException("piper", $"Piperバイナリが見つかりません: {binaryPath}");

                _piperRunner = new PiperRunner(binaryPath);
            }

            string voiceName = requestedVoice ?? _options.DefaultVoice;
            if (!_voiceCache.TryGetValue(voiceName, out var voicePath))
            {
                voicePath = await _piperVoiceDownloader.EnsureVoiceAsync(
                    voicesDir, voiceName, progress, cancellationToken, allowDownload: _options.AutoDownload);
                _voiceCache[voiceName] = voicePath;
            }

            return (_piperRunner, voicePath);
        }
        finally
        {
            _piperInitLock.Release();
        }
    }

    private static string? ToFullPath(string? path) => string.IsNullOrEmpty(path) ? path : Path.GetFullPath(path);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        // 待機中の処理・ダウンロード・外部プロセスを OperationCanceledException で止める。
        // セマフォは処理側が解放するため破棄しない（待機ハンドルも確保していない）。
        try { _shutdownCts.Cancel(); } catch { /* ignore */ }
        _shutdownCts.Dispose();
        return ValueTask.CompletedTask;
    }
}
