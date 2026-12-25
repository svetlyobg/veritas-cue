using FluentAssertions;
using VeritasCue.Acoustics;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;
using VeritasCue.Core.Text;
using Xunit;

namespace VeritasCue.Acoustics.Tests;

public sealed class SrtImportAcousticsTests
{
    private static BaselineStats MakeBaseline(double endSec = 30.0) => new(
        WindowStartSec: 0.0,
        WindowEndSec: endSec,
        SpeechSec: 20.0,
        IsFallback: false,
        F0MedianHz: 140.0,
        F0MadHz: 15.0,
        RmsMedianDb: -20.0,
        RmsMadDb: 3.0,
        SyllablesPerSecMedian: 4.0,
        SyllablesPerSecMad: 0.5,
        PauseP95Sec: 0.6,
        BlinksPerMinute: null,
        HeadMotionStdDeg: null);

    [Fact]
    public void PauseDetector_SrtImport_SuppressesIntraCuePauses_KeepsCueBoundaryPauses()
    {
        string srt = """
            1
            00:00:00,000 --> 00:00:04,000
            We reviewed the budget plan.

            2
            00:00:06,000 --> 00:00:10,000
            Then we updated the schedule.
            """;

        Transcript parsed = SrtReader.Parse(srt, LanguageMode.En);

        // Simulate an intra-cue word gap inside s0001 and a speaker-split s0002a/s0002b from the same SRT cue.
        TranscriptSegment seg1 = parsed.Segments[0] with
        {
            Speaker = "S1",
            Words =
            [
                new TranscriptWord("s0001w001", "We", 0.0, 0.5, 1.0f),
                new TranscriptWord("s0001w002", "reviewed", 2.5, 4.0, 1.0f), // 2.0 s synthetic intra-cue gap
            ],
        };
        TranscriptSegment seg2a = new(
            "s0002a", 6.0, 7.0, "Then we", LanguageCode.En, 1.0f, 0.0f,
            [new TranscriptWord("s0002w001", "Then", 6.0, 6.5, 1.0f), new TranscriptWord("s0002w002", "we", 6.5, 7.0, 1.0f)],
            "S1");
        TranscriptSegment seg2b = new(
            "s0002b", 8.5, 10.0, "updated the schedule.", LanguageCode.En, 1.0f, 0.0f,
            [new TranscriptWord("s0002w003", "updated", 8.5, 10.0, 1.0f)],
            "S1");

        Transcript transcript = parsed with { Segments = [seg1, seg2a, seg2b] };

        IReadOnlyList<PauseSample> pauses = PauseDetector.ExtractPauses(
            transcript,
            frames: [],
            isSpeech: [],
            subjectRanges: null,
            subjectSpeaker: "S1");

        // Only the [4.0, 6.0] SRT cue-boundary gap should remain; intra-cue and same-cue split gaps are suppressed.
        pauses.Should().ContainSingle();
        pauses[0].StartSec.Should().Be(4.0);
        pauses[0].EndSec.Should().Be(6.0);
        pauses[0].DurationSec.Should().Be(2.0);
    }

    [Fact]
    public void FillerCueDetector_SrtImport_DisablesWordGapFallbackAndWordGapIsolation()
    {
        string srt = """
            1
            00:00:01,000 --> 00:00:05,000
            I like coffee and um tea.
            """;

        Transcript parsed = SrtReader.Parse(srt, LanguageMode.En);

        // Give "like" synthetic > 0.25 s word gaps around it (no commas) to prove word-gap isolation is disabled.
        TranscriptSegment seg = parsed.Segments[0] with
        {
            Speaker = "S1",
            Words =
            [
                new TranscriptWord("s0001w001", "I", 1.0, 1.2, 1.0f),
                new TranscriptWord("s0001w002", "like", 1.6, 1.9, 1.0f),
                new TranscriptWord("s0001w003", "coffee", 2.3, 2.8, 1.0f),
                new TranscriptWord("s0001w004", "and", 2.9, 3.2, 1.0f),
                new TranscriptWord("s0001w005", "um", 3.3, 3.6, 1.0f),
                new TranscriptWord("s0001w006", "tea.", 3.7, 4.1, 1.0f),
            ],
        };
        Transcript transcript = parsed with { Segments = [seg] };

        // Flat-F0 voiced frames at 0.20..0.50 s (outside words) that would trigger acoustic fallback on ASR transcripts.
        var frames = new List<AcousticFrameSample>();
        for (int i = 0; i < 100; i++)
        {
            double s = i * 0.01;
            bool isSpeech = s >= 0.20 && s < 0.50;
            frames.Add(new AcousticFrameSample(s, s + 0.01, isSpeech ? -18.0 : -50.0, isSpeech ? 150.0 : null, isSpeech));
        }

        FillerDetectionResult result = FillerCueDetector.Detect(transcript, frames, MakeBaseline(), isLowSnr: false);

        // Acoustic fallback ("filler?") and word-gap-isolated "like" must be suppressed; strict lexical "um" remains.
        result.Markers.Should().ContainSingle();
        result.Markers[0].Text.Should().Be("um");
        result.Markers[0].IsAcousticFallback.Should().BeFalse();
    }

