using System.Text;
using LlmChamber.Internal.Speech;
using LlmChamber.Speech;
using Xunit;

namespace LlmChamber.Tests;

internal static class SpeechSessionFactory
{
    internal static SpeechSession Create(SpeechOptions options, string cacheDirectory, HttpClient client) => new(
        options,
        cacheDirectory,
        new WhisperBinaryDownloader(client),
        new WhisperModelDownloader(client),
        new PiperBinaryDownloader(client),
        new PiperVoiceDownloader(client));
}

public class SpeechSessionTranscribeFileTests
{
    private const string Json = """{"result":{"language":"en"},"transcription":[{"text":" hi"}]}""";

    private static (SpeechSession Session, SpeechMediaSupport.StubHandler Handler, HttpClient Client) Open(
        string directory, bool autoDownload = true, bool withBinary = true, bool withModel = true)
    {
        string binary = withBinary
            ? SpeechMediaSupport.FakeWhisper(directory, Json)
            : Path.Combine(directory, "missing-whisper");
        string model = Path.Combine(directory, "model.bin");
        if (withModel) File.WriteAllBytes(model, []);
        var handler = new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1]));
        var client = new HttpClient(handler);
        var options = new SpeechOptions { AutoDownload = autoDownload, WhisperBinaryPath = binary, WhisperModelPath = model };
        return (SpeechSessionFactory.Create(options, directory, client), handler, client);
    }

    [Fact]
    public async Task ExplicitBinaryAndModel_ReturnTheTranscription()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path);
        using var owner = client;
        await using var disposable = session;

        var result = await session.TranscribeFileAsync("in.wav", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(("hi", "en"), (result.Text, result.DetectedLanguage));
    }

    [Fact]
    public async Task ExplicitBinaryAndModel_SendNoHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, handler, client) = Open(dir.Path);
        using var owner = client;
        await using var disposable = session;

        await session.TranscribeFileAsync("in.wav", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task AMissingBinary_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path, withBinary: false);
        using var owner = client;
        await using var disposable = session;

        var ex = await Assert.ThrowsAsync<SpeechBinaryNotFoundException>(
            () => session.TranscribeFileAsync("in.wav", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(
            ($"Whisperバイナリが見つかりません: {Path.Combine(dir.Path, "missing-whisper")}", "whisper-cli"),
            (ex.Message, ex.BinaryName));
    }

    [Fact]
    public async Task AMissingModel_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path, withModel: false);
        using var owner = client;
        await using var disposable = session;

        var ex = await Assert.ThrowsAsync<SpeechModelNotFoundException>(
            () => session.TranscribeFileAsync("in.wav", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(
            ($"Whisperモデルが見つかりません: {Path.Combine(dir.Path, "model.bin")}", "Base"),
            (ex.Message, ex.ModelName));
    }

    [Fact]
    public async Task ASecondCall_ReusesTheFirstRunner()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path);
        using var owner = client;
        await using var disposable = session;
        await session.TranscribeFileAsync("in.wav", cancellationToken: TestContext.Current.CancellationToken);
        File.Delete(Path.Combine(dir.Path, "model.bin"));

        var result = await session.TranscribeFileAsync("in.wav", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("hi", result.Text);
    }

    [Fact]
    public async Task AutoDownloadDisabledWithoutABinaryPath_ThrowsWithoutHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var handler = new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1]));
        using var client = new HttpClient(handler);
        await using var session = SpeechSessionFactory.Create(new SpeechOptions { AutoDownload = false }, dir.Path, client);

        await Assert.ThrowsAsync<SpeechBinaryNotFoundException>(
            () => session.TranscribeFileAsync("in.wav", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task AutoDownloadDisabledWithoutAModel_ThrowsWithoutHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        string binary = Path.Combine(dir.Path, "whisper-cli");
        await File.WriteAllBytesAsync(binary, [], TestContext.Current.CancellationToken);
        var handler = new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1]));
        using var client = new HttpClient(handler);
        await using var session = SpeechSessionFactory.Create(
            new SpeechOptions { AutoDownload = false, WhisperBinaryPath = binary }, dir.Path, client);

        await Assert.ThrowsAsync<SpeechModelNotFoundException>(
            () => session.TranscribeFileAsync("in.wav", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(handler.Urls);
    }
}

public class SpeechSessionTranscribeStreamTests
{
    private const string Json = """{"transcription":[{"text":" streamed"}]}""";

    private static SpeechSession Open(string directory, HttpClient client)
    {
        string model = Path.Combine(directory, "model.bin");
        File.WriteAllBytes(model, []);
        return SpeechSessionFactory.Create(
            new SpeechOptions { WhisperBinaryPath = SpeechMediaSupport.FakeWhisper(directory, Json), WhisperModelPath = model },
            directory, client);
    }

