namespace VeritasCue.Core.Models;

public enum SubjectRangeEditKind
{
    Mark,
    Unmark,
    Clear,
}

public sealed record SubjectRangeEdit(
    SubjectRangeEditKind Kind,
    DateTimeOffset CreatedUtc,
    double StartSec = 0.0,
    double EndSec = 0.0);

public sealed record SubjectRangeEditLog(
    string SchemaVersion,
    IReadOnlyList<SubjectRangeEdit> Edits);
