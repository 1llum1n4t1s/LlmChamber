using LlmChamber.Internal.Speech;
using LlmChamber.Speech;
using Xunit;

namespace LlmChamber.Tests;

public class WhisperRunnerParseWhisperJsonTests
{
    private const string TwoSegments = """
        {
          "result": { "language": "ja" },
          "transcription": [
            { "timestamps": { "from": "00:00:00,000", "to": "00:00:02,500" }, "text": " こんにちは" },
            { "timestamps": { "from": "00:00:02,500", "to": "00:00:05,000" }, "text": " 今日はいい天気ですね" }
          ]
        }
        """;

    [Fact]
    public void TwoTimedSegments_Text()
    {
        Assert.Equal("こんにちは 今日はいい天気ですね", WhisperRunner.ParseWhisperJson(TwoSegments, includeSegments: true).Text);
    }

    [Fact]
    public void TwoTimedSegments_Segments()
    {
        var segments = WhisperRunner.ParseWhisperJson(TwoSegments, includeSegments: true).Segments;

        Assert.Equal(
            [
                new TranscriptionSegment(TimeSpan.Zero, TimeSpan.FromSeconds(2.5), "こんにちは"),
                new TranscriptionSegment(TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(5), "今日はいい天気ですね"),
            ],
            segments);
    }

    [Fact]
    public void TwoTimedSegments_DurationIsTheLastSegmentEnd()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), WhisperRunner.ParseWhisperJson(TwoSegments, includeSegments: true).Duration);
    }

    [Fact]
    public void TwoTimedSegments_DetectedLanguage()
    {
        Assert.Equal("ja", WhisperRunner.ParseWhisperJson(TwoSegments, includeSegments: true).DetectedLanguage);
    }

    [Fact]
    public void SegmentsDisabled_SegmentsAreNull()
    {
        Assert.Null(WhisperRunner.ParseWhisperJson(TwoSegments, includeSegments: false).Segments);
    }

    [Fact]
    public void SegmentsDisabled_TextIsStillReturned()
    {
        Assert.Equal("こんにちは 今日はいい天気ですね", WhisperRunner.ParseWhisperJson(TwoSegments, includeSegments: false).Text);
    }

    [Fact]
    public void SegmentsDisabled_DurationIsNull()
    {
        Assert.Null(WhisperRunner.ParseWhisperJson(TwoSegments, includeSegments: false).Duration);
    }

    [Fact]
    public void AnEmptyObject_IsAnEmptyResult()
    {
        var result = WhisperRunner.ParseWhisperJson("{}", includeSegments: true);

        Assert.Equal(new TranscriptionResult("", null, null, null), result);
    }

    [Fact]
    public void NoResultProperty_LanguageIsNull()
    {
        Assert.Null(WhisperRunner.ParseWhisperJson("""{"transcription":[]}""", includeSegments: true).DetectedLanguage);
    }

    [Fact]
    public void AResultWithoutLanguage_LanguageIsNull()
    {
        Assert.Null(WhisperRunner.ParseWhisperJson("""{"result":{}}""", includeSegments: true).DetectedLanguage);
    }

    [Fact]
    public void ANumericLanguage_LanguageIsNull()
    {
        Assert.Null(WhisperRunner.ParseWhisperJson("""{"result":{"language":1}}""", includeSegments: true).DetectedLanguage);
    }

    [Fact]
    public void ATranscriptionThatIsNotAnArray_IsAnEmptyText()
    {
        Assert.Equal("", WhisperRunner.ParseWhisperJson("""{"transcription":"text"}""", includeSegments: true).Text);
    }

    [Fact]
    public void AnEmptyTranscriptionArray_HasNoSegments()
    {
        Assert.Null(WhisperRunner.ParseWhisperJson("""{"transcription":[]}""", includeSegments: true).Segments);
    }

    [Fact]
    public void ItemsWithoutTextAreSkipped()
    {
        string json = """
            {"transcription":[
              {"timestamps":{"from":"00:00:00,000","to":"00:00:01,000"}},
              {"timestamps":{"from":"00:00:01,000","to":"00:00:02,000"},"text":null},
              {"timestamps":{"from":"00:00:02,000","to":"00:00:03,000"},"text":""},
              {"timestamps":{"from":"00:00:03,000","to":"00:00:04,000"},"text":"kept"}
            ]}
            """;

        var result = WhisperRunner.ParseWhisperJson(json, includeSegments: true);

        Assert.Equal(
            [new TranscriptionSegment(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4), "kept")],
            result.Segments);
    }

    [Fact]
    public void ItemsWithoutTimestamps_ContributeTextOnly()
    {
        var result = WhisperRunner.ParseWhisperJson("""{"transcription":[{"text":"hello"}]}""", includeSegments: true);

        Assert.Equal(new TranscriptionResult("hello", null, null, null), result);
    }

    [Fact]
    public void TimestampsWithoutFromAndTo_AreZero()
    {
        var result = WhisperRunner.ParseWhisperJson("""{"transcription":[{"timestamps":{},"text":"hi"}]}""", includeSegments: true);

        Assert.Equal([new TranscriptionSegment(TimeSpan.Zero, TimeSpan.Zero, "hi")], result.Segments);
    }

    [Fact]
    public void NullTimestamps_AreZero()
    {
        string json = """{"transcription":[{"timestamps":{"from":null,"to":null},"text":"hi"}]}""";

        var result = WhisperRunner.ParseWhisperJson(json, includeSegments: true);

        Assert.Equal([new TranscriptionSegment(TimeSpan.Zero, TimeSpan.Zero, "hi")], result.Segments);
    }

    [Fact]
    public void TextIsJoinedVerbatimAndTrimmedAtTheEnds()
    {
        string json = """{"transcription":[{"text":" a "},{"text":" b "}]}""";

        Assert.Equal("a  b", WhisperRunner.ParseWhisperJson(json, includeSegments: false).Text);
    }

    [Fact]
    public void TheLastSegmentEndWinsEvenIfEarlier()
    {
        string json = """
            {"transcription":[
              {"timestamps":{"from":"00:00:00,000","to":"00:00:05,000"},"text":"a"},
              {"timestamps":{"from":"00:00:01,000","to":"00:00:03,000"},"text":"b"}
            ]}
            """;

        Assert.Equal(TimeSpan.FromSeconds(3), WhisperRunner.ParseWhisperJson(json, includeSegments: true).Duration);
    }

    [Fact]
    public void InvalidJson_Throws()
    {
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => WhisperRunner.ParseWhisperJson("not json", includeSegments: true));
    }
}