    [Fact]
    public async Task AStream_IsTranscribed()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        using var client = new HttpClient(new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1])));
        await using var session = Open(dir.Path, client);

        var result = await session.TranscribeAsync(new MemoryStream([1, 2, 3]), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("streamed", result.Text);
    }

    private sealed class StalledStream : MemoryStream
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            Reading.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    [Fact]
    public async Task ADisposeWhileTheInputStreamIsRead_CancelsTheTranscription()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        using var client = new HttpClient(new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1])));
        await using var session = Open(dir.Path, client);
        var stream = new StalledStream();
        Task transcription = session.TranscribeAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        await stream.Reading.Task;

        await session.DisposeAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => transcription.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AStream_IsHandedOverAsAFileThatIsRemovedAfterwards()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        using var client = new HttpClient(new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1])));
        await using var session = Open(dir.Path, client);

        await session.TranscribeAsync(new MemoryStream([1, 2, 3]), cancellationToken: TestContext.Current.CancellationToken);

        string audio = (await File.ReadAllTextAsync(Path.Combine(dir.Path, "audio.txt"), TestContext.Current.CancellationToken)).Trim();
        Assert.False(File.Exists(audio));
    }
}

public class SpeechSessionSpeakTests
{
    private const string DefaultVoice = "en_US-amy-medium";