    [Fact]
    public void ResponseLatencyDetector_SrtImport_SuppressesSameCueTurns_KeepsSrtBoundaryGaps()
    {
        string srt = """
            1
            00:00:00,000 --> 00:00:08,000
            Did you finish the draft? Yes I finished it yesterday.

            2
            00:00:10,000 --> 00:00:12,000
            When did you send it?

            3
            00:00:14,500 --> 00:00:17,000
            On Tuesday morning.

            4
            00:00:20,000 --> 00:00:23,000
            Are you sure?

            5
            00:00:23,000 --> 00:00:25,000
            Yes completely sure.
            """;

        Transcript parsed = SrtReader.Parse(srt, LanguageMode.En);

        // Split cue 1 into s0001a (S1) and s0001b (S2) as SpeakerAssigner would when two turns fall in one SRT cue.
        TranscriptSegment s1a = new("s0001a", 0.0, 3.0, "Did you finish the draft?", LanguageCode.En, 1.0f, 0.0f, [], "S1");
        TranscriptSegment s1b = new("s0001b", 5.5, 8.0, "Yes I finished it yesterday.", LanguageCode.En, 1.0f, 0.0f, [], "S2");
        TranscriptSegment s2 = parsed.Segments[1] with { Speaker = "S1" }; // 10.0..12.0
        TranscriptSegment s3 = parsed.Segments[2] with { Speaker = "S2" }; // 14.5..17.0 (2.5 s SRT boundary gap)
        TranscriptSegment s4 = parsed.Segments[3] with { Speaker = "S1" }; // 20.0..23.0
        TranscriptSegment s5 = parsed.Segments[4] with { Speaker = "S2" }; // 23.0..25.0 (0.0 s SRT boundary gap)

        Transcript transcript = parsed with { Segments = [s1a, s1b, s2, s3, s4, s5] };

        List<SpeakerTurn> turns =
        [
            new SpeakerTurn("S1", 0.0, 3.0),
            new SpeakerTurn("S2", 5.5, 8.0),   // same SRT cue s0001 -> must be suppressed
            new SpeakerTurn("S1", 10.0, 12.0),
            new SpeakerTurn("S2", 14.5, 17.0), // separate SRT cues s0002 -> s0003 with 2.5 s SRT gap -> kept
            new SpeakerTurn("S1", 20.0, 21.5),
            new SpeakerTurn("S2", 23.0, 25.0), // s0004 & s0005 abut at 23.0 (0 s SRT gap) -> suppressed
        ];

        ResponseLatencyDetectionResult res = ResponseLatencyDetector.DetectWithMeasurements(
            turns,
            subjectSpeaker: "S2",
            transcript,
            frames: [],
            MakeBaseline(),
            new Thresholds(),
            isLowSnr: false);

        res.Measurements.Should().ContainSingle();
        res.Measurements[0].PromptEndSec.Should().Be(12.0);
        res.Measurements[0].AnswerStartSec.Should().Be(14.5);
        res.Measurements[0].LatencySec.Should().Be(2.5);

        res.Cues.Should().ContainSingle();
        res.Cues[0].StartSec.Should().Be(12.0);
        res.Cues[0].EndSec.Should().Be(14.5);
    }

