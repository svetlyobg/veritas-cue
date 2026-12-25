using System.Reflection;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using VeritasCue.Core.Text;

namespace VeritasCue.Core.Fusion;

/// <summary>
/// Merges cues from acoustic, vision, and linguistic stages, deduplicates overlapping same-category cues,
/// attaches transcript segment IDs, normalizes severity from |z|, links cross-category cues within ±1 s,
/// builds timeline lanes, and assembles the final <see cref="AnalysisReport"/> (SPEC §3.3, §4.2, §7 M5).
/// </summary>
public sealed class CueFusionService
{
    public const double SameCategoryOverlapMergeThreshold = 0.5;
    public const double CrossCategoryLinkWindowSec = 1.0;

    private static readonly (string Name, string ColorHex, CueCategory[] Categories)[] LaneDefinitions =
    [
        ("Vocal", "#FF8C42", [CueCategory.VocalPitch, CueCategory.VocalEnergy]),
        ("Pause", "#4EA8DE", [CueCategory.Pause, CueCategory.ResponseLatency]),
        ("Rate", "#48BFE3", [CueCategory.SpeechRate]),
        ("Face", "#B5179E", [CueCategory.Blink, CueCategory.Gaze, CueCategory.HeadMovement]),
        ("Linguistic", "#F9C74F", [CueCategory.Hedging, CueCategory.Evasive, CueCategory.Deflection, CueCategory.PronounShift, CueCategory.TenseShift, CueCategory.Filler]),
        ("Contradiction", "#F94144", [CueCategory.Contradiction]),
    ];

    public AnalysisReport Fuse(
        MediaSource source,
        MediaProbe probe,
        AnalysisSettings settings,
        Transcript transcript,
        DiarizationResult? diarization,
        AcousticAnalysis acoustics,
        VisionAnalysis? vision = null,
        LinguisticAnalysis? linguistics = null,
        DateTimeOffset? createdUtc = null,
        string? appVersion = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(acoustics);

        var allRawCues = new List<Cue>();
        allRawCues.AddRange(acoustics.Cues);
        if (vision is not null)
        {
            allRawCues.AddRange(vision.Cues);
        }

        if (linguistics is not null)
        {
            allRawCues.AddRange(linguistics.Cues);
        }

        IReadOnlyList<Cue> fusedCues = FuseCues(allRawCues, transcript.Segments);
        IReadOnlyList<TimelineLane> lanes = BuildLanes(fusedCues, vision);
        IReadOnlyList<QualityFlag> quality = AggregateQualityFlags(diarization, acoustics, vision, linguistics, transcript);

        string resolvedVersion = !string.IsNullOrWhiteSpace(appVersion)
            ? appVersion
            : GetDefaultAppVersion();

        var limitationList = new List<string>();
        if (SrtReader.IsSrtImport(transcript))
        {
            limitationList.Add(SrtReader.ImportedSrtLimitation);
        }

        if (transcript is { QualityNotes.Count: > 0 })
        {
            foreach (string note in transcript.QualityNotes)
            {
                if (!string.IsNullOrWhiteSpace(note) && !limitationList.Contains(note, StringComparer.Ordinal))
                {
                    limitationList.Add(note);
                }
            }
        }

        if (vision is { QualityNotes.Count: > 0 })
        {
            foreach (string note in vision.QualityNotes)
            {
                if (!string.IsNullOrWhiteSpace(note) && !limitationList.Contains(note, StringComparer.Ordinal))
                {
                    limitationList.Add(note);
                }
            }
        }

        IReadOnlyList<string>? limitations = limitationList.Count > 0 ? limitationList : null;

        return new AnalysisReport(
            SchemaVersion: VeritasJson.SchemaVersion,
            AppVersion: resolvedVersion,
            CreatedUtc: createdUtc ?? DateTimeOffset.UtcNow,
            Source: source,
            Probe: probe,
            Settings: settings,
            Transcript: transcript,
            Diarization: diarization,
            Acoustics: acoustics,
            Vision: vision,
            Linguistics: linguistics,
            Cues: fusedCues,
            Lanes: lanes,
            Quality: quality,
            Disclaimer: VeritasJson.DefaultDisclaimer,
            Limitations: limitations);
    }

