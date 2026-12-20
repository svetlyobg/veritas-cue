using System.CommandLine;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VeritasCue.Acoustics;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Fusion;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Settings;
using VeritasCue.Diarization;
using VeritasCue.Media;
using VeritasCue.Reporting;
using VeritasCue.Transcription;

namespace VeritasCue.Cli;

public static class Program
{
    private const int ExitOk = 0;
    private const int ExitInputError = 1;
    private const int ExitToolMissing = 2;
    private const int ExitStageFailed = 3;
    private const int ExitCancelled = 130;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.Configure<ToolOptions>(builder.Configuration.GetSection(ToolOptions.SectionName));
        builder.Services.Configure<YtDlpOptions>(builder.Configuration.GetSection(YtDlpOptions.SectionName));
        builder.Services.Configure<WhisperOptions>(builder.Configuration.GetSection(WhisperOptions.SectionName));
        builder.Services.Configure<DiarizationOptions>(builder.Configuration.GetSection(DiarizationOptions.SectionName));
        builder.Services.AddSingleton(_ => new JobStore());
        builder.Services.AddVeritasMedia();
        builder.Services.AddVeritasTranscription();
        builder.Services.AddVeritasDiarization();
        builder.Services.AddVeritasAcoustics();
        builder.Services.AddSingleton<CueFusionService>();
        builder.Services.AddVeritasReporting();
        builder.Services.AddSingleton<AnalysisPipeline>();

        using IHost host = builder.Build();

        var rootCommand = new RootCommand("veritas-cue (vcue) — behavioral and linguistic cue analyzer");
        rootCommand.Subcommands.Add(BuildAnalyzeCommand(host.Services));
        rootCommand.Subcommands.Add(BuildDoctorCommand(host.Services));