    private static (SpeechSession Session, SpeechMediaSupport.StubHandler Handler, HttpClient Client) Open(
        string directory, SpeechOptions? options = null, bool withBinary = true)
    {
        options ??= new SpeechOptions();
        options.PiperBinaryPath ??= withBinary ? SpeechMediaSupport.FakePiper(directory) : Path.Combine(directory, "missing-piper");
        var handler = new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1]));
        var client = new HttpClient(handler);
        return (SpeechSessionFactory.Create(options, directory, client), handler, client);
    }

    private static string VoicesDirectory(string directory) => Path.Combine(directory, "speech", "voices");

    private static async Task<string> LastModel(string directory) =>
        (await File.ReadAllTextAsync(Path.Combine(directory, "model.txt"), TestContext.Current.CancellationToken)).Trim();

    [Fact]
    public async Task ADownloadedVoice_ProducesTheWav()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path);
        using var owner = client;
        await using var disposable = session;

        byte[] wav = await session.SpeakAsync("hello", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav).Trim());
    }

    [Fact]
    public async Task TheDefaultVoice_IsUsedWhenNoneIsRequested()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path, new SpeechOptions { DefaultVoice = "ja_JP-takumi-medium" });
        using var owner = client;
        await using var disposable = session;

        await session.SpeakAsync("hello", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(VoicesDirectory(dir.Path), "ja_JP-takumi-medium.onnx"), await LastModel(dir.Path));
    }

    [Fact]
    public async Task ARequestedVoice_OverridesTheDefault()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path);
        using var owner = client;
        await using var disposable = session;

        await session.SpeakAsync("hello", new SpeakOptions { Voice = "de_DE-thorsten-low" }, TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(VoicesDirectory(dir.Path), "de_DE-thorsten-low.onnx"), await LastModel(dir.Path));
    }

    [Fact]
    public async Task ACustomVoicesDirectory_IsUsed()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        string custom = Path.Combine(dir.Path, "my-voices");
        var (session, _, client) = Open(dir.Path, new SpeechOptions { PiperVoicesDirectory = custom });
        using var owner = client;
        await using var disposable = session;

        await session.SpeakAsync("hello", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(custom, DefaultVoice + ".onnx"), await LastModel(dir.Path));
    }

    [Fact]
    public async Task TheSameVoiceTwice_IsDownloadedOnce()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, handler, client) = Open(dir.Path);
        using var owner = client;
        await using var disposable = session;
        await session.SpeakAsync("one", cancellationToken: TestContext.Current.CancellationToken);
        Directory.Delete(VoicesDirectory(dir.Path), recursive: true);

        await session.SpeakAsync("two", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Urls.Count);
    }

    [Fact]
    public async Task VoiceNamesDifferingOnlyInCase_ShareTheCache()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, handler, client) = Open(dir.Path);
        using var owner = client;
        await using var disposable = session;
        await session.SpeakAsync("one", new SpeakOptions { Voice = DefaultVoice }, TestContext.Current.CancellationToken);
        Directory.Delete(VoicesDirectory(dir.Path), recursive: true);

        await session.SpeakAsync("two", new SpeakOptions { Voice = DefaultVoice.ToUpperInvariant() }, TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Urls.Count);
    }

    [Fact]
    public async Task ADifferentVoice_IsDownloadedAgain()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, handler, client) = Open(dir.Path);
        using var owner = client;
        await using var disposable = session;
        await session.SpeakAsync("one", cancellationToken: TestContext.Current.CancellationToken);

        await session.SpeakAsync("two", new SpeakOptions { Voice = "de_DE-thorsten-low" }, TestContext.Current.CancellationToken);

        Assert.Equal(4, handler.Urls.Count);
    }

    [Fact]
    public async Task AnEmptyText_IsRejectedAndKeepsTheExistingFile()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path);
        using var owner = client;
        await using var disposable = session;
        string output = Path.Combine(dir.Path, "speech.wav");
        await File.WriteAllTextAsync(output, "old", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(
            () => session.SpeakToFileAsync("", output, cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(
            () => session.SpeakAsync("", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("old", await File.ReadAllTextAsync(output, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SpeakToFile_WhenPiperWritesNothing_ThrowsAndKeepsTheExistingFile()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        string silent = SpeechMediaSupport.FakeExecutable(dir.Path, "silent-piper", exitCode: 0, readsStdin: true);
        var (session, _, client) = Open(dir.Path, new SpeechOptions { PiperBinaryPath = silent });
        using var owner = client;
        await using var disposable = session;
        string output = Path.Combine(dir.Path, "speech.wav");
        await File.WriteAllTextAsync(output, "old", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<SpeechRuntimeException>(
            () => session.SpeakToFileAsync("hello", output, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("old", await File.ReadAllTextAsync(output, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SpeakToFile_WhenTheExistingFileCannotBeWritten_Throws()
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "開いているファイルへの書き込みが拒否されるのは Windows だけ。");
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path);
        using var owner = client;
        await using var disposable = session;
        string output = Path.Combine(dir.Path, "speech.wav");
        await File.WriteAllTextAsync(output, "old", TestContext.Current.CancellationToken);
        using var playing = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read);

        await Assert.ThrowsAsync<SpeechRuntimeException>(
            () => session.SpeakToFileAsync("hello", output, cancellationToken: TestContext.Current.CancellationToken));

        using var reader = new StreamReader(playing);
        Assert.Equal("old", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SpeakToFile_WritesTheWavToThePath()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path);
        using var owner = client;
        await using var disposable = session;
        string output = Path.Combine(dir.Path, "out", "speech.wav");

        await session.SpeakToFileAsync("hello", output, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("RIFF", (await File.ReadAllTextAsync(output, TestContext.Current.CancellationToken)).Trim());
    }

    [Fact]
    public async Task AMissingBinary_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path, withBinary: false);
        using var owner = client;
        await using var disposable = session;

        var ex = await Assert.ThrowsAsync<SpeechBinaryNotFoundException>(
            () => session.SpeakAsync("hello", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(
            ($"Piperバイナリが見つかりません: {Path.Combine(dir.Path, "missing-piper")}", "piper"),
            (ex.Message, ex.BinaryName));
    }

    [Fact]
    public async Task AutoDownloadDisabledWithoutABinaryPath_ThrowsWithoutHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var handler = new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1]));
        using var client = new HttpClient(handler);
        await using var session = SpeechSessionFactory.Create(new SpeechOptions { AutoDownload = false }, dir.Path, client);

        await Assert.ThrowsAsync<SpeechBinaryNotFoundException>(
            () => session.SpeakAsync("hello", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task AutoDownloadDisabledWithoutAVoice_ThrowsWithoutHttp()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, handler, client) = Open(dir.Path, new SpeechOptions { AutoDownload = false });
        using var owner = client;
        await using var disposable = session;

        await Assert.ThrowsAsync<SpeechModelNotFoundException>(
            () => session.SpeakAsync("hello", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task AutoDownloadDisabledWithoutAVoice_CreatesNoVoicesDirectory()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var (session, _, client) = Open(dir.Path, new SpeechOptions { AutoDownload = false });
        using var owner = client;
        await using var disposable = session;

        await Assert.ThrowsAsync<SpeechModelNotFoundException>(
            () => session.SpeakAsync("hello", cancellationToken: TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(VoicesDirectory(dir.Path)));
    }
}

public class SpeechSessionDisposeTests
{
    private static async Task<SpeechSession> Disposed(HttpClient client)
    {
        var session = SpeechSessionFactory.Create(new SpeechOptions(), Path.GetTempPath(), client);
        await session.DisposeAsync();
        return session;
    }

    [Fact]
    public async Task TranscribeFile_AfterDispose_Throws()
    {
        using var client = new HttpClient(new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1])));
        var session = await Disposed(client);

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => session.TranscribeFileAsync("in.wav", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TranscribeStream_AfterDispose_Throws()
    {
        using var client = new HttpClient(new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1])));
        var session = await Disposed(client);

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => session.TranscribeAsync(new MemoryStream(), cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Speak_AfterDispose_Throws()
    {
        using var client = new HttpClient(new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1])));
        var session = await Disposed(client);

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => session.SpeakAsync("hello", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SpeakToFile_AfterDispose_Throws()
    {
        using var client = new HttpClient(new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1])));
        var session = await Disposed(client);

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => session.SpeakToFileAsync("hello", "out.wav", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ADisposeTwice_DoesNotThrow()
    {
        using var client = new HttpClient(new SpeechMediaSupport.StubHandler(_ => SpeechMediaSupport.Bytes([1])));
        var session = await Disposed(client);

        Assert.Null(await Record.ExceptionAsync(() => session.DisposeAsync().AsTask()));
    }
}
