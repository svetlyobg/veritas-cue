using System.Text;
using System.Text.Json;
using FluentAssertions;
using VeritasCue.Core.Fusion;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using VeritasCue.Core.Text;
using Xunit;

namespace VeritasCue.Reporting.Tests;

public sealed class ReportExportersTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 20, 17, 30, 0, TimeSpan.Zero);

    [Fact]
    public void ReportFileNamer_SanitizesInvalidChars_PreservesCyrillic_AndFormatsTimestamp()
    {
        AnalysisReport bgReport = BuildBulgarianFixture();

        string mdName = ReportFileNamer.BuildFileName(bgReport, "md");
        string jsonName = ReportFileNamer.BuildFileName(bgReport, ".JSON");

        mdName.Should().Be("Интервю_част_1_20261220-1730.md");
        jsonName.Should().Be("Интервю_част_1_20261220-1730.json");
    }

    [Fact]
    public void ReportFileNamer_SanitizeTitle_StripsWindowsReservedChars()
    {
        string cleaned = ReportFileNamer.SanitizeTitle("Test: A/B\\C*D?\"E<F>G|H");
        cleaned.Should().Be("Test_ABCDEFGH");
    }

    [Fact]
    public async Task JsonReportExporter_WritesUtf8NoBomWithLiteralCyrillic_AndRoundTrips()
    {
        AnalysisReport report = BuildBulgarianFixture();
        var exporter = new JsonReportExporter();
        string tempPath = Path.Combine(Path.GetTempPath(), $"vcue-test-{Guid.NewGuid():N}.json");

        try
        {
            await exporter.ExportAsync(report, tempPath);

            byte[] bytes = await File.ReadAllBytesAsync(tempPath);
            bytes.Take(3).Should().NotEqual(new byte[] { 0xEF, 0xBB, 0xBF }, "JSON must be UTF-8 without BOM");

            string rawJson = Encoding.UTF8.GetString(bytes);
            rawJson.Should().Contain("Добър ден, благодаря за поканата.", "Cyrillic must be written literally");
            rawJson.Should().NotContain("\\u0414", "Cyrillic must not be Unicode-escaped");

            AnalysisReport? roundTripped = JsonSerializer.Deserialize(rawJson, VeritasJson.Context.AnalysisReport);
            roundTripped.Should().NotBeNull();
            roundTripped!.Cues.Should().HaveSameCount(report.Cues);
            roundTripped.Diarization!.SubjectSpeaker.Should().Be("S2");
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public async Task MarkdownReportExporter_BulgarianFixture_MatchesGoldenFile()
    {
        AnalysisReport report = BuildBulgarianFixture();
        var exporter = new MarkdownReportExporter();

        string rendered = exporter.Render(report);
        await AssertMatchesGoldenAsync("bg-report.golden.md", rendered);

        string tempPath = Path.Combine(Path.GetTempPath(), $"vcue-test-{Guid.NewGuid():N}.md");
        try
        {
            await exporter.ExportAsync(report, tempPath);
            byte[] bytes = await File.ReadAllBytesAsync(tempPath);
            bytes.Take(3).Should().NotEqual(new byte[] { 0xEF, 0xBB, 0xBF }, "Markdown must be UTF-8 without BOM");
            Encoding.UTF8.GetString(bytes).Should().Be(rendered);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public async Task MarkdownReportExporter_EnglishFixture_MatchesGoldenFile()
    {
        AnalysisReport report = BuildEnglishFixture();
        var exporter = new MarkdownReportExporter();

        string rendered = exporter.Render(report);
        await AssertMatchesGoldenAsync("en-report.golden.md", rendered);
    }

    [Fact]
    public void MarkdownReportExporter_UnderBgCulture_UsesDotDecimals_AndPluralizesSingleSpeaker()
    {
        System.Globalization.CultureInfo originalCulture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo originalUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            var bgCulture = new System.Globalization.CultureInfo("bg-BG");
            System.Globalization.CultureInfo.CurrentCulture = bgCulture;
            System.Globalization.CultureInfo.CurrentUICulture = bgCulture;

            AnalysisReport baseReport = BuildBulgarianFixture();
            DiarizationResult singleSpeaker = baseReport.Diarization! with
            {
                NumSpeakers = 1,
                SubjectSpeaker = "S1",
                Speakers = [new SpeakerInfo("S1", null, 82.5, 5, 145.3)],
            };
            AnalysisReport report = baseReport with { Diarization = singleSpeaker };

            var exporter = new MarkdownReportExporter();
            string rendered = exporter.Render(report);

            rendered.Should().Contain("Diarization: enabled (1 speaker)");
            rendered.Should().NotContain("1 speakers");
            rendered.Should().Contain("Estimated SNR:** 21.4 dB");
            rendered.Should().Contain("162.8 ± 11.2 Hz");
            rendered.Should().Contain("145.3 Hz");
            rendered.Should().NotContain("21,4 dB");
            rendered.Should().NotContain("145,3 Hz");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = originalCulture;
            System.Globalization.CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void MarkdownReportExporter_ShowsInterruptionCountsAndLabelsInSpeakersTable()
    {
        AnalysisReport baseReport = BuildEnglishFixture();
        DiarizationResult dia = baseReport.Diarization! with
        {
            Turns =
            [
                new SpeakerTurn("S1", 0.0, 5.0),
                new SpeakerTurn("S2", 4.4, 8.0), // S2 interrupts S1 (0.6 s overlap)
                new SpeakerTurn("S1", 7.5, 11.0), // S1 interrupts S2 (0.5 s overlap)
            ],
        };
        AnalysisReport report = baseReport with { Diarization = dia };

        var exporter = new MarkdownReportExporter();
        string rendered = exporter.Render(report);

        rendered.Should().Contain("| Speaker | Label | Speech % | Turns | Interruptions | F0 Median | Role |");
        rendered.Should().Contain("Interruptions by speaker pair (overlap ≥ 0.3 s at turn start):");
        rendered.Should().Contain("S1 (Lead) → S2 (Host) (1)");
        rendered.Should().Contain("S2 (Host) → S1 (Lead) (1)");
    }

    [Fact]
    public void FilteredTranscriptExporter_RendersOnlyFilteredSegmentsWithLabelsAndDisclaimer()
    {
        AnalysisReport report = BuildEnglishFixture();
        List<TranscriptSegment> onlyS1 = report.Transcript.Segments
            .Where(s => s.Speaker == "S1")
            .ToList();

        string md = FilteredTranscriptExporter.Render(report, onlyS1, "Speakers: S1 (Lead) · Cues: All segments");

        md.Should().Contain("# Filtered Transcript: Quarterly Review Q&A");
        md.Should().Contain("- **Segments:** 2 / 3");
        md.Should().Contain(report.Disclaimer);
        md.Should().Contain("**S1 (Lead, subject):**");
        md.Should().NotContain("**S2 (Host):**");
    }

    [Fact]
    public async Task SrtImportReport_IncludesLimitationInJsonAndMarkdown()
    {
        string srt = """
            1
            00:00:01,000 --> 00:00:04,000
            Добър ден, благодаря за поканата.

            2
            00:00:06,000 --> 00:00:09,000
            Здравейте, радвам се да участвам.
            """;

        Transcript srtTranscript = SrtReader.Parse(srt, LanguageMode.Bg);
        AnalysisReport baseReport = BuildBulgarianFixture();

        var fusion = new CueFusionService();
        AnalysisReport report = fusion.Fuse(
            baseReport.Source,
            baseReport.Probe,
            baseReport.Settings with { ImportedSrtPath = "synthetic.srt" },
            srtTranscript,
            baseReport.Diarization,
            baseReport.Acoustics,
            createdUtc: FixedUtc,
            appVersion: "0.1.0");

        report.Limitations.Should().NotBeNull();
        report.Limitations.Should().Contain(SrtReader.ImportedSrtLimitation);

        string md = new MarkdownReportExporter().Render(report);
        md.Should().Contain(SrtReader.ImportedSrtLimitation);

        string tempPath = Path.Combine(Path.GetTempPath(), $"vcue-srt-test-{Guid.NewGuid():N}.json");
        try
        {
            await new JsonReportExporter().ExportAsync(report, tempPath);
            string json = await File.ReadAllTextAsync(tempPath, Encoding.UTF8);
            json.Should().Contain("\"limitations\"");
            json.Should().Contain(SrtReader.ImportedSrtLimitation);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static async Task AssertMatchesGoldenAsync(string fileName, string actual)
    {
        string goldenPath = Path.Combine(AppContext.BaseDirectory, "Golden", fileName);
        if (string.Equals(Environment.GetEnvironmentVariable("UPDATE_GOLDENS"), "1", StringComparison.Ordinal))
        {
            string? repoGoldenPath = TryResolveSourceGoldenPath(fileName);
            if (repoGoldenPath is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(repoGoldenPath)!);
                await File.WriteAllTextAsync(repoGoldenPath, actual, VeritasJson.Utf8NoBom);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(goldenPath)!);
            await File.WriteAllTextAsync(goldenPath, actual, VeritasJson.Utf8NoBom);
            return;
        }

        File.Exists(goldenPath).Should().BeTrue($"golden file '{goldenPath}' must exist");
        string expected = (await File.ReadAllTextAsync(goldenPath, Encoding.UTF8))
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        actual.Replace("\r\n", "\n", StringComparison.Ordinal).Should().Be(expected);
    }

    private static string? TryResolveSourceGoldenPath(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "tests", "VeritasCue.Reporting.Tests", "Golden", fileName);
            if (Directory.Exists(Path.Combine(dir.FullName, "tests", "VeritasCue.Reporting.Tests")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static AnalysisReport BuildBulgarianFixture()
    {
        var source = new MediaSource(
            SourceKind.LocalFile,
            "samples/synthetic_bg.mp4",
            "samples/synthetic_bg.mp4",
            "Интервю: част 1?",
            null,
            null,
            FixedUtc);
        var probe = new MediaProbe(95.4, true, true, "h264", 1920, 1080, 25.0, "aac", 48000, 2);
        var settings = new AnalysisSettings(
            LanguageMode.AutoCodeSwitch,
            "ggml-large-v3-turbo-q5_0.bin",
            Denoise: false,
            EnableVision: false,
            EnableLlm: false,
            BaselineSec: 30.0,
            SubjectRanges: null,
            Llm: null,
            Thresholds: new Thresholds(),
            EnableDiarization: true,
            NumSpeakers: null,
            DiarizationThreshold: 0.7,
            SubjectSpeaker: null);

        var transcript = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.Bg,
            new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 0.94, [LanguageCode.En] = 0.06 },
            CodeSwitchingDetected: true,
            ModelName: "ggml-large-v3-turbo-q5_0.bin",
            Segments:
            [
                new TranscriptSegment("s0001", 0.0, 3.8, "Добър ден, благодаря за поканата.", LanguageCode.Bg, 0.96f, 0.01f, [], "S1", false),
                new TranscriptSegment("s0002", 4.1, 9.2, "Здравейте, радвам се да участвам в разговора.", LanguageCode.Bg, 0.95f, 0.01f, [], "S2", false),
                new TranscriptSegment("s0003", 12.0, 15.1, "Кога точно беше подписан договорът?", LanguageCode.Bg, 0.94f, 0.02f, [], "S1", false),
                new TranscriptSegment("s0004", 17.0, 22.4, "Доколкото си спомням, около вторник следобед.", LanguageCode.Bg, 0.91f, 0.02f, [], "S2", false),
            ]);

        var diarization = new DiarizationResult(
            VeritasJson.SchemaVersion,
            Enabled: true,
            NumSpeakers: 2,
            NumSpeakersWasGiven: false,
            SubjectSpeaker: "S2",
            Speakers:
            [
                new SpeakerInfo("S1", "Интервюиращ", 24.5, 4, 118.4),
                new SpeakerInfo("S2", null, 58.0, 5, 162.8),
            ],
            Turns:
            [
                new SpeakerTurn("S1", 0.0, 3.8),
                new SpeakerTurn("S2", 4.1, 9.2),
                new SpeakerTurn("S1", 12.0, 15.1),
                new SpeakerTurn("S2", 17.0, 22.4),
            ],
            OverlapSec: 0.6,
            Quality: [QualityFlag.Ok]);

        var baseline = new BaselineStats(0.0, 30.0, 22.5, IsFallback: false, 162.8, 11.2, -19.4, 2.8, 4.15, 0.42, 0.68, null, null);
        var acoustics = new AcousticAnalysis(
            VeritasJson.SchemaVersion,
            SnrDb: 21.4,
            Quality: [QualityFlag.Ok],
            Baseline: baseline,
            Windows: [],
            Cues:
            [
                new Cue(
                    "raw1",
                    CueCategory.ResponseLatency,
                    CueSource.Acoustic,
                    Severity.Medium,
                    0.82,
                    15.1,
                    17.0,
                    "Delayed response after question",
                    "1.9 s latency after S1 question; baseline median is 0.6 s.",
                    [new Evidence("s0004", "Доколкото си спомням, около вторник следобед.", new Dictionary<string, double> { ["latencySec"] = 1.9, ["thresholdSec"] = 1.0 })],
                    [],
                    "S2"),
                new Cue(
                    "raw2",
                    CueCategory.VocalPitch,
                    CueSource.Acoustic,
                    Severity.Low,
                    0.79,
                    17.2,
                    20.4,
                    "Elevated vocal pitch",
                    "Median F0 rose to 218.5 Hz vs baseline 162.8 Hz (robust z = +3.6).",
                    [new Evidence("s0004", null, new Dictionary<string, double> { ["observed"] = 218.5, ["baselineMedian"] = 162.8, ["robustZ"] = 3.6 })],
                    [],
                    "S2"),
            ]);

        var fusion = new CueFusionService();
        return fusion.Fuse(source, probe, settings, transcript, diarization, acoustics, createdUtc: FixedUtc, appVersion: "0.1.0");
    }

    private static AnalysisReport BuildEnglishFixture()
    {
        var source = new MediaSource(
            SourceKind.YouTube,
            "https://youtu.be/synthetic123",
            "source.webm",
            "Quarterly Review Q&A",
            "Synthetic Channel",
            "synthetic123",
            FixedUtc);
        var probe = new MediaProbe(185.0, true, true, "vp9", 1280, 720, 30.0, "opus", 48000, 2);
        var settings = new AnalysisSettings(
            LanguageMode.En,
            "ggml-large-v3-turbo-q5_0.bin",
            Denoise: true,
            EnableVision: false,
            EnableLlm: true,
            BaselineSec: 30.0,
            SubjectRanges: null,
            Llm: new LlmSettingsSnapshot("ollama", "http://localhost:11434", "qwen2.5:7b-instruct", 0.0, 8192),
            Thresholds: new Thresholds(),
            EnableDiarization: true,
            NumSpeakers: 2,
            DiarizationThreshold: 0.7,
            SubjectSpeaker: "S1");

        var transcript = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.En,
            new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 },
            CodeSwitchingDetected: false,
            ModelName: "ggml-large-v3-turbo-q5_0.bin",
            Segments:
            [
                new TranscriptSegment("s0001", 2.0, 6.5, "We shipped the release on Monday morning with zero blockers.", LanguageCode.En, 0.97f, 0.01f, [], "S1", false),
                new TranscriptSegment("s0002", 40.0, 44.5, "Did any migration scripts fail during rollout?", LanguageCode.En, 0.95f, 0.01f, [], "S2", false),
                new TranscriptSegment("s0003", 45.8, 51.0, "As far as I recall, we had to postpone the launch until Wednesday.", LanguageCode.En, 0.93f, 0.02f, [], "S1", true),
            ]);

        var diarization = new DiarizationResult(
            VeritasJson.SchemaVersion,
            Enabled: true,
            NumSpeakers: 2,
            NumSpeakersWasGiven: true,
            SubjectSpeaker: "S1",
            Speakers:
            [
                new SpeakerInfo("S1", "Lead", 62.0, 6, 134.2),
                new SpeakerInfo("S2", "Host", 59.5, 6, 198.0),
            ],
            Turns:
            [
                new SpeakerTurn("S1", 2.0, 6.5),
                new SpeakerTurn("S2", 40.0, 44.5),
                new SpeakerTurn("S1", 45.8, 51.0),
            ],
            OverlapSec: 2.1,
            Quality: [QualityFlag.SubjectUncertain]);

        var baseline = new BaselineStats(0.0, 185.0, 62.0, IsFallback: true, 134.2, 9.5, -21.0, 3.1, 3.80, 0.35, 0.75, null, null);
        var acoustics = new AcousticAnalysis(
            VeritasJson.SchemaVersion,
            SnrDb: 11.2,
            Quality: [QualityFlag.LowSnr, QualityFlag.ShortBaseline],
            Baseline: baseline,
            Windows: [],
            Cues:
            [
                new Cue(
                    "a1",
                    CueCategory.Pause,
                    CueSource.Acoustic,
                    Severity.Low,
                    0.55,
                    44.5,
                    45.8,
                    "Unusually long pause",
                    "1.3 s pause before answer; baseline p95 is 0.75 s.",
                    [new Evidence("s0003", null, new Dictionary<string, double> { ["pauseSec"] = 1.3, ["baselineP95"] = 0.75 })],
                    [],
                    "S1"),
            ]);

        var linguistics = new LinguisticAnalysis(
            VeritasJson.SchemaVersion,
            Provider: "ollama",
            Model: "qwen2.5:7b-instruct",
            Completed: true,
            Quality: [QualityFlag.Ok],
            Claims:
            [
                new Claim("k0001", "s0001", "We shipped the release on Monday morning.", "release", "Monday morning", null, []),
                new Claim("k0002", "s0003", "We had to postpone the launch until Wednesday.", "launch", "Wednesday", null, []),
            ],
            Cues:
            [
                new Cue(
                    "l1",
                    CueCategory.Hedging,
                    CueSource.Llm,
                    Severity.Low,
                    0.74,
                    45.8,
                    51.0,
                    "Hedging qualifier",
                    "The phrase 'As far as I recall' qualifies certainty about the timeline.",
                    [new Evidence("s0003", "As far as I recall, we had to postpone the launch until Wednesday.", null)],
                    [],
                    "S1"),
                new Cue(
                    "l2",
                    CueCategory.Contradiction,
                    CueSource.Llm,
                    Severity.High,
                    0.86,
                    45.8,
                    51.0,
                    "Temporal inconsistency on release date",
                    "First stated the release shipped on Monday morning, later stated the launch was postponed until Wednesday.",
                    [
                        new Evidence("s0001", "We shipped the release on Monday morning with zero blockers.", null),
                        new Evidence("s0003", "As far as I recall, we had to postpone the launch until Wednesday.", null),
                    ],
                    [],
                    "S1"),
            ]);

        var fusion = new CueFusionService();
        return fusion.Fuse(source, probe, settings, transcript, diarization, acoustics, vision: null, linguistics: linguistics, createdUtc: FixedUtc, appVersion: "0.1.0");
    }
}