    public IReadOnlyList<Cue> FuseCues(
        IEnumerable<Cue> rawCues,
        IReadOnlyList<TranscriptSegment>? segments = null)
    {
        ArgumentNullException.ThrowIfNull(rawCues);

        // 1. Normalize severity (|z| for acoustic/vision when present) and attach segment IDs.
        var normalized = new List<Cue>();
        foreach (Cue raw in rawCues)
        {
            double start = Math.Min(raw.StartSec, raw.EndSec);
            double end = Math.Max(raw.StartSec, raw.EndSec);
            Severity severity = ResolveSeverity(raw);
            IReadOnlyList<Evidence> evidence = AttachSegmentIdIfMissing(raw.Evidence, start, end, segments);

            normalized.Add(raw with
            {
                StartSec = Math.Round(start, 3),
                EndSec = Math.Round(end, 3),
                Severity = severity,
                Confidence = Math.Clamp(Math.Round(raw.Confidence, 3), 0.0, 1.0),
                Evidence = evidence,
                RelatedCueIds = [],
            });
        }

        // 2. Merge overlapping (> 50%) cues of the same category.
        var merged = new List<Cue>();
        foreach (IGrouping<CueCategory, Cue> group in normalized.GroupBy(c => c.Category))
        {
            List<Cue> ordered = group
                .OrderBy(c => c.StartSec)
                .ThenBy(c => c.EndSec)
                .ThenByDescending(c => c.Confidence)
                .ToList();

            var groupMerged = new List<Cue>();
            foreach (Cue candidate in ordered)
            {
                int matchIndex = -1;
                for (int i = 0; i < groupMerged.Count; i++)
                {
                    if (OverlapsMoreThanHalf(groupMerged[i], candidate))
                    {
                        matchIndex = i;
                        break;
                    }
                }

                if (matchIndex >= 0)
                {
                    groupMerged[matchIndex] = MergeTwoCues(groupMerged[matchIndex], candidate);
                }
                else
                {
                    groupMerged.Add(candidate);
                }
            }

            merged.AddRange(groupMerged);
        }

        // 3. Sort by StartSec, then EndSec, then Category, then Title, and assign stable sequential IDs.
        List<Cue> sorted = merged
            .OrderBy(c => c.StartSec)
            .ThenBy(c => c.EndSec)
            .ThenBy(c => c.Category)
            .ThenBy(c => c.Title, StringComparer.Ordinal)
            .ToList();

        var withIds = new Cue[sorted.Count];
        for (int i = 0; i < sorted.Count; i++)
        {
            withIds[i] = sorted[i] with { Id = FormattableString.Invariant($"c{i + 1:0000}") };
        }

        // 4. Link cross-category cues within ±1 s symmetrically via RelatedCueIds.
        var relatedSets = new SortedSet<string>[withIds.Length];
        for (int i = 0; i < withIds.Length; i++)
        {
            relatedSets[i] = new SortedSet<string>(StringComparer.Ordinal);
        }

        for (int i = 0; i < withIds.Length; i++)
        {
            for (int j = i + 1; j < withIds.Length; j++)
            {
                if (withIds[i].Category == withIds[j].Category)
                {
                    continue;
                }

                if (IntervalGapSec(withIds[i], withIds[j]) <= CrossCategoryLinkWindowSec + 1e-9)
                {
                    relatedSets[i].Add(withIds[j].Id);
                    relatedSets[j].Add(withIds[i].Id);
                }
            }
        }

        for (int i = 0; i < withIds.Length; i++)
        {
            if (relatedSets[i].Count > 0)
            {
                withIds[i] = withIds[i] with { RelatedCueIds = relatedSets[i].ToList() };
            }
        }

        return withIds;
    }

    public static string GetLaneName(CueCategory category)
    {
        foreach (var (name, _, categories) in LaneDefinitions)
        {
            if (categories.Contains(category))
            {
                return name;
            }
        }

        return "Other";
    }

    public static IReadOnlyList<TimelineLane> BuildLanes(
        IReadOnlyList<Cue> fusedCues,
        VisionAnalysis? vision = null)
    {
        var lanes = new List<TimelineLane>(LaneDefinitions.Length);
        foreach (var (name, colorHex, categories) in LaneDefinitions)
        {
            List<string> cueIds = fusedCues
                .Where(c => categories.Contains(c.Category))
                .Select(c => c.Id)
                .ToList();

            // Face lane appears only when vision is enabled with FaceCoverage >= 0.5 or has cues (SPEC §7 M8).
            if (string.Equals(name, "Face", StringComparison.Ordinal) &&
                cueIds.Count == 0 &&
                (vision is null || vision.FaceCoverage < 0.5))
            {
                continue;
            }

            lanes.Add(new TimelineLane(name, colorHex, cueIds));
        }

        return lanes;
    }

