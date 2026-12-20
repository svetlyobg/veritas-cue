namespace VeritasCue.Core.Models;

public enum SpeakerEditKind
{
    Label,
    Merge,
    Dissolve,
    Assign,
    Split,
}

public sealed record TurnReassignment(
    double StartSec,
    double EndSec,
    string? TargetSpeaker);

public sealed record SpeakerEdit(
    SpeakerEditKind Kind,
    DateTimeOffset CreatedUtc,
    string? SpeakerId = null,
    string? Label = null,
    string? SourceSpeakerId = null,
    string? TargetSpeakerId = null,
    IReadOnlyList<TurnReassignment>? TurnReassignments = null,
    IReadOnlyList<string>? SegmentIds = null,
    IReadOnlyList<TimeRange>? TurnRanges = null,
    string? SegmentId = null,
    int? SplitBeforeWordIndex = null);

public sealed record SpeakerEditLog(
    string SchemaVersion,
    IReadOnlyList<SpeakerEdit> Edits);

public sealed record UnassignedTurnInfo(
    double StartSec,
    double EndSec,
    string Reason,
    double? BestSimilarity = null,
    string? BestCandidate = null);

public sealed record DissolveProposal(
    string SourceSpeakerId,
    IReadOnlyList<TurnReassignment> Reassignments,
    IReadOnlyList<UnassignedTurnInfo> UnassignedTurns);

public sealed record SpeakerInterruptionPair(
    string Interrupter,
    string Interrupted,
    int Count);