    [Fact]
    public void ResponseLatencyDetector_SrtImport_MultiCuePromptTurn_UsesLastPromptCueAndFirstAnswerCue()
    {
        // Prompt turn spans 3 SRT cues (longest is cue 1, shortest is cue 3 at the end of the turn).
        // Answer turn spans 2 SRT cues (shortest is cue 4 at the start of the turn, longest is cue 5).
        string srt = """
            1
            00:00:00,000 --> 00:00:04,000
            First I want to ask about the release timeline.

            2
            00:00:04,200 --> 00:00:07,500
            Specifically the schedule changes from last week.

            3
            00:00:07,700 --> 00:00:09,000
            Why was it moved?

            4
            00:00:11,000 --> 00:00:12,200
            Because of testing.

            5
            00:00:12,400 --> 00:00:16,000
            We needed extra validation before publishing the release.
            """;

        Transcript parsed = SrtReader.Parse(srt, LanguageMode.En);
        List<TranscriptSegment> attributed =
        [
            parsed.Segments[0] with { Speaker = "S1" },
            parsed.Segments[1] with { Speaker = "S1" },
            parsed.Segments[2] with { Speaker = "S1" },
            parsed.Segments[3] with { Speaker = "S2" },
            parsed.Segments[4] with { Speaker = "S2" },
        ];
        Transcript transcript = parsed with { Segments = attributed };

        List<SpeakerTurn> turns =
        [
            new SpeakerTurn("S1", 0.0, 9.0),
            new SpeakerTurn("S2", 11.0, 16.0),
        ];

        ResponseLatencyDetectionResult res = ResponseLatencyDetector.DetectWithMeasurements(
            turns,
            subjectSpeaker: "S2",
            transcript,
            frames: [],
            MakeBaseline(),
            new Thresholds(),
            isLowSnr: false);

        // Must measure cue 3 end (9.0) -> cue 4 start (11.0) = 2.0 s, NOT max-overlap cue 1 (4.0) -> cue 5 (12.4).
        res.Measurements.Should().ContainSingle();
        res.Measurements[0].PromptEndSec.Should().Be(9.0);
        res.Measurements[0].AnswerStartSec.Should().Be(11.0);
        res.Measurements[0].LatencySec.Should().Be(2.0);

        res.Cues.Should().ContainSingle();
        res.Cues[0].StartSec.Should().Be(9.0);
        res.Cues[0].EndSec.Should().Be(11.0);
    }

    [Fact]
    public void ResponseLatencyDetector_MergedSpeakerOrTranscriptOrVadFillsGap_ProducesNoCue()
    {
        // Scenario 1: S3 merged into S2 fills the 7.7 s gap between S2 [0..5] and S1 [12.7..16].
        var baseTranscript = new Transcript(
            "1.0", LanguageCode.En, new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 }, false, "whisper",
            [
                new TranscriptSegment("s0001", 0.0, 5.0, "Did you review the report?", LanguageCode.En, 0.9f, 0.0f, [], "S2"),
                new TranscriptSegment("s0002", 5.2, 12.4, "Because the numbers in section two still need checking.", LanguageCode.En, 0.9f, 0.0f, [], "S3"),
                new TranscriptSegment("s0003", 12.7, 16.0, "Yes, I checked them this morning.", LanguageCode.En, 0.9f, 0.0f, [], "S1"),
            ]);
        var baseDiarization = new DiarizationResult(
            "1.0", true, 3, false, "S1",
            [new SpeakerInfo("S1", null, 3.3, 1, 140), new SpeakerInfo("S2", null, 5.0, 1, 180), new SpeakerInfo("S3", null, 7.2, 1, 180)],
            [new SpeakerTurn("S2", 0.0, 5.0), new SpeakerTurn("S3", 5.2, 12.4), new SpeakerTurn("S1", 12.7, 16.0)],
            0.0, [QualityFlag.Ok]);

        var mergeEdit = new SpeakerEdit(SpeakerEditKind.Merge, DateTimeOffset.UtcNow, SourceSpeakerId: "S3", TargetSpeakerId: "S2");
        VeritasCue.Core.Diarization.SpeakerEditApplyResult edited =
            VeritasCue.Core.Diarization.SpeakerEditApplier.Apply(baseTranscript, baseDiarization, [mergeEdit], "S1");

        ResponseLatencyDetectionResult mergedRes = ResponseLatencyDetector.DetectWithMeasurements(
            edited.Diarization.Turns,
            "S1",
            edited.AttributedTranscript,
            frames: [],
            MakeBaseline(),
            new Thresholds(),
            isLowSnr: false);

        mergedRes.Cues.Should().BeEmpty("S2 continued speaking (via merged S3) through the gap");

        // Scenario 2: Raw turns have a 5 s gap [5..10], but an attributed transcript segment covers [5.3..9.5].
        var segFilledTranscript = baseTranscript with
        {
            Segments =
            [
                new TranscriptSegment("s0001", 0.0, 5.0, "Did you review the report?", LanguageCode.En, 0.9f, 0.0f, [], "S2"),
                new TranscriptSegment("s0002", 5.3, 9.5, "I am still reading the rest of the question.", LanguageCode.En, 0.9f, 0.0f, [], "S2"),
                new TranscriptSegment("s0003", 10.0, 13.0, "Yes I did.", LanguageCode.En, 0.9f, 0.0f, [], "S1"),
            ],
        };
        ResponseLatencyDetectionResult segFilledRes = ResponseLatencyDetector.DetectWithMeasurements(
            [new SpeakerTurn("S2", 0.0, 5.0), new SpeakerTurn("S1", 10.0, 13.0)],
            "S1",
            segFilledTranscript,
            frames: [],
            MakeBaseline(),
            new Thresholds(),
            isLowSnr: false);

