using FluentAssertions;
using VeritasCue.Acoustics;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using Xunit;

namespace VeritasCue.Acoustics.Tests;

public sealed class FillerCueDetectorTests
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

    private static TranscriptSegment MakeSeg(string id, LanguageCode lang, string speaker, params (string Text, double Start, double End)[] words)
    {
        var list = words.Select((w, idx) => new TranscriptWord($"{id}w{idx + 1:D3}", w.Text, w.Start, w.End, 0.9f)).ToList();
        return new TranscriptSegment(
            id,
            words[0].Start,
            words[^1].End,
            string.Join(" ", words.Select(w => w.Text)),
            lang,
            0.9f,
            0.05f,
            list,
            speaker);
    }

    [Fact]
    public void Lexicon_BgAndEnStrictAndConservative_AppliesSyntacticGating()
    {
        TranscriptSegment bgSeg = MakeSeg("s0001", LanguageCode.Bg, "S1",
            ("Значи,", 1.0, 1.3),         // sentence-initial conservative -> YES
            ("това", 1.35, 1.6),
            ("значи", 1.65, 1.9),         // mid-sentence verb -> NO
            ("успех,", 1.95, 2.3),
            ("ами", 2.4, 2.6),            // strict -> YES
            ("един", 2.7, 2.9),           // multi-word "един вид" -> YES
            ("вид", 2.95, 3.2),
            ("такова.", 3.3, 3.6));       // strict -> YES

        TranscriptSegment enSeg = MakeSeg("s0002", LanguageCode.En, "S1",
            ("I", 5.0, 5.1),
            ("like", 5.15, 5.4),          // mid-sentence verb -> NO
            ("coffee,", 5.45, 5.8),
            ("like,", 6.2, 6.45),         // comma + pause isolated -> YES
            ("you", 6.6, 6.75),           // multi-word "you know" -> YES
            ("know", 6.8, 7.0),
            ("um", 7.2, 7.4));            // strict -> YES

        var bgMarkers = new List<FillerMarker>();
        FillerCueDetector.ExtractLexiconFillers(bgSeg, bgMarkers);
        bgMarkers.Select(m => m.Text).Should().Equal("значи", "ами", "един вид", "такова");

        var enMarkers = new List<FillerMarker>();
        FillerCueDetector.ExtractLexiconFillers(enSeg, enMarkers);
        enMarkers.Select(m => m.Text).Should().Equal("like", "you know", "um");
    }

    [Fact]
    public void AcousticFallback_DetectsFlatF0VoicedGap_IgnoresFluctuatingOrWordCovered()
    {
        // Build 3 seconds of 10 ms frames
        var frames = new List<AcousticFrameSample>();
        for (int i = 0; i < 300; i++)
        {
            double s = i * 0.01;
            double e = s + 0.01;
            // 0.20..0.50s (300 ms): flat F0 ~150 Hz, no word -> SHOULD detect
            // 1.00..1.30s (300 ms): fluctuating F0 (120..220 Hz), no word -> should NOT detect
            // 2.00..2.30s (300 ms): flat F0 ~150 Hz, covered by word -> should NOT detect
            bool isSpeech = (s >= 0.20 && s < 0.50) || (s >= 1.00 && s < 1.30) || (s >= 2.00 && s < 2.30);
            double? f0 = null;
            if (s >= 0.20 && s < 0.50)
            {
                f0 = 150.0 + ((i % 3) - 1) * 2.0; // within ±1.3%
            }
            else if (s >= 1.00 && s < 1.30)
            {
                f0 = 120.0 + ((i - 100) * 3.5); // sweeping 120 -> 225 Hz
            }
            else if (s >= 2.00 && s < 2.30)
            {
                f0 = 150.0;
            }

            frames.Add(new AcousticFrameSample(s, e, isSpeech ? -18.0 : -50.0, f0, isSpeech));
        }

        Transcript transcript = new(
            VeritasJson.SchemaVersion,
            LanguageCode.Bg,
            new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 1.0 },
            false,
            "test",
            [MakeSeg("s0001", LanguageCode.Bg, "S1", ("дума", 2.0, 2.35))]);

        var markers = new List<FillerMarker>();
        FillerCueDetector.ExtractAcousticFallbackFillers(
            frames,
            transcript,
            subjectRanges: null,
            overlapRanges: [],
            subjectSpeaker: "S1",
            isLowSnr: false,
            markers);

        markers.Should().ContainSingle();
        markers[0].IsAcousticFallback.Should().BeTrue();
        markers[0].Text.Should().Be("filler?");
        markers[0].Confidence.Should().Be(0.4);
        markers[0].StartSec.Should().BeApproximately(0.20, 0.02);
    }

    [Fact]
    public void Detect_TriggersBurstRuleAndIgnoresNonSubject()
    {
        // Subject is S2. S1 has a burst (must be ignored). S2 has 3 fillers in a 6s turn -> triggers Filler cue.
        Transcript transcript = new(
            VeritasJson.SchemaVersion,
            LanguageCode.Bg,
            new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 1.0 },
            false,
            "test",
            [
                MakeSeg("s0001", LanguageCode.Bg, "S1", ("ами", 0.5, 0.8), ("такова", 1.0, 1.4), ("абе", 1.6, 1.9)),
                MakeSeg("s0002", LanguageCode.Bg, "S2", ("Добър", 3.0, 3.4), ("ден", 3.5, 3.8)),
                MakeSeg("s0003", LanguageCode.Bg, "S2", ("Ами", 10.0, 10.3), ("такова", 11.0, 11.4), ("ъъъ", 12.0, 12.4), ("не", 13.0, 13.3), ("знам", 13.5, 14.0)),
            ]);

        DiarizationResult diar = new(
            VeritasJson.SchemaVersion,
            Enabled: true,
            NumSpeakers: 2,
            NumSpeakersWasGiven: false,
            SubjectSpeaker: "S2",
            Speakers: [new SpeakerInfo("S1", null, 3.0, 1, 120), new SpeakerInfo("S2", null, 10.0, 2, 150)],
            Turns:
            [
                new SpeakerTurn("S1", 0.0, 2.5),
                new SpeakerTurn("S2", 3.0, 6.0),
                new SpeakerTurn("S2", 10.0, 16.0),
            ],
            OverlapSec: 0.0,
            Quality: [QualityFlag.Ok]);

        FillerDetectionResult result = FillerCueDetector.Detect(transcript, [], MakeBaseline(), false, diar);

        result.Cues.Should().ContainSingle();
        Cue cue = result.Cues[0];
        cue.Category.Should().Be(CueCategory.Filler);
        cue.Source.Should().Be(CueSource.Lexicon);
        cue.Speaker.Should().Be("S2");
        cue.Evidence[0].Metrics!["count"].Should().Be(3.0);
    }

    [Fact]
    public void ResponseLatencyDetector_ReturnsBelowThresholdMeasurementsToo()
    {
        Transcript transcript = new(
            VeritasJson.SchemaVersion,
            LanguageCode.En,
            new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 },
            false,
            "test",
            [
                MakeSeg("s0001", LanguageCode.En, "S1", ("Ready?", 0.0, 2.0)),
                MakeSeg("s0002", LanguageCode.En, "S2", ("Yes.", 2.4, 3.0)),
                MakeSeg("s0003", LanguageCode.En, "S1", ("Why?", 4.0, 5.0)),
                MakeSeg("s0004", LanguageCode.En, "S2", ("Because.", 7.5, 8.5)),
            ]);

        List<SpeakerTurn> turns =
        [
            new SpeakerTurn("S1", 0.0, 2.0),
            new SpeakerTurn("S2", 2.4, 3.0),
            new SpeakerTurn("S1", 4.0, 5.0),
            new SpeakerTurn("S2", 7.5, 8.5),
        ];

        ResponseLatencyDetectionResult res = ResponseLatencyDetector.DetectWithMeasurements(
            turns, "S2", transcript, [], MakeBaseline(), new Thresholds(), isLowSnr: false);

        res.Measurements.Should().HaveCount(2);
        res.Measurements[0].LatencySec.Should().BeApproximately(0.4, 0.01);
        res.Measurements[0].ExceedsThreshold.Should().BeFalse();
        res.Measurements[1].LatencySec.Should().BeApproximately(2.5, 0.01);
        res.Measurements[1].ExceedsThreshold.Should().BeTrue();
        res.Cues.Should().ContainSingle();
    }
}
