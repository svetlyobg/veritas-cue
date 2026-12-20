namespace VeritasCue.Core.Models;

public sealed record MediaSource(
    SourceKind Kind,
    string OriginalInput,
    string LocalPath,
    string? Title,
    string? Uploader,
    string? VideoId,
    DateTimeOffset AcquiredUtc);

public sealed record MediaProbe(
    double DurationSec,
    bool HasAudio,
    bool HasVideo,
    string? VideoCodec,
    int? Width,
    int? Height,
    double? Fps,
    string? AudioCodec,
    int? AudioSampleRate,
    int? AudioChannels);