        return await rootCommand.Parse(args).InvokeAsync().ConfigureAwait(false);
    }

    private static Command BuildAnalyzeCommand(IServiceProvider services)
    {
        var inputArg = new Argument<string>("input")
        {
            Description = "Local media file (.mp4, .mov, .mkv, .webm) or YouTube URL.",
        };
        var langOpt = new Option<string>("--lang")
        {
            Description = "Language mode: auto | bg | en",
            DefaultValueFactory = _ => "auto",
        };
        var noVisionOpt = new Option<bool>("--no-vision")
        {
            Description = "Disable optional facial/vision analysis.",
        };
        var noLlmOpt = new Option<bool>("--no-llm")
        {
            Description = "Disable LLM linguistic analysis.",
        };
        var noDiarizationOpt = new Option<bool>("--no-diarization")
        {
            Description = "Disable speaker diarization (single-subject fallback).",
        };
        var speakersOpt = new Option<int?>("--speakers")
        {
            Description = "Known number of speakers (omit for automatic estimation).",
        };
        var subjectOpt = new Option<string?>("--subject")
        {
            Description = "Override subject speaker ID (e.g. S2).",
        };
        var denoiseOpt = new Option<bool>("--denoise")
        {
            Description = "Also extract a denoised WAV track for transcription.",
        };
        var modelOpt = new Option<string?>("--model")
        {
            Description = "Whisper model filename or path.",
        };
        var outOpt = new Option<string?>("--out")
        {
            Description = "Output directory for exported reports.",
        };
        var formatOpt = new Option<string>("--format")
        {
            Description = "Export formats (comma-separated: json,md).",
            DefaultValueFactory = _ => "json,md",
        };

        var analyzeCmd = new Command("analyze", "Run analysis stages on a video file or YouTube URL.")
        {
            inputArg,
            langOpt,
            noVisionOpt,
            noLlmOpt,
            noDiarizationOpt,
            speakersOpt,
            subjectOpt,
            denoiseOpt,
            modelOpt,
            outOpt,
            formatOpt,
        };

        analyzeCmd.SetAction(async (parseResult, cancellationToken) =>
        {
            string input = parseResult.GetRequiredValue(inputArg);
            string lang = parseResult.GetValue(langOpt) ?? "auto";
            bool noVision = parseResult.GetValue(noVisionOpt);
            bool noLlm = parseResult.GetValue(noLlmOpt);
            bool noDiarization = parseResult.GetValue(noDiarizationOpt);
            int? numSpeakers = parseResult.GetValue(speakersOpt);
            string? subjectSpeaker = parseResult.GetValue(subjectOpt);
            bool denoise = parseResult.GetValue(denoiseOpt);
            string model = parseResult.GetValue(modelOpt) ?? "ggml-large-v3-turbo-q5_0.bin";
            string? outDir = parseResult.GetValue(outOpt);
            string formatArg = parseResult.GetValue(formatOpt) ?? "json,md";

            LanguageMode langMode = lang.ToLowerInvariant() switch
            {
                "auto" => LanguageMode.AutoCodeSwitch,
                "bg" => LanguageMode.Bg,
                "en" => LanguageMode.En,
                _ => throw new MediaInvalidException($"Unsupported --lang value '{lang}'. Use auto, bg, or en."),
            };

            Dictionary<string, IReportExporter> exporterMap = services
                .GetServices<IReportExporter>()
                .ToDictionary(e => e.Format, StringComparer.OrdinalIgnoreCase);

            List<string> requestedFormats = formatArg
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(f => f.TrimStart('.').ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (string fmt in requestedFormats)
            {
                if (!exporterMap.ContainsKey(fmt))
                {
                    Console.Error.WriteLine($"Error: Unsupported --format '{fmt}'. Supported formats: {string.Join(", ", exporterMap.Keys)}.");
                    return ExitInputError;
                }
            }

            string exportDir = Path.GetFullPath(string.IsNullOrWhiteSpace(outDir) ? "exports" : outDir);

            var settings = new AnalysisSettings(
                LanguageMode: langMode,
                WhisperModel: model,
                Denoise: denoise,
                EnableVision: !noVision,
                EnableLlm: !noLlm,
                BaselineSec: 30.0,
                SubjectRanges: null,
                Llm: null,
                Thresholds: new Thresholds(),
                EnableDiarization: !noDiarization,
                NumSpeakers: numSpeakers,
                SubjectSpeaker: subjectSpeaker);

            var pipeline = services.GetRequiredService<AnalysisPipeline>();
            var progress = new Progress<PipelineProgress>(p =>
            {
                int pct = (int)Math.Round(p.StageFraction * 100);
                Console.Error.Write($"\r[{p.StageIndex + 1}/{p.StageCount}] {p.Stage}: {pct,3}% — {p.Message}          ");
            });

            try
            {
                FullPipelineResult result = await pipeline
                    .RunThroughFusionAsync(input, settings, progress, cancellationToken)
                    .ConfigureAwait(false);

                string srtPath = Path.Combine(result.JobDirectory, "transcript.srt");
                await SrtWriter.WriteAsync(result.Transcript, srtPath, cancellationToken).ConfigureAwait(false);

                var exportedPaths = new List<(string Format, string Path)>();
                if (requestedFormats.Count > 0)
                {
                    Directory.CreateDirectory(exportDir);
                    foreach (string fmt in requestedFormats)
                    {
                        IReportExporter exporter = exporterMap[fmt];
                        string fileName = ReportFileNamer.BuildFileName(result.Report, fmt);
                        string exportPath = Path.Combine(exportDir, fileName);
                        await exporter.ExportAsync(result.Report, exportPath, cancellationToken).ConfigureAwait(false);
                        exportedPaths.Add((fmt, exportPath));
                    }
                }

                Console.Error.WriteLine();

                if (result.Probe.DurationSec > 3 * 3600)
                {
                    Console.Error.WriteLine($"Warning: media duration is {TimeSpan.FromSeconds(result.Probe.DurationSec):hh\\:mm\\:ss} (> 3 h); analysis may take a while.");
                }

                int wordCount = result.Transcript.Segments.Sum(s => s.Words.Count);
                BaselineStats bl = result.Acoustics.Baseline;
                Console.WriteLine($"JobId:      {result.JobId}");
                Console.WriteLine($"Source:     {result.Source.LocalPath} ({result.Source.Kind})");
                Console.WriteLine($"Duration:   {result.Probe.DurationSec:0.###} s");
                Console.WriteLine($"Video:      {(result.Probe.HasVideo ? $"{result.Probe.VideoCodec} {result.Probe.Width}x{result.Probe.Height} @ {result.Probe.Fps:0.##} fps" : "none")}");
                Console.WriteLine($"Audio:      {result.Probe.AudioCodec} {result.Probe.AudioSampleRate} Hz, {result.Probe.AudioChannels} ch");
                Console.WriteLine($"WAV:        {result.Audio.RawWavPath}");
                if (!string.IsNullOrWhiteSpace(result.Audio.DenoisedWavPath))
                {
                    Console.WriteLine($"Denoised:   {result.Audio.DenoisedWavPath}");
                }
                Console.WriteLine($"Language:   {result.Transcript.DetectedLanguage} (code-switching: {result.Transcript.CodeSwitchingDetected})");
                Console.WriteLine($"Transcript: {result.Transcript.Segments.Count} segments, {wordCount} words");
                Console.WriteLine($"Acoustics:  SNR {result.Acoustics.SnrDb:0.0} dB, quality=[{string.Join(", ", result.Acoustics.Quality)}], cues={result.Acoustics.Cues.Count}");
                Console.WriteLine($"Baseline:   [{bl.WindowStartSec:0.0}-{bl.WindowEndSec:0.0}s] speech={bl.SpeechSec:0.0}s fallback={bl.IsFallback} F0={bl.F0MedianHz:0.0}±{bl.F0MadHz:0.0} Hz RMS={bl.RmsMedianDb:0.0}±{bl.RmsMadDb:0.0} dB rate={bl.SyllablesPerSecMedian:0.00} syl/s pauseP95={bl.PauseP95Sec:0.00}s");
                Console.WriteLine($"JSON:       {result.TranscriptJsonPath}");
                if (!string.IsNullOrWhiteSpace(result.SpeakersJsonPath))
                {
                    Console.WriteLine($"Speakers:   {result.SpeakersJsonPath}");
                }
                Console.WriteLine($"Acoustics:  {result.AcousticsJsonPath}");
                Console.WriteLine($"Report:     {result.ReportJsonPath}");
                Console.WriteLine($"SRT:        {srtPath}");
                foreach (var (fmt, path) in exportedPaths)
                {
                    Console.WriteLine($"Export ({fmt}): {path}");
                }

                PrintSpeakerTable(result.Diarization);
                PrintCueTable(result.Report.Cues);

                return ExitOk;
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine("Cancelled.");
                return ExitCancelled;
            }
            catch (ToolNotFoundException ex)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Error: {ex.UserMessage}");
                return ExitToolMissing;
            }
            catch (ModelNotFoundException ex)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Error: {ex.UserMessage}");
                return ExitToolMissing;
            }
            catch (VeritasCueException ex) when (ex is MediaInvalidException or NoAudioStreamException)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Error: {ex.UserMessage}");
                return ExitInputError;
            }
            catch (VeritasCueException ex)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Error: {ex.UserMessage}");
                if (!string.IsNullOrWhiteSpace(ex.TechnicalDetail))
                {
                    Console.Error.WriteLine(ex.TechnicalDetail);
                }
                return ExitStageFailed;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine($"Unexpected error: {ex.Message}");
                return ExitStageFailed;
            }
        });

        return analyzeCmd;
    }

    private static void PrintSpeakerTable(DiarizationResult? diarization)
    {
        if (diarization is null)
        {
            return;
        }

        Console.WriteLine();
        if (!diarization.Enabled)
        {
            Console.WriteLine($"Speakers: diarization disabled/unavailable ({string.Join(", ", diarization.Quality)}).");
            return;
        }

        if (diarization.Speakers.Count == 0)
        {
            Console.WriteLine("Speakers: none detected.");
            return;
        }

        double totalSpeech = diarization.Speakers.Sum(s => s.TotalSpeechSec);
        Console.WriteLine($"Speakers ({diarization.NumSpeakers} detected, overlap={diarization.OverlapSec:0.0}s, subject={diarization.SubjectSpeaker}):");
        Console.WriteLine("ID    Speech %   Speech(s)  Turns  F0 Median   Role");
        Console.WriteLine("----  ---------  ---------  -----  ----------  -------");
        foreach (SpeakerInfo s in diarization.Speakers)
        {
            double pct = totalSpeech > 0 ? (s.TotalSpeechSec / totalSpeech) * 100.0 : 0.0;
            string f0 = s.F0MedianHz.HasValue ? $"{s.F0MedianHz.Value:0.0} Hz" : "n/a";
            string role = string.Equals(s.Id, diarization.SubjectSpeaker, StringComparison.Ordinal) ? "SUBJECT" : "";
            Console.WriteLine($"{s.Id,-4}  {pct,7:0.0}%  {s.TotalSpeechSec,9:0.0}  {s.TurnCount,5}  {f0,-10}  {role}");
        }
    }

    private static void PrintCueTable(IReadOnlyList<Cue> cues)
    {
        Console.WriteLine();
        if (cues.Count == 0)
        {
            Console.WriteLine("Cues: none detected.");
            return;
        }

        Console.WriteLine("ID      Time            Category      Sev     Conf  Title");
        Console.WriteLine("------  --------------  ------------  ------  ----  ----------------------------------------");
        foreach (Cue c in cues)
        {
            string range = $"{c.StartSec,6:0.0}-{c.EndSec,-6:0.0}s";
            Console.WriteLine($"{c.Id,-6}  {range,-14}  {c.Category,-12}  {c.Severity,-6}  {c.Confidence:0.00}  {c.Title}");
        }
    }

    private static Command BuildDoctorCommand(IServiceProvider services)
    {
        var doctorCmd = new Command("doctor", "Check external tools, AI models, and local Ollama availability.");

        doctorCmd.SetAction(async (_, cancellationToken) =>
        {
            var locator = services.GetRequiredService<IToolLocator>();
            bool missingRequired = false;

            Console.WriteLine("veritas-cue doctor");
            Console.WriteLine("------------------");

            CheckTool(locator, "ffmpeg", required: true, ref missingRequired);
            CheckTool(locator, "ffprobe", required: true, ref missingRequired);
            CheckTool(locator, "yt-dlp", required: false, ref missingRequired);
            CheckTool(locator, "deno", required: false, ref missingRequired);

            CheckModel(locator, Path.Combine("whisper", "ggml-large-v3-turbo-q5_0.bin"), "whisper (default)", required: true, ref missingRequired);
            CheckModel(locator, Path.Combine("diarization", "pyannote-segmentation-3-0.onnx"), "diarize (pyannote)", required: false, ref missingRequired);
            CheckModel(locator, Path.Combine("diarization", "wespeaker_en_voxceleb_resnet34.onnx"), "diarize (wespeaker)", required: false, ref missingRequired);
            CheckModel(locator, Path.Combine("vision", "face_detection_yunet_2023mar.onnx"), "vision (YuNet)", required: false, ref missingRequired);
            CheckModel(locator, Path.Combine("vision", "lbfmodel.yaml"), "vision (LBF)", required: false, ref missingRequired);

            await CheckOllamaAsync(cancellationToken).ConfigureAwait(false);

            return missingRequired ? ExitToolMissing : ExitOk;
        });

        return doctorCmd;
    }

    private static void CheckTool(IToolLocator locator, string name, bool required, ref bool missingRequired)
    {
        string? path = locator.TryFindTool(name);
        if (path is not null)
        {
            Console.WriteLine($"  [OK]      {name,-20} {path}");
        }
        else
        {
            string tag = required ? "[MISSING]" : "[WARN]   ";
            Console.WriteLine($"  {tag} {name,-20} not found (run ./setup.ps1)");
            if (required)
            {
                missingRequired = true;
            }
        }
    }

    private static void CheckModel(IToolLocator locator, string relativePath, string label, bool required, ref bool missingRequired)
    {
        string? path = locator.TryFindModel(relativePath);
        if (path is not null)
        {
            double mb = new FileInfo(path).Length / (1024.0 * 1024.0);
            Console.WriteLine($"  [OK]      {label,-20} {path} ({mb:0.0} MB)");
        }
        else
        {
            string tag = required ? "[MISSING]" : "[WARN]   ";
            Console.WriteLine($"  {tag} {label,-20} not found (run ./setup.ps1)");
            if (required)
            {
                missingRequired = true;
            }
        }
    }

    private static async Task CheckOllamaAsync(CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            using HttpResponseMessage resp = await http.GetAsync("http://localhost:11434/api/tags", cancellationToken)
                .ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                Console.WriteLine("  [OK]      ollama               http://localhost:11434 reachable");
            }
            else
            {
                Console.WriteLine($"  [WARN]    ollama               HTTP {(int)resp.StatusCode} at http://localhost:11434");
            }
        }
        catch
        {
            Console.WriteLine("  [WARN]    ollama               not reachable at http://localhost:11434 (optional)");
        }
    }
}
