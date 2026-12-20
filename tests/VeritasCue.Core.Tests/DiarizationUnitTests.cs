using FluentAssertions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using VeritasCue.Diarization;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class DiarizationUnitTests
{
    [Fact]
    public void SpeakerAssigner_SplitsSegmentAtSpeakerChange_WithLetterSuffixes()
    {
        var transcript = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.Bg,
            new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 1.0 },
            CodeSwitchingDetected: false,
            ModelName: "test",
            Segments:
            [
                new TranscriptSegment(
                    "s0012",
                    0.0,
                    4.0,
                    "Как сте? Добре съм.",
                    LanguageCode.Bg,
                    0.95f,
                    0.01f,
                    [
                        new TranscriptWord("s0012w001", "Как", 0.0, 0.5, 0.96f),
                        new TranscriptWord("s0012w002", "сте?", 0.6, 1.2, 0.94f),
                        new TranscriptWord("s0012w003", "Добре", 2.0, 2.8, 0.95f),
                        new TranscriptWord("s0012w004", "съм.", 2.9, 3.8, 0.95f),
                    ]),
            ]);

        IReadOnlyList<SpeakerTurn> turns =
        [
            new SpeakerTurn("S1", 0.0, 1.5),
            new SpeakerTurn("S2", 1.8, 4.0),
        ];

        Transcript attributed = SpeakerAssigner.Assign(transcript, turns);

        attributed.Segments.Should().HaveCount(2);
        attributed.Segments[0].Id.Should().Be("s0012a");
        attributed.Segments[0].Speaker.Should().Be("S1");
        attributed.Segments[0].Text.Should().Be("Как сте?");
        attributed.Segments[0].Overlap.Should().BeFalse();

        attributed.Segments[1].Id.Should().Be("s0012b");
        attributed.Segments[1].Speaker.Should().Be("S2");
        attributed.Segments[1].Text.Should().Be("Добре съм.");
        attributed.Segments[1].Overlap.Should().BeFalse();
    }

    [Fact]
    public void SpeakerAssigner_MarksOverlap_WhenTwoSpeakersOverlapMoreThanHalfWord()
    {
        var transcript = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.En,
            new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 },
            CodeSwitchingDetected: false,
            ModelName: "test",
            Segments:
            [
                new TranscriptSegment(
                    "s0001",
                    1.0,
                    2.0,
                    "exactly",
                    LanguageCode.En,
                    0.90f,
                    0.02f,
                    [new TranscriptWord("s0001w001", "exactly", 1.0, 2.0, 0.90f)]),
            ]);

        IReadOnlyList<SpeakerTurn> turns =
        [
            new SpeakerTurn("S1", 0.5, 2.2),
            new SpeakerTurn("S2", 1.1, 1.9), // 0.8 s overlap out of 1.0 s word (> 50%)
        ];

        Transcript attributed = SpeakerAssigner.Assign(transcript, turns);

        attributed.Segments.Should().HaveCount(1);
        attributed.Segments[0].Id.Should().Be("s0001");
        attributed.Segments[0].Speaker.Should().Be("S1");
        attributed.Segments[0].Overlap.Should().BeTrue();
        SpeakerAssigner.ComputeTotalOverlapSec(turns).Should().BeApproximately(0.8, 1e-6);
    }

    [Fact]
    public void SubjectSelector_PicksMostSpeech_BreaksTiesByLongestTurn_AndRespectsOverride()
    {
        IReadOnlyList<SpeakerInfo> speakers =
        [
            new SpeakerInfo("S1", null, TotalSpeechSec: 40.0, TurnCount: 4, F0MedianHz: 180.0),
            new SpeakerInfo("S2", null, TotalSpeechSec: 40.0, TurnCount: 2, F0MedianHz: 130.0),
        ];
        IReadOnlyList<SpeakerTurn> turns =
        [
            new SpeakerTurn("S1", 0.0, 10.0),
            new SpeakerTurn("S2", 10.0, 35.0), // 25 s longest single turn
            new SpeakerTurn("S1", 35.0, 45.0),
            new SpeakerTurn("S2", 45.0, 60.0),
        ];

        SubjectSelector.SelectionResult tied = SubjectSelector.Select(speakers, turns);
        tied.SubjectSpeaker.Should().Be("S2");
        tied.IsUncertain.Should().BeTrue(); // 50% vs 50% within 5% margin

        SubjectSelector.SelectionResult overridden = SubjectSelector.Select(speakers, turns, overrideSpeaker: "S1");
        overridden.SubjectSpeaker.Should().Be("S1");
        overridden.IsUncertain.Should().BeFalse();
    }
}
