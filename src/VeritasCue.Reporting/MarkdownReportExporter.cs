using System.Globalization;
using System.Text;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Diarization;
using VeritasCue.Core.Fusion;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Text;

namespace VeritasCue.Reporting;

/// <summary>
/// Exports an <see cref="AnalysisReport"/> as a human-readable UTF-8 Markdown document (without BOM)
/// following the layout in SPEC §4.6.
/// </summary>
public sealed class MarkdownReportExporter : IReportExporter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public string Format => "md";

    public Task ExportAsync(AnalysisReport report, string outputPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        string markdown = Render(report);
        return JobStore.WriteTextAtomicAsync(outputPath, markdown, cancellationToken);
    }

    public string Render(AnalysisReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder(4096);

        // 1. Title, source, duration, date, languages, model names
        AppendHeader(sb, report);

        // 2. Disclaimer block (blockquote, bold)
        sb.Append("> **Disclaimer:** ").Append(report.Disclaimer).Append("\n\n");

        // 3. Data-quality section (SNR, flags, baseline window, fallback notice)
        AppendDataQuality(sb, report);

        // 3a. Speakers table (id, label, speech %, turns, F0 median) and analyzed subject
        AppendSpeakersSection(sb, report);

        // 4. Summary table: count per category and severity
        AppendSummaryTable(sb, report);

        // 5. Cue list ordered by time
        AppendCueList(sb, report);

        // 6. Contradiction pairs with both quotes and timestamps
        AppendContradictions(sb, report);

        // 7. Full transcript with segment timestamps, speaker labels, and ⚑ markers
        AppendTranscript(sb, report);

        // 8. Method notes (thresholds used) and limitations
        AppendMethodNotes(sb, report);

        return sb.ToString();
    }

    private static void AppendHeader(StringBuilder sb, AnalysisReport report)
    {
        string title = !string.IsNullOrWhiteSpace(report.Source.Title)
            ? report.Source.Title
            : Path.GetFileName(report.Source.LocalPath);

        sb.Append("# Analysis Report: ").Append(title).Append("\n\n");
        sb.Append("- **Source:** `").Append(report.Source.OriginalInput).Append("` (")
            .Append(report.Source.Kind).Append(")\n");
        sb.Append("- **Duration:** ").Append(FormatDuration(report.Probe.DurationSec))
            .Append(" (").Append(report.Probe.DurationSec.ToString("0.0", Inv)).Append(" s)\n");
        sb.Append("- **Analyzed (UTC):** ").Append(report.CreatedUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", Inv))
            .Append("\n");
        sb.Append("- **App Version:** `").Append(report.AppVersion).Append("` (schema `")
            .Append(report.SchemaVersion).Append("`)\n");
        sb.Append("- **Languages:** ").Append(FormatLanguages(report.Transcript)).Append("\n");
        sb.Append("- **Models:** ").Append(FormatModels(report)).Append("\n\n");
    }

    private static void AppendDataQuality(StringBuilder sb, AnalysisReport report)
    {
        AcousticAnalysis ac = report.Acoustics;
        BaselineStats bl = ac.Baseline;

        sb.Append("## Data Quality\n\n");
        sb.Append("- **Estimated SNR:** ").Append(ac.SnrDb.ToString("0.0", Inv)).Append(" dB\n");
        sb.Append("- **Quality Flags:** ").Append(string.Join(", ", report.Quality.Select(f => $"`{f}`"))).Append("\n");
        sb.Append("- **Baseline Window:** `[").Append(FormatTime(bl.WindowStartSec)).Append('–')
            .Append(FormatTime(bl.WindowEndSec)).Append("]` (")
            .Append(bl.SpeechSec.ToString("0.0", Inv)).Append(" s of speech)\n");

        if (bl.IsFallback)
        {
            sb.Append("- **Baseline Notice:** Whole-recording robust statistics were used as a fallback because insufficient clean baseline speech was available in the initial window.\n");
        }

        sb.Append("- **Baseline Stats:** F0 = ")
            .Append(bl.F0MedianHz.ToString("0.0", Inv)).Append(" ± ").Append(bl.F0MadHz.ToString("0.0", Inv))
            .Append(" Hz; RMS = ")
            .Append(bl.RmsMedianDb.ToString("0.0", Inv)).Append(" ± ").Append(bl.RmsMadDb.ToString("0.0", Inv))
            .Append(" dB; Rate = ")
            .Append(bl.SyllablesPerSecMedian.ToString("0.00", Inv)).Append(" ± ").Append(bl.SyllablesPerSecMad.ToString("0.00", Inv))
            .Append(" syl/s; Pause p95 = ")
            .Append(bl.PauseP95Sec.ToString("0.00", Inv)).Append(" s\n");

        if (report.Vision is { } vis)
        {
            sb.Append("- **Vision:** Face coverage ")
                .Append((vis.FaceCoverage * 100.0).ToString("0.0", Inv)).Append("% at ")
                .Append(vis.SampleFps.ToString("0.0", Inv)).Append(" fps");
            if (vis.BlinkSampleFps.HasValue)
            {
                sb.Append(" (blink tracking ").Append(vis.BlinkSampleFps.Value.ToString("0.0", Inv)).Append(" fps)");
            }

            if (vis.BaselineBlinksPerMinute.HasValue)
            {
                sb.Append("; baseline blink rate ").Append(vis.BaselineBlinksPerMinute.Value.ToString("0.0", Inv)).Append(" blinks/min");
            }

            if (vis.BaselineHeadMotionDegPerSec.HasValue)
            {
                sb.Append("; baseline head motion ").Append(vis.BaselineHeadMotionDegPerSec.Value.ToString("0.0", Inv)).Append(" deg/s");
            }

            sb.Append('\n');
        }

        sb.Append('\n');
    }

    private static void AppendSpeakersSection(StringBuilder sb, AnalysisReport report)
    {
        sb.Append("## Speakers\n\n");

        DiarizationResult? dia = report.Diarization;
        if (dia is null || !dia.Enabled || dia.Speakers.Count == 0)
        {
            sb.Append("Speaker diarization was disabled or unavailable; single-subject analysis was applied.\n\n");
            return;
        }

        double totalSpeech = dia.Speakers.Sum(s => s.TotalSpeechSec);
        Dictionary<string, string?> labelMap = dia.Speakers.ToDictionary(s => s.Id, s => s.Label, StringComparer.Ordinal);
        IReadOnlyList<SpeakerInterruptionPair> interruptionPairs = InterruptionCounter.CountPairs(dia.Turns);
        IReadOnlyDictionary<string, int> interruptionsMade = InterruptionCounter.CountMadeBySpeaker(dia.Turns);

        string subjectDisplay = FormatSpeakerDisplay(dia.SubjectSpeaker, labelMap);
        sb.Append("Analyzed subject: **").Append(subjectDisplay).Append("**");
        if (dia.OverlapSec > 0)
        {
            sb.Append(" (overlapping speech: ").Append(dia.OverlapSec.ToString("0.0", Inv)).Append(" s)");
        }

        if (dia.Quality.Contains(QualityFlag.SubjectUncertain))
        {
            sb.Append(" — *subject selection was close (< 5% margin); verify speaker assignment*");
        }

        sb.Append(".\n\n");

        sb.Append("| Speaker | Label | Speech % | Turns | Interruptions | F0 Median | Role |\n");
        sb.Append("|---------|-------|---------:|------:|--------------:|----------:|------|\n");

        foreach (SpeakerInfo spk in dia.Speakers)
        {
            double pct = totalSpeech > 0 ? (spk.TotalSpeechSec / totalSpeech) * 100.0 : 0.0;
            string label = string.IsNullOrWhiteSpace(spk.Label) ? "—" : EscapePipe(spk.Label);
            int interruptCount = interruptionsMade.GetValueOrDefault(spk.Id);
            string f0 = spk.F0MedianHz.HasValue ? $"{spk.F0MedianHz.Value.ToString("0.0", Inv)} Hz" : "n/a";
            string role = string.Equals(spk.Id, dia.SubjectSpeaker, StringComparison.Ordinal) ? "**Subject**" : "—";

            sb.Append("| ").Append(spk.Id)
                .Append(" | ").Append(label)
                .Append(" | ").Append(pct.ToString("0.0", Inv)).Append('%')
                .Append(" | ").Append(spk.TurnCount.ToString(Inv))
                .Append(" | ").Append(interruptCount.ToString(Inv))
                .Append(" | ").Append(f0)
                .Append(" | ").Append(role)
                .Append(" |\n");
        }

        if (interruptionPairs.Count > 0)
        {
            sb.Append("\nInterruptions by speaker pair (overlap ≥ 0.3 s at turn start): ");
            sb.Append(string.Join(", ", interruptionPairs.Select(p =>
                $"{FormatSpeakerDisplay(p.Interrupter, labelMap)} → {FormatSpeakerDisplay(p.Interrupted, labelMap)} ({p.Count.ToString(Inv)})")));
            sb.Append(".\n");
        }

        sb.Append('\n');
    }

    private static void AppendSummaryTable(StringBuilder sb, AnalysisReport report)
    {
        sb.Append("## Cue Summary\n\n");

        if (report.Cues.Count == 0)
        {
            sb.Append("No behavioral or linguistic cues exceeded the configured thresholds.\n\n");
            return;
        }

        sb.Append("| Category | Lane | Low | Medium | High | Total |\n");
        sb.Append("|----------|------|----:|-------:|-----:|------:|\n");

        int totalLow = 0;
        int totalMed = 0;
        int totalHigh = 0;

        foreach (IGrouping<CueCategory, Cue> group in report.Cues.GroupBy(c => c.Category).OrderBy(g => g.Key))
        {
            int low = group.Count(c => c.Severity == Severity.Low);
            int med = group.Count(c => c.Severity == Severity.Medium);
            int high = group.Count(c => c.Severity == Severity.High);
            int total = low + med + high;

            totalLow += low;
            totalMed += med;
            totalHigh += high;

            sb.Append("| ").Append(group.Key)
                .Append(" | ").Append(CueFusionService.GetLaneName(group.Key))
                .Append(" | ").Append(low.ToString(Inv))
                .Append(" | ").Append(med.ToString(Inv))
                .Append(" | ").Append(high.ToString(Inv))
                .Append(" | ").Append(total.ToString(Inv))
                .Append(" |\n");
        }

        sb.Append("| **Total** | | **").Append(totalLow.ToString(Inv))
            .Append("** | **").Append(totalMed.ToString(Inv))
            .Append("** | **").Append(totalHigh.ToString(Inv))
            .Append("** | **").Append(report.Cues.Count.ToString(Inv))
            .Append("** |\n\n");
    }

    private static void AppendCueList(StringBuilder sb, AnalysisReport report)
    {
        sb.Append("## Cues (Chronological)\n\n");

        if (report.Cues.Count == 0)
        {
            sb.Append("_None._\n\n");
            return;
        }

        Dictionary<string, string?> speakerLabels = report.Diarization?.Speakers
            .ToDictionary(s => s.Id, s => s.Label, StringComparer.Ordinal)
            ?? new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (Cue cue in report.Cues)
        {
            string sev = cue.Severity.ToString().ToLowerInvariant();
            sb.Append("### [").Append(FormatTime(cue.StartSec)).Append('–').Append(FormatTime(cue.EndSec))
                .Append("] ").Append(cue.Category)
                .Append(" (").Append(sev).Append(", conf ").Append(cue.Confidence.ToString("0.00", Inv)).Append(")\n\n");

            sb.Append("**").Append(cue.Title).Append("** (`").Append(cue.Id).Append("`, source: `")
                .Append(cue.Source.ToString().ToLowerInvariant()).Append('`');
            if (!string.IsNullOrWhiteSpace(cue.Speaker))
            {
                sb.Append(", speaker: `").Append(FormatSpeakerDisplay(cue.Speaker, speakerLabels)).Append('`');
            }

            if (cue.RelatedCueIds.Count > 0)
            {
                sb.Append(", related: ").Append(string.Join(", ", cue.RelatedCueIds.Select(id => $"`{id}`")));
            }

            sb.Append(")\n\n");
            sb.Append(cue.Explanation).Append("\n\n");

            foreach (Evidence ev in cue.Evidence)
            {
                if (!string.IsNullOrWhiteSpace(ev.Quote))
                {
                    sb.Append("> \"").Append(ev.Quote).Append('"');
                    if (!string.IsNullOrWhiteSpace(ev.SegmentId))
                    {
                        sb.Append(" (`").Append(ev.SegmentId).Append("`)");
                    }

                    sb.Append("\n\n");
                }

                if (ev.Metrics is { Count: > 0 })
                {
                    string metricsLine = string.Join(", ", ev.Metrics
                        .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Select(kv => $"`{kv.Key}={kv.Value.ToString("0.###", Inv)}`"));
                    sb.Append("- Metrics");
                    if (!string.IsNullOrWhiteSpace(ev.SegmentId))
                    {
                        sb.Append(" (`").Append(ev.SegmentId).Append("`)");
                    }

                    sb.Append(": ").Append(metricsLine).Append("\n");
                }
            }

            if (cue.Evidence.Any(e => e.Metrics is { Count: > 0 }))
            {
                sb.Append('\n');
            }
        }
    }

    private static void AppendContradictions(StringBuilder sb, AnalysisReport report)
    {
        sb.Append("## Contradiction Pairs\n\n");

        List<Cue> contradictions = report.Cues
            .Where(c => c.Category == CueCategory.Contradiction)
            .ToList();

        if (contradictions.Count == 0)
        {
            if (report.Linguistics is null || !report.Linguistics.Completed)
            {
                sb.Append("No contradiction pairs detected (LLM linguistic analysis was not run).\n\n");
            }
            else
            {
                sb.Append("No contradiction pairs detected.\n\n");
            }

            return;
        }

        Dictionary<string, TranscriptSegment> segById = report.Transcript.Segments
            .ToDictionary(s => s.Id, StringComparer.Ordinal);

        foreach (Cue c in contradictions)
        {
            sb.Append("### `").Append(c.Id).Append("` — ").Append(c.Title)
                .Append(" (").Append(c.Severity.ToString().ToLowerInvariant())
                .Append(", conf ").Append(c.Confidence.ToString("0.00", Inv)).Append(")\n\n");
            sb.Append(c.Explanation).Append("\n\n");

            int quoteIndex = 1;
            foreach (Evidence ev in c.Evidence)
            {
                string ts = ev.SegmentId is not null && segById.TryGetValue(ev.SegmentId, out TranscriptSegment? seg)
                    ? $"[{FormatTime(seg.StartSec)}–{FormatTime(seg.EndSec)}]"
                    : $"[{FormatTime(c.StartSec)}–{FormatTime(c.EndSec)}]";
                string segRef = !string.IsNullOrWhiteSpace(ev.SegmentId) ? $" (`{ev.SegmentId}`)" : string.Empty;
                string quote = !string.IsNullOrWhiteSpace(ev.Quote) ? $"\"{ev.Quote}\"" : "_(no verbatim quote)_";
                sb.Append(quoteIndex.ToString(Inv)).Append(". ").Append(ts).Append(segRef).Append(": ").Append(quote).Append('\n');
                quoteIndex++;
            }

            sb.Append('\n');
        }
    }

    private static void AppendTranscript(StringBuilder sb, AnalysisReport report)
    {
        sb.Append("## Full Transcript\n\n");

        if (report.Transcript.Segments.Count == 0)
        {
            sb.Append("_Empty transcript._\n\n");
            return;
        }

        string? subjectSpeaker = report.Diarization is { Enabled: true }
            ? report.Diarization.SubjectSpeaker
            : null;
        Dictionary<string, string?> speakerLabels = report.Diarization?.Speakers
            .ToDictionary(s => s.Id, s => s.Label, StringComparer.Ordinal)
            ?? new Dictionary<string, string?>(StringComparer.Ordinal);

        var cuesBySegment = new Dictionary<string, List<Cue>>(StringComparer.Ordinal);
        foreach (Cue cue in report.Cues)
        {
            var matchedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (Evidence ev in cue.Evidence)
            {
                if (!string.IsNullOrWhiteSpace(ev.SegmentId))
                {
                    matchedIds.Add(ev.SegmentId);
                }
            }

            foreach (string segId in matchedIds)
            {
                if (!cuesBySegment.TryGetValue(segId, out List<Cue>? list))
                {
                    list = [];
                    cuesBySegment[segId] = list;
                }

                list.Add(cue);
            }
        }

        foreach (TranscriptSegment seg in report.Transcript.Segments)
        {
            sb.Append("- `[").Append(FormatTime(seg.StartSec)).Append('–').Append(FormatTime(seg.EndSec)).Append("]` ");

            if (!string.IsNullOrWhiteSpace(seg.Speaker))
            {
                bool isSubject = string.Equals(seg.Speaker, subjectSpeaker, StringComparison.Ordinal);
                speakerLabels.TryGetValue(seg.Speaker, out string? customLabel);

                sb.Append("**").Append(seg.Speaker);
                if (!string.IsNullOrWhiteSpace(customLabel) && isSubject)
                {
                    sb.Append(" (").Append(customLabel).Append(", subject)");
                }
                else if (isSubject)
                {
                    sb.Append(" (subject)");
                }
                else if (!string.IsNullOrWhiteSpace(customLabel))
                {
                    sb.Append(" (").Append(customLabel).Append(')');
                }

                sb.Append(":** ");
            }

            if (seg.Overlap)
            {
                sb.Append("_[overlap]_ ");
            }

            sb.Append(seg.Text);

            if (cuesBySegment.TryGetValue(seg.Id, out List<Cue>? segCues) && segCues.Count > 0)
            {
                string tags = string.Join(", ", segCues.Select(c => $"{c.Id}:{c.Category}"));
                sb.Append(" ⚑ `(").Append(tags).Append(")`");
            }

            sb.Append('\n');
        }

        sb.Append('\n');
    }

    private static void AppendMethodNotes(StringBuilder sb, AnalysisReport report)
    {
        Thresholds t = report.Settings.Thresholds;

        sb.Append("## Method Notes & Limitations\n\n");
        sb.Append("### Configured Thresholds\n\n");
        sb.Append("- **Language Mode:** `").Append(report.Settings.LanguageMode).Append("`\n");
        sb.Append("- **Baseline Window:** ").Append(report.Settings.BaselineSec.ToString("0.0", Inv)).Append(" s\n");
        sb.Append("- **Denoise for ASR:** ").Append(report.Settings.Denoise ? "yes" : "no").Append('\n');
        sb.Append("- **Vocal Pitch |z| ≥** ").Append(t.PitchRobustZ.ToString("0.##", Inv))
            .Append(" · **Vocal Energy |z| ≥** ").Append(t.EnergyRobustZ.ToString("0.##", Inv))
            .Append(" · **Speech Rate |z| ≥** ").Append(t.RateRobustZ.ToString("0.##", Inv)).Append('\n');
        sb.Append("- **Pause:** min ").Append(t.MinPauseSec.ToString("0.##", Inv))
            .Append(" s, factor vs baseline p95 ≥ ").Append(t.PauseVsBaselineFactor.ToString("0.##", Inv)).Append('\n');
        sb.Append("- **Vision:** blink |z| ≥ ").Append(t.BlinkRateRobustZ.ToString("0.##", Inv))
            .Append(", gaze shift ≥ ").Append(t.GazeShiftDeg.ToString("0.##", Inv))
            .Append("°, head motion |z| ≥ ").Append(t.HeadMotionRobustZ.ToString("0.##", Inv)).Append('\n');
        sb.Append("- **Linguistic (LLM):** min confidence ").Append(t.LlmMinConfidence.ToString("0.##", Inv))
            .Append(", max cues/window ").Append(t.LlmMaxCuesPerWindow.ToString(Inv)).Append("\n\n");

        sb.Append("### Limitations\n\n");
        sb.Append("- All cues are statistical or linguistic indicators of stress, hesitation, cognitive load, or inconsistency relative to the speaker's own baseline; they cannot establish intent or truthfulness.\n");
        sb.Append("- Acoustic features are sensitive to microphone distance, background noise, and audio compression; low-SNR or clipped audio reduces confidence or disables energy cues.\n");
        sb.Append("- Automatic speech recognition and speaker diarization errors (especially during overlapping speech) can affect word timestamps, pause detection, and speaker attribution.\n");
        sb.Append("- Whisper tends to drop non-lexical filled pauses (e.g. \"ъъъ\"/\"um\"); filler detection therefore combines a bg/en lexicon with an acoustic fallback (150–600 ms flat-F0 voiced segments without words, confidence 0.4).\n");

        bool hasSrtLimitation = false;
        if (report.Limitations is { Count: > 0 })
        {
            foreach (string limitation in report.Limitations)
            {
                if (string.IsNullOrWhiteSpace(limitation))
                {
                    continue;
                }

                if (string.Equals(limitation, SrtReader.ImportedSrtLimitation, StringComparison.Ordinal))
                {
                    hasSrtLimitation = true;
                }

                sb.Append("- ").Append(limitation).Append('\n');
            }
        }

        if (!hasSrtLimitation && SrtReader.IsSrtImport(report.Transcript))
        {
            sb.Append("- ").Append(SrtReader.ImportedSrtLimitation).Append('\n');
        }
    }

    private static string FormatLanguages(Transcript transcript)
    {
        string share = transcript.LanguageShare.Count > 0
            ? string.Join(", ", transcript.LanguageShare
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key)
                .Select(kv => $"{kv.Key.ToString().ToLowerInvariant()} {(kv.Value * 100.0).ToString("0.0", Inv)}%"))
            : "n/a";
        string cs = transcript.CodeSwitchingDetected ? "yes" : "no";
        return $"`{transcript.DetectedLanguage.ToString().ToLowerInvariant()}` ({share}; code-switching: {cs})";
    }

    private static string FormatModels(AnalysisReport report)
    {
        var parts = new List<string>
        {
            $"ASR: `{report.Transcript.ModelName}`",
        };

        if (report.Diarization is { Enabled: true })
        {
            string speakerUnit = report.Diarization.NumSpeakers == 1 ? "speaker" : "speakers";
            parts.Add($"Diarization: enabled ({report.Diarization.NumSpeakers.ToString(Inv)} {speakerUnit})");
        }
        else
        {
            parts.Add("Diarization: disabled");
        }

        if (report.Vision is not null)
        {
            parts.Add($"Vision: {report.Vision.SampleFps.ToString("0.#", Inv)} fps (coverage {(report.Vision.FaceCoverage * 100.0).ToString("0.0", Inv)}%)");
        }

        if (report.Linguistics is not null)
        {
            parts.Add($"LLM: `{report.Linguistics.Provider}/{report.Linguistics.Model}`");
        }

        return string.Join(" · ", parts);
    }

    private static string FormatDuration(double totalSec)
    {
        TimeSpan ts = TimeSpan.FromSeconds(Math.Max(0.0, totalSec));
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private static string FormatTime(double sec)
    {
        double clamped = Math.Max(0.0, sec);
        int totalTenths = (int)Math.Round(clamped * 10.0, MidpointRounding.AwayFromZero);
        int minutes = totalTenths / 600;
        int remTenths = totalTenths % 600;
        int seconds = remTenths / 10;
        int tenths = remTenths % 10;
        return string.Create(Inv, $"{minutes:00}:{seconds:00}.{tenths:0}");
    }

    private static string FormatSpeakerDisplay(string speakerId, IReadOnlyDictionary<string, string?> labels)
    {
        if (labels.TryGetValue(speakerId, out string? label) && !string.IsNullOrWhiteSpace(label))
        {
            return $"{speakerId} ({label})";
        }

        return speakerId;
    }

    private static string EscapePipe(string text)
    {
        return text.Replace("|", "\\|", StringComparison.Ordinal);
    }
}