public class WhisperRunnerParseTimestampTests
{
    [Theory]
    [InlineData("00:00:00,000", 0, 0, 0, 0)]
    [InlineData("00:00:01,500", 0, 0, 1, 500)]
    [InlineData("00:01:30,250", 0, 1, 30, 250)]
    [InlineData("01:00:00,000", 1, 0, 0, 0)]
    public void KnownFormat(string input, int h, int m, int s, int ms)
    {
        Assert.Equal(new TimeSpan(0, h, m, s, ms), WhisperRunner.ParseTimestamp(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("garbage")]
    public void MissingOrUnparsable_IsZero(string? input)
    {
        Assert.Equal(TimeSpan.Zero, WhisperRunner.ParseTimestamp(input));
    }
}

public class WhisperRunnerTranscribeTests
{
    private const string Json = """{"result":{"language":"en"},"transcription":[{"text":" hi"}]}""";

    private static WhisperRunner Runner(string directory, string executable) =>
        new(executable, Path.Combine(directory, "model.bin"));

    [Fact]
    public async Task NonZeroExit_ThrowsWithExitCodeAndStandardError()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var runner = Runner(dir.Path, SpeechMediaSupport.FakeExecutable(dir.Path, "whisper", exitCode: 3, stderr: "boom"));

        var ex = await Assert.ThrowsAsync<SpeechRuntimeException>(
            () => runner.TranscribeAsync("in.wav", null, TestContext.Current.CancellationToken));

        Assert.Equal(("whisper-cli の実行に失敗しました (exit 3)。", 3, "boom" + Environment.NewLine),
            (ex.Message, ex.ExitCode, ex.StandardError));
    }

    [Fact]
    public async Task ExitZeroWithoutJson_Throws()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var runner = Runner(dir.Path, SpeechMediaSupport.FakeExecutable(dir.Path, "whisper", exitCode: 0));

        var ex = await Assert.ThrowsAsync<SpeechRuntimeException>(
            () => runner.TranscribeAsync("in.wav", null, TestContext.Current.CancellationToken));

        Assert.Equal(("whisper-cli の出力JSONが見つかりません。", 0), (ex.Message, ex.ExitCode));
    }

    [Fact]
    public async Task ExitZeroWithJson_ReturnsTheParsedResult()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        string executable = WritingExecutable(dir.Path);
        var runner = Runner(dir.Path, executable);

        var result = await runner.TranscribeAsync("in.wav", null, TestContext.Current.CancellationToken);

        Assert.Equal(("hi", "en"), (result.Text, result.DetectedLanguage));
    }

    [Fact]
    public async Task ExitZeroWithJson_RemovesTheTemporaryJson()
    {
        using var dir = new SpeechMediaSupport.TempDir();
        var runner = Runner(dir.Path, WritingExecutable(dir.Path));

        await runner.TranscribeAsync("in.wav", null, TestContext.Current.CancellationToken);

        string outputBase = (await File.ReadAllTextAsync(Path.Combine(dir.Path, "base.txt"), TestContext.Current.CancellationToken)).Trim();
        Assert.False(File.Exists(outputBase + ".json"));
    }

    private static string WritingExecutable(string directory) => SpeechMediaSupport.FakeWhisper(directory, Json);
}
