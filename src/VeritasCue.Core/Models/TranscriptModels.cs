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
    IReadOnlyList<TranscriptWord> Words);

public sealed record Transcript(
    string SchemaVersion,
    LanguageCode DetectedLanguage,
    IReadOnlyDictionary<LanguageCode, double> LanguageShare,
    bool CodeSwitchingDetected,
    string ModelName,
    IReadOnlyList<TranscriptSegment> Segments);
