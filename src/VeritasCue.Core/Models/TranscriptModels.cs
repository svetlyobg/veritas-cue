namespace VeritasCue.Core.Models;

public sealed record TranscriptWord(
    string Id,
    string Text,
    double StartSec,
    double EndSec,
    float Probability);

public sealed record TranscriptSegment(
    string Id,
    double StartSec,
    double EndSec,
    string Text,
    LanguageCode Language,
    float AvgProbability,
    float NoSpeechProbability,
    IReadOnlyList<TranscriptWord> Words,
    string? Speaker = null,
    bool Overlap = false);

public sealed record SpeakerTurn(
    string Speaker,
    double StartSec,
    double EndSec);

public sealed record SpeakerInfo(
    string Id,
    string? Label,
    double TotalSpeechSec,
    int TurnCount,
    double? F0MedianHz);

public sealed record DiarizationResult(
    string SchemaVersion,
    bool Enabled,
    int NumSpeakers,
    bool NumSpeakersWasGiven,
    string SubjectSpeaker,
    IReadOnlyList<SpeakerInfo> Speakers,
    IReadOnlyList<SpeakerTurn> Turns,
    double OverlapSec,
    IReadOnlyList<QualityFlag> Quality);

public sealed record Transcript(
    string SchemaVersion,
    LanguageCode DetectedLanguage,
    IReadOnlyDictionary<LanguageCode, double> LanguageShare,
    bool CodeSwitchingDetected,
    string ModelName,
    IReadOnlyList<TranscriptSegment> Segments,
    IReadOnlyList<string>? QualityNotes = null);