        segFilledRes.Cues.Should().BeEmpty("an attributed transcript segment covers the gap");

        // Scenario 3: Turns & transcript have a 4 s gap [5..9], but VAD speech frames are active during [5.5..8.5].
        var vadTranscript = baseTranscript with
        {
            Segments =
            [
                new TranscriptSegment("s0001", 0.0, 5.0, "Did you review the report?", LanguageCode.En, 0.9f, 0.0f, [], "S2"),
                new TranscriptSegment("s0002", 9.0, 12.0, "Yes I did.", LanguageCode.En, 0.9f, 0.0f, [], "S1"),
            ],
        };
        var vadFrames = new List<AcousticFrameSample>();
        for (int i = 0; i < 1200; i++)
        {
            double t = i * 0.01;
            bool speech = t < 5.0 || (t >= 5.5 && t <= 8.5) || t >= 9.0;
            vadFrames.Add(new AcousticFrameSample(t, t + 0.01, speech ? -20.0 : -55.0, speech ? 150.0 : null, speech));
        }

        ResponseLatencyDetectionResult vadRes = ResponseLatencyDetector.DetectWithMeasurements(
            [new SpeakerTurn("S2", 0.0, 5.0), new SpeakerTurn("S1", 9.0, 12.0)],
            "S1",
            vadTranscript,
            vadFrames,
            MakeBaseline(),
            new Thresholds(),
            isLowSnr: false);

        vadRes.Cues.Should().BeEmpty("continuous VAD speech fills the gap");
    }

    [Fact]
    public void ResponseLatencyDetector_ShortVocalisationInsideGap_KeepsCueWithLoweredConfidenceAndEvidence()
    {
        var transcript = new Transcript(
            "1.0", LanguageCode.En, new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 }, false, "whisper",
            [
                new TranscriptSegment("s0001", 0.0, 4.0, "When did you sign the contract?", LanguageCode.En, 0.9f, 0.0f, [], "S2"),
                new TranscriptSegment("s0002", 7.0, 10.0, "On Thursday afternoon.", LanguageCode.En, 0.9f, 0.0f, [], "S1"),
            ]);
        List<SpeakerTurn> turns =
        [
            new SpeakerTurn("S2", 0.0, 4.0),
            new SpeakerTurn("S1", 7.0, 10.0), // 3.0 s gap [4.0..7.0]
        ];

        var silentGapFrames = new List<AcousticFrameSample>();
        var shortVocFrames = new List<AcousticFrameSample>();
        for (int i = 0; i < 1000; i++)
        {
            double t = i * 0.01;
            bool baseSpeech = t < 4.0 || t >= 7.0;
            bool shortVoc = t >= 5.20 && t < 5.50; // 0.30 s vocalisation inside the 3.0 s gap
            silentGapFrames.Add(new AcousticFrameSample(t, t + 0.01, baseSpeech ? -20.0 : -55.0, baseSpeech ? 150.0 : null, baseSpeech));
            bool withVocSpeech = baseSpeech || shortVoc;
            shortVocFrames.Add(new AcousticFrameSample(t, t + 0.01, withVocSpeech ? -20.0 : -55.0, withVocSpeech ? 150.0 : null, withVocSpeech));
        }

        ResponseLatencyDetectionResult cleanRes = ResponseLatencyDetector.DetectWithMeasurements(
            turns, "S1", transcript, silentGapFrames, MakeBaseline(), new Thresholds(), isLowSnr: false);
        ResponseLatencyDetectionResult vocRes = ResponseLatencyDetector.DetectWithMeasurements(
            turns, "S1", transcript, shortVocFrames, MakeBaseline(), new Thresholds(), isLowSnr: false);

        cleanRes.Cues.Should().ContainSingle();
        vocRes.Cues.Should().ContainSingle("a 0.3 s vocalisation inside a 3 s gap should not reject the cue");

        Cue cleanCue = cleanRes.Cues[0];
        Cue vocCue = vocRes.Cues[0];
        vocCue.Confidence.Should().BeLessThan(cleanCue.Confidence);
        vocCue.Confidence.Should().BeApproximately(Math.Round(cleanCue.Confidence * ResponseLatencyDetector.ShortVocalisationConfidenceFactor, 3), 0.002);
        vocCue.Evidence.Should().ContainSingle();
        vocCue.Evidence[0].Metrics.Should().ContainKey("gapContainsShortVocalisation")
            .WhoseValue.Should().Be(1.0);
        cleanCue.Evidence[0].Metrics.Should().NotContainKey("gapContainsShortVocalisation");
    }
}
