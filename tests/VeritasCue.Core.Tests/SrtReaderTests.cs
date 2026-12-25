using FluentAssertions;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Serialization;
using VeritasCue.Core.Text;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class SrtReaderTests
{
    [Fact]
    public void Parse_ValidBgAndEnSrt_ProducesProportionalWordsAndModelName()
    {
        string srt = """
            1
            00:00:01,000 --> 00:00:04,000
            <i>Добър ден</i>, благодаря за поканата.

            2
            00:00:05,500 --> 00:00:08,500
            Thank you for having me here.
            """;

        Transcript tr = SrtReader.Parse(srt, LanguageMode.AutoCodeSwitch);

        tr.ModelName.Should().Be(SrtReader.ImportedModelName);
        tr.Segments.Should().HaveCount(2);
        tr.Segments[0].Text.Should().Be("Добър ден, благодаря за поканата.");
        tr.Segments[0].Language.Should().Be(LanguageCode.Bg);
        tr.Segments[0].Words.Should().HaveCount(5);
        tr.Segments[0].Words[0].StartSec.Should().Be(1.0);
        tr.Segments[0].Words[^1].EndSec.Should().Be(4.0);

        tr.Segments[1].Language.Should().Be(LanguageCode.En);
        tr.CodeSwitchingDetected.Should().BeTrue();
        SrtReader.HasNoPunctuation(tr).Should().BeFalse();
    }

    [Fact]
    public void HasNoPunctuation_FlagsUnpunctuatedImportedTranscript()
    {
        string srt = """
            1
            00:00:00,000 --> 00:00:05,000
            this is a test transcript with more than ten words and zero punctuation at all
            """;

        Transcript tr = SrtReader.Parse(srt, LanguageMode.En);
        SrtReader.HasNoPunctuation(tr).Should().BeTrue();
    }

    [Fact]
    public void ParseWithSpeakers_StripsLeadingLabelPrefixAndMapsKnownOrNewSpeakerIds()
    {
        string srt = "1\r\n00:00:00,500 --> 00:00:02,500\r\nИван: Добър ден.\r\n\r\n" +
                     "2\r\n00:00:03,000 --> 00:00:05,000\r\nS2: Здравейте.\r\n\r\n" +
                     "3\r\n00:00:05,500 --> 00:00:07,500\r\nМария: Готови сме.\r\n\r\n" +
                     "4\r\n00:00:08,000 --> 00:00:10,000\r\nМария: Нека започваме.\r\n\r\n";

        var known = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["S1"] = "Иван",
            ["S2"] = null,
        };

        SrtParseResult parsed = SrtReader.ParseWithSpeakers(srt, LanguageMode.Bg, known);

        parsed.HasSpeakerHints.Should().BeTrue();
        parsed.Transcript.Segments.Should().HaveCount(4);

        parsed.Transcript.Segments[0].Speaker.Should().Be("S1");
        parsed.Transcript.Segments[0].Text.Should().Be("Добър ден.");
        parsed.Transcript.Segments[0].Words.Select(w => w.Text).Should().Equal("Добър", "ден.");

        parsed.Transcript.Segments[1].Speaker.Should().Be("S2");
        parsed.Transcript.Segments[1].Text.Should().Be("Здравейте.");

        parsed.Transcript.Segments[2].Speaker.Should().Be("S3");
        parsed.Transcript.Segments[2].Text.Should().Be("Готови сме.");
        parsed.Transcript.Segments[3].Speaker.Should().Be("S3");
        parsed.Transcript.Segments[3].Text.Should().Be("Нека започваме.");
        parsed.SpeakerLabels.Should().ContainKey("S3").WhoseValue.Should().Be("Мария");
    }

    [Fact]
    public void ParseWithSpeakers_ForeignSrtWithSingleHeadingPrefix_DoesNotCreateSpeaker()
    {
        string srt = "1\r\n00:00:00,500 --> 00:00:03,000\r\nВажно: Проверете датата на документа.\r\n\r\n" +
                     "2\r\n00:00:03,500 --> 00:00:06,000\r\nВсички материали са качени в папката.\r\n\r\n" +
                     "3\r\n00:00:06,500 --> 00:00:09,000\r\n[Музика]: Тиха фонова мелодия.\r\n\r\n" +
                     "4\r\n00:00:09,500 --> 00:00:12,000\r\n[Музика]: Край на записа.\r\n\r\n" +
                     "5\r\n00:00:12,500 --> 00:00:15,000\r\nNote: This is a caption note.\r\n\r\n" +
                     "6\r\n00:00:15,500 --> 00:00:18,000\r\nNote: Second caption note.\r\n\r\n";

        SrtParseResult parsed = SrtReader.ParseWithSpeakers(srt, LanguageMode.AutoCodeSwitch, knownSpeakerLabels: null);

        parsed.HasSpeakerHints.Should().BeFalse();
        parsed.SpeakerLabels.Should().BeEmpty();
        parsed.Transcript.Segments.Should().HaveCount(6);
        parsed.Transcript.Segments.Should().OnlyContain(s => s.Speaker == null);
        parsed.Transcript.Segments[0].Text.Should().Be("Важно: Проверете датата на документа.");
    }

    [Fact]
    public void ParseWithSpeakers_TwoUnknownLabelsAlternatingAcrossCues_CreatesTwoSpeakers()
    {
        string srt = "1\r\n00:00:00,500 --> 00:00:02,500\r\nЕлена: Как мина срещата?\r\n\r\n" +
                     "2\r\n00:00:03,000 --> 00:00:05,500\r\nПетър: Доста продуктивно, уточнихме срока.\r\n\r\n" +
                     "3\r\n00:00:06,000 --> 00:00:08,000\r\nЕлена: Кога започваме тестването?\r\n\r\n" +
                     "4\r\n00:00:08,500 --> 00:00:11,000\r\nПетър: В понеделник сутринта.\r\n\r\n";

        SrtParseResult parsed = SrtReader.ParseWithSpeakers(srt, LanguageMode.Bg, knownSpeakerLabels: null);

        parsed.HasSpeakerHints.Should().BeTrue();
        parsed.SpeakerLabels.Should().HaveCount(2);
        parsed.SpeakerLabels.Values.Should().BeEquivalentTo(["Елена", "Петър"]);

        parsed.Transcript.Segments.Should().HaveCount(4);
        string elenaId = parsed.SpeakerLabels.Single(kv => kv.Value == "Елена").Key;
        string petarId = parsed.SpeakerLabels.Single(kv => kv.Value == "Петър").Key;

        parsed.Transcript.Segments[0].Speaker.Should().Be(elenaId);
        parsed.Transcript.Segments[0].Text.Should().Be("Как мина срещата?");
        parsed.Transcript.Segments[1].Speaker.Should().Be(petarId);
        parsed.Transcript.Segments[1].Text.Should().Be("Доста продуктивно, уточнихме срока.");
        parsed.Transcript.Segments[2].Speaker.Should().Be(elenaId);
        parsed.Transcript.Segments[2].Text.Should().Be("Кога започваме тестването?");
        parsed.Transcript.Segments[3].Speaker.Should().Be(petarId);
        parsed.Transcript.Segments[3].Text.Should().Be("В понеделник сутринта.");
    }

    [Fact]
    public async Task Pipeline_SrtImport_UsesSeparateArtifact_PreservesSubject_AndReusesWhisperCacheOnNormalAnalyze()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "vcue-srt-roundtrip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string mediaPath = Path.Combine(tempRoot, "clip.mp4");
            await File.WriteAllBytesAsync(mediaPath, [1, 2, 3, 4]);
            string srtPath = Path.Combine(tempRoot, "roundtrip.srt");
            await File.WriteAllTextAsync(
                srtPath,
                "1\r\n00:00:00,500 --> 00:00:04,000\r\nИван: Добър ден, как сте днес?\r\n\r\n" +
                "2\r\n00:00:04,500 --> 00:00:06,000\r\nS2: Добре съм.\r\n\r\n",
                VeritasJson.Utf8NoBom);

            var store = new JobStore(Path.Combine(tempRoot, "jobs"));
            var transcriber = new CountingTranscriberStub();
            var diarizer = new StaticDiarizerStub();
            var pipeline = new AnalysisPipeline(
                new LocalAcquirerStub(),
                new StaticProbeStub(),
                new StaticExtractorStub(),
                store,
                transcriber,
                speakerDiarizer: diarizer);

            var whisperSettings = new AnalysisSettings(
                LanguageMode.Bg, "ggml-test.bin", false, false, false, 30.0, null, null, new Thresholds(),
                EnableDiarization: true, SubjectSpeaker: "S2");

            // 1. Initial Whisper run populates transcript.json and speakers.json (S1="Иван", S2=subject).
            DiarizationPipelineResult first = await pipeline.RunThroughDiarizationAsync(mediaPath, whisperSettings);
            transcriber.CallCount.Should().Be(1);
            first.Diarization!.SubjectSpeaker.Should().Be("S2");

            // Persist a label edit for S1 -> "Иван" so SRT import can map "Иван: " back to S1.
            await pipeline.SaveSpeakerEditsAsync(first.JobId, new SpeakerEditLog(
                VeritasJson.SchemaVersion,
                [new SpeakerEdit(SpeakerEditKind.Label, DateTimeOffset.UtcNow, SpeakerId: "S1", Label: "Иван")]));

            // 2. Import SRT (even though S1 speaks longer in the SRT, subject S2 must stay unchanged!).
            AnalysisSettings srtSettings = whisperSettings with { ImportedSrtPath = srtPath, SubjectSpeaker = null };
            DiarizationPipelineResult imported = await pipeline.RunThroughDiarizationAsync(mediaPath, srtSettings);

            imported.Transcript.ModelName.Should().Be(SrtReader.ImportedModelName);
            imported.Transcript.Segments.Should().HaveCount(2);
            imported.Transcript.Segments[0].Speaker.Should().Be("S1");
            imported.Transcript.Segments[0].Text.Should().Be("Добър ден, как сте днес?");
            imported.Transcript.Segments[1].Speaker.Should().Be("S2");
            imported.Transcript.Segments[1].Text.Should().Be("Добре съм.");
            imported.Diarization!.SubjectSpeaker.Should().Be("S2", "subject speaker must stay unchanged on SRT import");
            imported.Diarization.Speakers.Should().Contain(s => s.Id == "S1" && s.Label == "Иван");
            File.Exists(Path.Combine(first.JobDirectory, AnalysisPipeline.ImportedSrtTranscriptArtifact)).Should().BeTrue();

            // 3. Subsequent normal Analyze (ImportedSrtPath == null) must reuse cached Whisper transcript.json!
            DiarizationPipelineResult resumed = await pipeline.RunThroughDiarizationAsync(mediaPath, whisperSettings);
            transcriber.CallCount.Should().Be(1, "switching back to Whisper must reuse cached transcript.json");
            resumed.Transcript.ModelName.Should().Be("ggml-test.bin");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class CountingTranscriberStub : ITranscriber
    {
        public int CallCount { get; private set; }

        public Task<Transcript> TranscribeAsync(string wavPath, AnalysisSettings settings, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new Transcript(
                VeritasJson.SchemaVersion,
                LanguageCode.Bg,
                new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 1.0 },
                false,
                settings.WhisperModel,
                [
                    new TranscriptSegment("s0001", 0.5, 4.0, "Оригинален текст.", LanguageCode.Bg, 0.9f, 0.0f, []),
                    new TranscriptSegment("s0002", 4.5, 6.0, "Отговор.", LanguageCode.Bg, 0.9f, 0.0f, []),
                ]));
        }
    }

    private sealed class StaticDiarizerStub : ISpeakerDiarizer
    {
        public Task<DiarizationOutcome> DiarizeAsync(string rawWavPath, Transcript transcript, AnalysisSettings settings, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            var dia = new DiarizationResult(
                VeritasJson.SchemaVersion, true, 2, false, "S2",
                [new SpeakerInfo("S1", null, 3.5, 1, 120), new SpeakerInfo("S2", null, 1.5, 1, 160)],
                [new SpeakerTurn("S1", 0.5, 4.0), new SpeakerTurn("S2", 4.5, 6.0)],
                0.0, [QualityFlag.Ok]);
            List<TranscriptSegment> attr =
            [
                transcript.Segments[0] with { Speaker = "S1" },
                transcript.Segments[1] with { Speaker = "S2" },
            ];
            return Task.FromResult(new DiarizationOutcome(dia, transcript with { Segments = attr }));
        }
    }

    private sealed class LocalAcquirerStub : IMediaAcquirer
    {
        public Task<MediaSource> AcquireAsync(string input, string jobDirectory, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MediaSource(SourceKind.LocalFile, input, input, "clip", null, null, DateTimeOffset.UtcNow));
    }

    private sealed class StaticProbeStub : IMediaProbe
    {
        public Task<MediaProbe> ProbeAsync(string localPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MediaProbe(10.0, true, true, "h264", 1280, 720, 30, "aac", 16000, 1));
    }

    private sealed class StaticExtractorStub : IAudioExtractor
    {
        public async Task<ExtractedAudio> ExtractAsync(string localMediaPath, string jobDirectory, double durationSec, bool denoise, int audioStreamIndex = 0, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            string wav = Path.Combine(jobDirectory, AnalysisPipeline.RawWavArtifact);
            await File.WriteAllBytesAsync(wav, [0, 0, 0, 0], cancellationToken);
            return new ExtractedAudio(wav, null);
        }
    }
}
