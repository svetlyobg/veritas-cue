using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using FluentAssertions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class SerializationTests
{
    [Fact]
    public void AnalysisReport_RoundTrip_PreservesLiteralCyrillicAndUtf8NoBom()
    {
        AnalysisReport report = CreateSampleReport();

        byte[] utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(report, VeritasJson.Context.AnalysisReport);
        string json = Encoding.UTF8.GetString(utf8Bytes);

        // Must NOT have UTF-8 BOM
        utf8Bytes.Take(3).Should().NotEqual(new byte[] { 0xEF, 0xBB, 0xBF });

        // Must contain literal Cyrillic, never \u0414 escapes
        json.Should().Contain("\"Добър\"");
        json.Should().Contain("Добър ден, благодаря за поканата.");
        json.Should().NotContain("\\u0414");

        // Enums and dictionary keys must be camelCase
        json.Should().Contain("\"youTube\"");
        json.Should().Contain("\"bg\"");
        json.Should().Contain("\"hedging\"");

        AnalysisReport? roundTripped = JsonSerializer.Deserialize(utf8Bytes, VeritasJson.Context.AnalysisReport);
        roundTripped.Should().NotBeNull();
        roundTripped!.SchemaVersion.Should().Be(VeritasJson.SchemaVersion);
        roundTripped.Transcript.Segments.Should().HaveCount(1);
        roundTripped.Transcript.Segments[0].Text.Should().Be("Добър ден, благодаря за поканата.");
        roundTripped.Transcript.Segments[0].Words[0].Text.Should().Be("Добър");
        roundTripped.Cues.Should().HaveCount(1);
        roundTripped.Cues[0].Category.Should().Be(CueCategory.Hedging);
    }

    [Fact]
    public void AnalysisReport_JsonSchema_MatchesCommittedSchema()
    {
        JsonNode schemaNode = JsonSchemaExporter.GetJsonSchemaAsNode(
            VeritasJson.Options,
            typeof(AnalysisReport),
            new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true });

        string generated = schemaNode.ToJsonString(VeritasJson.Options);
        string repoRoot = FindRepoRoot();
        string schemaPath = Path.Combine(repoRoot, "docs", "schemas", "analysis-report.schema.json");

        if (string.Equals(Environment.GetEnvironmentVariable("UPDATE_SCHEMAS"), "1", StringComparison.Ordinal))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(schemaPath)!);
            File.WriteAllText(schemaPath, generated + "\n", VeritasJson.Utf8NoBom);
        }

        File.Exists(schemaPath).Should().BeTrue(
            $"Committed schema file should exist at '{schemaPath}'. Run with UPDATE_SCHEMAS=1 to generate it.");

        string committed = File.ReadAllText(schemaPath, VeritasJson.Utf8NoBom).Replace("\r\n", "\n").TrimEnd();
        string normalizedGenerated = generated.Replace("\r\n", "\n").TrimEnd();
        normalizedGenerated.Should().Be(committed);
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VeritasCue.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root containing VeritasCue.sln.");
    }

    private static AnalysisReport CreateSampleReport()
    {
        var source = new MediaSource(
            SourceKind.YouTube,
            "https://youtu.be/dQw4w9WgXcQ",
            @"C:\temp\source.mkv",
            "Интервю",
            "Канал",
            "dQw4w9WgXcQ",
            new DateTimeOffset(2026, 12, 20, 17, 30, 0, TimeSpan.Zero));

        var probe = new MediaProbe(
            DurationSec: 120.5,
            HasAudio: true,
            HasVideo: true,
            VideoCodec: "h264",
            Width: 1280,
            Height: 720,
            Fps: 30.0,
            AudioCodec: "opus",
            AudioSampleRate: 48000,
            AudioChannels: 2);

        var settings = new AnalysisSettings(
            LanguageMode.AutoCodeSwitch,
            "ggml-large-v3-turbo-q5_0.bin",
            Denoise: false,
            EnableVision: false,
            EnableLlm: true,
            BaselineSec: 30.0,
            SubjectRanges: null,
            Llm: new LlmSettingsSnapshot("ollama", "http://localhost:11434", "gemma3:12b", 0.0, 8192),
            Thresholds: new Thresholds());

        var transcript = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.Bg,
            new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 0.92, [LanguageCode.En] = 0.08 },
            CodeSwitchingDetected: true,
            ModelName: "ggml-large-v3-turbo-q5_0.bin",
            Segments:
            [
                new TranscriptSegment(
                    "s0001",
                    0.0,
                    4.32,
                    "Добър ден, благодаря за поканата.",
                    LanguageCode.Bg,
                    0.96f,
                    0.01f,
                    [
                        new TranscriptWord("s0001w001", "Добър", 0.0, 0.41, 0.97f),
                        new TranscriptWord("s0001w002", "ден", 0.42, 0.80, 0.95f),
                    ]),
            ]);

        var baseline = new BaselineStats(
            WindowStartSec: 2.0,
            WindowEndSec: 32.0,
            SpeechSec: 30.0,
            IsFallback: false,
            F0MedianHz: 140.0,
            F0MadHz: 12.0,
            RmsMedianDb: -20.0,
            RmsMadDb: 2.5,
            SyllablesPerSecMedian: 4.5,
            SyllablesPerSecMad: 0.6,
            PauseP95Sec: 0.8,
            BlinksPerMinute: null,
            HeadMotionStdDeg: null);

        var acoustics = new AcousticAnalysis(
            VeritasJson.SchemaVersion,
            SnrDb: 24.5,
            Quality: [QualityFlag.Ok],
            Baseline: baseline,
            Windows: [],
            Cues: []);

        var cue = new Cue(
            "c0001",
            CueCategory.Hedging,
            CueSource.Llm,
            Severity.Low,
            0.72,
            0.0,
            4.32,
            "Hedging",
            "Multiple qualifiers reduce commitment to the statement.",
            [new Evidence("s0001", "Добър ден", null)],
            []);

        var diarization = new DiarizationResult(
            SchemaVersion: VeritasJson.SchemaVersion,
            Enabled: true,
            NumSpeakers: 2,
            NumSpeakersWasGiven: false,
            SubjectSpeaker: "S2",
            Speakers:
            [
                new SpeakerInfo("S1", "Интервюиращ", 20.0, 4, 185.0),
                new SpeakerInfo("S2", null, 95.0, 6, 140.0),
            ],
            Turns:
            [
                new SpeakerTurn("S1", 0.0, 5.0),
                new SpeakerTurn("S2", 5.5, 25.0),
            ],
            OverlapSec: 0.0,
            Quality: [QualityFlag.Ok]);

        return new AnalysisReport(
            VeritasJson.SchemaVersion,
            "0.1.0",
            new DateTimeOffset(2026, 12, 20, 17, 30, 0, TimeSpan.Zero),
            source,
            probe,
            settings,
            transcript,
            diarization,
            acoustics,
            Vision: null,
            Linguistics: null,
            Cues: [cue],
            Lanes: [new TimelineLane("Linguistic", "#F9C74F", ["c0001"])],
            Quality: [QualityFlag.Ok],
            Disclaimer: VeritasJson.DefaultDisclaimer);
    }
}