    public static IReadOnlyList<QualityFlag> AggregateQualityFlags(
        DiarizationResult? diarization,
        AcousticAnalysis acoustics,
        VisionAnalysis? vision,
        LinguisticAnalysis? linguistics,
        Transcript? transcript = null)
    {
        var flags = new List<QualityFlag>();
        var seen = new HashSet<QualityFlag>();

        void AddRange(IReadOnlyList<QualityFlag>? source)
        {
            if (source is null)
            {
                return;
            }

            foreach (QualityFlag flag in source)
            {
                if (flag != QualityFlag.Ok && seen.Add(flag))
                {
                    flags.Add(flag);
                }
            }
        }

        AddRange(diarization?.Quality);
        AddRange(acoustics.Quality);
        AddRange(vision?.Quality);
        AddRange(linguistics?.Quality);

        if (transcript is not null &&
            string.Equals(transcript.ModelName, SrtReader.ImportedModelName, StringComparison.Ordinal) &&
            SrtReader.HasNoPunctuation(transcript) &&
            seen.Add(QualityFlag.LowAsrConfidence))
        {
            flags.Add(QualityFlag.LowAsrConfidence);
        }

        if (flags.Count == 0)
        {
            flags.Add(QualityFlag.Ok);
        }

        return flags;
    }

    internal static Severity ResolveSeverity(Cue cue)
    {
        if (cue.Source is not (CueSource.Acoustic or CueSource.Vision))
        {
            return cue.Severity;
        }

        double? maxAbsZ = TryExtractMaxAbsRobustZ(cue.Evidence);
        if (maxAbsZ is null)
        {
            return cue.Severity;
        }

        double absZ = maxAbsZ.Value;
        if (absZ > 5.0)
        {
            return Severity.High;
        }

        if (absZ >= 3.5)
        {
            return Severity.Medium;
        }

        return Severity.Low;
    }

    private static double? TryExtractMaxAbsRobustZ(IReadOnlyList<Evidence>? evidence)
    {
        if (evidence is null || evidence.Count == 0)
        {
            return null;
        }

        double? best = null;
        foreach (Evidence ev in evidence)
        {
            if (ev.Metrics is null)
            {
                continue;
            }

            if (ev.Metrics.TryGetValue("robustZ", out double z) ||
                ev.Metrics.TryGetValue("z", out z))
            {
                double absZ = Math.Abs(z);
                if (best is null || absZ > best.Value)
                {
                    best = absZ;
                }
            }
        }

        return best;
    }

    private static bool OverlapsMoreThanHalf(Cue a, Cue b)
    {
        double durA = a.EndSec - a.StartSec;
        double durB = b.EndSec - b.StartSec;
        double minDur = Math.Min(durA, durB);
        if (minDur <= 1e-9)
        {
            return Math.Abs(a.StartSec - b.StartSec) <= 1e-3 && Math.Abs(a.EndSec - b.EndSec) <= 1e-3;
        }

        double overlap = Math.Max(0.0, Math.Min(a.EndSec, b.EndSec) - Math.Max(a.StartSec, b.StartSec));
        return (overlap / minDur) > SameCategoryOverlapMergeThreshold;
    }

    private static double IntervalGapSec(Cue a, Cue b)
    {
        return Math.Max(0.0, Math.Max(a.StartSec, b.StartSec) - Math.Min(a.EndSec, b.EndSec));
    }

