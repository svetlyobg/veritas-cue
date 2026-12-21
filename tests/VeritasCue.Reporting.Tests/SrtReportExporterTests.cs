using FluentAssertions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using VeritasCue.Reporting;
using Xunit;

namespace VeritasCue.Reporting.Tests;

public sealed class SrtReportExporterTests
{
    private static AnalysisReport BuildSampleReport()
    {
        var source = new MediaSource(SourceKind.LocalFile, "sample.mp4", "sample.mp4", "Sample", null, null, DateTimeOffset.UtcNow);
        var probe = new MediaProbe(12.0, true, true, "h264", 1280, 720, 30, "aac", 16000, 1);
        var settings = new AnalysisSettings(LanguageMode.Bg, "test", false, false, false, 30.0, null, null, new Thresholds());
        var transcript = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.Bg,
            new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 1.0 },
            false,
            "test",
            [
                new TranscriptSegment("s0001", 0.5, 2.25, "Добър ден.", LanguageCode.Bg, 0.9f, 0.01f, [], "S1"),
                new TranscriptSegment("s0002", 3.0, 5.5, "Здравейте, готов съм.", LanguageCode.Bg, 0.9f, 0.01f, [], "S2"),
            ]);
        var diar = new DiarizationResult(
            VeritasJson.SchemaVersion,
            true,
            2,
            false,
            "S2",
            [new SpeakerInfo("S1", "Иван", 2.0, 1, 120), new SpeakerInfo("S2", null, 3.0, 1, 150)],
            [new SpeakerTurn("S1", 0.5, 2.25), new SpeakerTurn("S2", 3.0, 5.5)],
            0.0,
            [QualityFlag.Ok]);
        var bl = new BaselineStats(0, 12, 5, false, 140, 10, -20, 2, 4, 0.5, 0.5, null, null);
        var ac = new AcousticAnalysis(VeritasJson.SchemaVersion, 20, [QualityFlag.Ok], bl, [], []);

        return new AnalysisReport(
            VeritasJson.SchemaVersion, "0.1.0", DateTimeOffset.UtcNow, source, probe, settings, transcript, diar, ac, null, null, [], [], [QualityFlag.Ok], VeritasJson.DefaultDisclaimer);
    }

    [Fact]
    public void BuildSrt_PrefixesSpeakerLabelsAndRespectsSpeakerFilter()
    {
        AnalysisReport report = BuildSampleReport();

        string full = SrtReportExporter.BuildSrt(report);
        full.Should().Contain("1\n00:00:00,500 --> 00:00:02,250\nИван: Добър ден.\n");
        full.Should().Contain("2\n00:00:03,000 --> 00:00:05,500\nS2: Здравейте, готов съм.\n");

        string filtered = SrtReportExporter.BuildSrt(report, new HashSet<string>(StringComparer.Ordinal) { "S1" });
        filtered.Should().Contain("1\n00:00:00,500 --> 00:00:02,250\nИван: Добър ден.\n");
        filtered.Should().NotContain("Здравейте");
    }
}