    private static Cue MergeTwoCues(Cue a, Cue b)
    {
        Cue primary = ChoosePrimary(a, b);
        Cue secondary = ReferenceEquals(primary, a) ? b : a;

        double start = Math.Min(a.StartSec, b.StartSec);
        double end = Math.Max(a.EndSec, b.EndSec);
        double confidence = Math.Max(a.Confidence, b.Confidence);
        Severity severity = (Severity)Math.Max((int)a.Severity, (int)b.Severity);
        string? speaker = primary.Speaker ?? secondary.Speaker;

        var mergedEvidence = new List<Evidence>(primary.Evidence.Count + secondary.Evidence.Count);
        mergedEvidence.AddRange(primary.Evidence);
        foreach (Evidence ev in secondary.Evidence)
        {
            if (!mergedEvidence.Any(existing => AreEquivalentEvidence(existing, ev)))
            {
                mergedEvidence.Add(ev);
            }
        }

        Cue combined = primary with
        {
            StartSec = Math.Round(start, 3),
            EndSec = Math.Round(end, 3),
            Confidence = Math.Clamp(Math.Round(confidence, 3), 0.0, 1.0),
            Severity = severity,
            Speaker = speaker,
            Evidence = mergedEvidence,
        };

        // Re-evaluate severity from merged evidence in case secondary had a higher |z|.
        return combined with { Severity = ResolveSeverity(combined) };
    }

    private static Cue ChoosePrimary(Cue a, Cue b)
    {
        if (b.Confidence > a.Confidence)
        {
            return b;
        }

        if (a.Confidence > b.Confidence)
        {
            return a;
        }

        if (b.Severity > a.Severity)
        {
            return b;
        }

        return a;
    }

    private static bool AreEquivalentEvidence(Evidence a, Evidence b)
    {
        if (!string.Equals(a.SegmentId, b.SegmentId, StringComparison.Ordinal) ||
            !string.Equals(a.Quote, b.Quote, StringComparison.Ordinal))
        {
            return false;
        }

        if (a.Metrics is null && b.Metrics is null)
        {
            return true;
        }

        if (a.Metrics is null || b.Metrics is null || a.Metrics.Count != b.Metrics.Count)
        {
            return false;
        }

        foreach (var (key, val) in a.Metrics)
        {
            if (!b.Metrics.TryGetValue(key, out double otherVal) || Math.Abs(val - otherVal) > 1e-6)
            {
                return false;
            }
        }

        return true;
    }

    private static IReadOnlyList<Evidence> AttachSegmentIdIfMissing(
        IReadOnlyList<Evidence> evidence,
        double startSec,
        double endSec,
        IReadOnlyList<TranscriptSegment>? segments)
    {
        if (segments is null || segments.Count == 0)
        {
            return evidence;
        }

        if (evidence.Any(e => !string.IsNullOrWhiteSpace(e.SegmentId)))
        {
            return evidence;
        }

        string? bestSegmentId = FindBestSegmentId(startSec, endSec, segments);
        if (bestSegmentId is null)
        {
            return evidence;
        }

        if (evidence.Count == 0)
        {
            return [new Evidence(bestSegmentId, null, null)];
        }

        var updated = new List<Evidence>(evidence.Count);
        updated.Add(evidence[0] with { SegmentId = bestSegmentId });
        for (int i = 1; i < evidence.Count; i++)
        {
            updated.Add(evidence[i]);
        }

        return updated;
    }

    private static string? FindBestSegmentId(
        double startSec,
        double endSec,
        IReadOnlyList<TranscriptSegment> segments)
    {
        string? bestId = null;
        double bestOverlap = 0.0;

        foreach (TranscriptSegment seg in segments)
        {
            double overlap = Math.Max(0.0, Math.Min(endSec, seg.EndSec) - Math.Max(startSec, seg.StartSec));
            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                bestId = seg.Id;
            }
        }

        if (bestId is not null)
        {
            return bestId;
        }

        // Fall back to nearest segment within ±1 s (e.g. a pause right before an answer).
        double bestGap = CrossCategoryLinkWindowSec + 1e-9;
        foreach (TranscriptSegment seg in segments)
        {
            double gap = Math.Max(0.0, Math.Max(startSec, seg.StartSec) - Math.Min(endSec, seg.EndSec));
            if (gap < bestGap)
            {
                bestGap = gap;
                bestId = seg.Id;
            }
        }

        return bestId;
    }

    private static string GetDefaultAppVersion()
    {
        string? infoVersion = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            int plusIdx = infoVersion.IndexOf('+');
            return plusIdx > 0 ? infoVersion[..plusIdx] : infoVersion;
        }

        Version? version = Assembly.GetEntryAssembly()?.GetName().Version
            ?? typeof(CueFusionService).Assembly.GetName().Version;
        if (version is not null && (version.Major > 0 || version.Minor > 0 || version.Build > 0))
        {
            return FormattableString.Invariant($"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}");
        }

        return "0.1.0";
    }
}
