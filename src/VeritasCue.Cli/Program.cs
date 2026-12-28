using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using VeritasCue.Acoustics;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Common;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Fusion;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Serialization;
using VeritasCue.Core.Settings;
using VeritasCue.Diarization;
using VeritasCue.Llm;
using VeritasCue.Media;
using VeritasCue.Reporting;
using VeritasCue.Transcription;
using VeritasCue.Vision;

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
        builder.Services.Configure<VisionOptions>(builder.Configuration.GetSection(VisionOptions.SectionName));
        builder.Services.Configure<LlmOptions>(builder.Configuration.GetSection(LlmOptions.SectionName));
        builder.Services.AddSingleton(_ => new JobStore());
        builder.Services.AddVeritasMedia();
        builder.Services.AddVeritasTranscription();
        builder.Services.AddVeritasDiarization();
        builder.Services.AddVeritasAcoustics();
        builder.Services.AddVeritasVision();
        builder.Services.AddVeritasLlm();
        builder.Services.AddSingleton<CueFusionService>();
        builder.Services.AddVeritasReporting();
        builder.Services.AddSingleton<AnalysisPipeline>();

        using IHost host = builder.Build();

        var rootCommand = new RootCommand("veritas-cue (vcue) — behavioral and linguistic cue analyzer");
        rootCommand.Subcommands.Add(BuildAnalyzeCommand(host.Services));
        rootCommand.Subcommands.Add(BuildDoctorCommand(host.Services));
        rootCommand.Subcommands.Add(BuildEvalCommand(host.Services));
        rootCommand.Subcommands.Add(BuildVisionBenchCommand(host.Services));
        rootCommand.Subcommands.Add(BuildTranscribeBenchCommand(host.Services));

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
        var srtOpt = new Option<string?>("--srt")
        {
            Description = "Optional .srt subtitle file to import instead of running Whisper.",
        };
        var outOpt = new Option<string?>("--out")
        {
            Description = "Output directory for exported reports.",
        };
        var formatOpt = new Option<string>("--format")
        {
            Description = "Export formats (comma-separated: json,md,srt).",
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
            srtOpt,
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
            string? srtPathInput = parseResult.GetValue(srtOpt);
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

            var llmOptions = services.GetRequiredService<IOptions<LlmOptions>>().Value;
            var settings = new AnalysisSettings(
                LanguageMode: langMode,
                WhisperModel: model,
                Denoise: denoise,
                EnableVision: !noVision,
                EnableLlm: !noLlm,
                BaselineSec: 30.0,
                SubjectRanges: null,
                Llm: noLlm ? null : llmOptions.ToSnapshot(),
                Thresholds: new Thresholds(),
                EnableDiarization: !noDiarization,
                NumSpeakers: numSpeakers,
                SubjectSpeaker: subjectSpeaker,
                ImportedSrtPath: string.IsNullOrWhiteSpace(srtPathInput) ? null : Path.GetFullPath(srtPathInput));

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
                if (result.Linguistics is not null)
                {
                    Console.WriteLine($"Linguistics: model={result.Linguistics.Model}, completed={result.Linguistics.Completed}, quality=[{string.Join(", ", result.Linguistics.Quality)}], claims={result.Linguistics.Claims.Count}, cues={result.Linguistics.Cues.Count}");
                    if (services.GetService<ILinguisticAnalyzer>() is LinguisticAnalyzer lingImpl)
                    {
                        Console.WriteLine($"Validator drops: {lingImpl.LastDropStats}");
                    }
                }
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

    private sealed record ExpectedEvalCue(string Category, IReadOnlyList<string> SegmentIds);
    private sealed record ExpectedEvalFile(string Language, string? SubjectSpeaker, IReadOnlyList<ExpectedEvalCue> Cues);

    private static Command BuildEvalCommand(IServiceProvider services)
    {
        var fixturesOpt = new Option<string>("--fixtures")
        {
            Description = "Directory containing *.transcript.json and *.expected.json evaluation fixtures.",
            DefaultValueFactory = _ => Path.Combine("tests", "fixtures", "eval"),
        };
        var modelOpt = new Option<string?>("--model")
        {
            Description = "Ollama model name to evaluate (e.g. qwen3.5:9b, qwen3:8b, qwen3.5:4b).",
        };
        var endpointOpt = new Option<string>("--endpoint")
        {
            Description = "Ollama base URL.",
            DefaultValueFactory = _ => "http://localhost:11434",
        };
        var numCtxOpt = new Option<int>("--num-ctx")
        {
            Description = "Context window size (num_ctx).",
            DefaultValueFactory = _ => 8192,
        };

        var evalCmd = new Command("eval", "Evaluate local LLM precision/recall on synthetic linguistic fixtures.")
        {
            fixturesOpt,
            modelOpt,
            endpointOpt,
            numCtxOpt,
        };

        evalCmd.SetAction(async (parseResult, cancellationToken) =>
        {
            string fixturesDir = Path.GetFullPath(parseResult.GetValue(fixturesOpt) ?? Path.Combine("tests", "fixtures", "eval"));
            LlmOptions baseOpts = services.GetRequiredService<IOptions<LlmOptions>>().Value;
            string model = parseResult.GetValue(modelOpt) ?? baseOpts.Model;
            string endpoint = parseResult.GetValue(endpointOpt) ?? baseOpts.Endpoint;
            int numCtx = parseResult.GetValue(numCtxOpt);

            if (!Directory.Exists(fixturesDir))
            {
                Console.Error.WriteLine($"Error: Fixtures directory not found: '{fixturesDir}'.");
                return ExitInputError;
            }

            string[] transcriptFiles = Directory.GetFiles(fixturesDir, "*.transcript.json")
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (transcriptFiles.Length == 0)
            {
                Console.Error.WriteLine($"Error: No *.transcript.json files found in '{fixturesDir}'.");
                return ExitInputError;
            }

            var evalOpts = new LlmOptions
            {
                Provider = "ollama",
                Endpoint = endpoint,
                Model = model,
                Temperature = 0.0,
                NumCtx = numCtx,
                Think = false,
                KeepAlive = "10m",
                TimeoutSec = 180,
                MaxRetries = 1,
            };

            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var client = new OllamaClient(http, evalOpts);
            OllamaHealthStatus health = await client.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
            if (!health.IsReachable || !health.ModelAvailable)
            {
                Console.Error.WriteLine($"Error: {health.Message}");
                return ExitToolMissing;
            }

            var promptLib = services.GetRequiredService<PromptLibrary>();
            var analyzer = new LinguisticAnalyzer(client, promptLib, Options.Create(evalOpts));

            var catStats = new Dictionary<string, (int Tp, int Fp, int Fn)>(StringComparer.OrdinalIgnoreCase);
            var langStats = new Dictionary<string, (int Tp, int Fp, int Fn)>(StringComparer.OrdinalIgnoreCase);
            int passAWindows = 0;
            var swPassA = Stopwatch.StartNew();

            Console.WriteLine($"Evaluating model '{model}' (think=false, num_ctx={numCtx}) on {transcriptFiles.Length} Pass A fixtures...");

            var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

            foreach (string trnPath in transcriptFiles)
            {
                string stem = trnPath[..^".transcript.json".Length];
                string expectedPath = stem + ".expected.json";
                if (!File.Exists(expectedPath))
                {
                    Console.Error.WriteLine($"Skipping '{Path.GetFileName(trnPath)}' (missing .expected.json).");
                    continue;
                }

                Transcript transcript = JsonSerializer.Deserialize(
                    await File.ReadAllTextAsync(trnPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false),
                    VeritasJson.Context.Transcript)!;

                ExpectedEvalFile expected = JsonSerializer.Deserialize<ExpectedEvalFile>(
                    await File.ReadAllTextAsync(expectedPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false),
                    jsonOpts)!;

                var settings = new AnalysisSettings(
                    LanguageMode: expected.Language.Equals("bg", StringComparison.OrdinalIgnoreCase) ? LanguageMode.Bg : LanguageMode.En,
                    WhisperModel: "eval",
                    Denoise: false,
                    EnableVision: false,
                    EnableLlm: true,
                    BaselineSec: 30.0,
                    SubjectRanges: null,
                    Llm: evalOpts.ToSnapshot(),
                    Thresholds: new Thresholds(),
                    SubjectSpeaker: expected.SubjectSpeaker);

                passAWindows += Math.Max(1, TranscriptWindowBuilder.BuildWindows(transcript).Count);

                IReadOnlyList<Cue> predicted = await analyzer.RunPassAOnlyAsync(
                    transcript,
                    settings,
                    expected.SubjectSpeaker,
                    cancellationToken).ConfigureAwait(false);

                var matchedExpected = new bool[expected.Cues.Count];
                int fileTp = 0;
                int fileFp = 0;

                foreach (Cue pred in predicted)
                {
                    string predCat = pred.Category.ToString();
                    HashSet<string> predSegs = pred.Evidence
                        .Where(e => !string.IsNullOrWhiteSpace(e.SegmentId))
                        .Select(e => e.SegmentId!)
                        .ToHashSet(StringComparer.Ordinal);

                    int matchIdx = -1;
                    for (int i = 0; i < expected.Cues.Count; i++)
                    {
                        if (matchedExpected[i])
                        {
                            continue;
                        }

                        ExpectedEvalCue exp = expected.Cues[i];
                        if (string.Equals(exp.Category, predCat, StringComparison.OrdinalIgnoreCase) &&
                            (exp.SegmentIds.Count == 0 || exp.SegmentIds.Any(predSegs.Contains)))
                        {
                            matchIdx = i;
                            break;
                        }
                    }

                    if (matchIdx >= 0)
                    {
                        matchedExpected[matchIdx] = true;
                        fileTp++;
                        IncrementStat(catStats, predCat, tp: 1, fp: 0, fn: 0);
                        IncrementStat(langStats, expected.Language, tp: 1, fp: 0, fn: 0);
                    }
                    else
                    {
                        fileFp++;
                        IncrementStat(catStats, predCat, tp: 0, fp: 1, fn: 0);
                        IncrementStat(langStats, expected.Language, tp: 0, fp: 1, fn: 0);
                    }
                }

                int fileFn = 0;
                for (int i = 0; i < expected.Cues.Count; i++)
                {
                    if (!matchedExpected[i])
                    {
                        fileFn++;
                        IncrementStat(catStats, expected.Cues[i].Category, tp: 0, fp: 0, fn: 1);
                        IncrementStat(langStats, expected.Language, tp: 0, fp: 0, fn: 1);
                    }
                }

                Console.WriteLine(FormattableString.Invariant(
                    $"  {Path.GetFileName(stem),-32} [{expected.Language}] exp={expected.Cues.Count} pred={predicted.Count} TP={fileTp} FP={fileFp} FN={fileFn}"));
            }

            swPassA.Stop();
            double passASecPerWin = passAWindows > 0 ? swPassA.Elapsed.TotalSeconds / passAWindows : 0.0;
            Console.WriteLine();
            Console.WriteLine(FormattableString.Invariant(
                $"Pass A results for {model} ({passAWindows} windows, {swPassA.Elapsed.TotalSeconds:0.0}s, {passASecPerWin:0.00} s/window):"));
            Console.WriteLine("Category         TP   FP   FN   Prec    Rec     F1");
            Console.WriteLine("---------------  ---  ---  ---  ------  ------  ------");
            foreach (var kv in catStats.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                PrintMetricRow(kv.Key, kv.Value.Tp, kv.Value.Fp, kv.Value.Fn);
            }

            Console.WriteLine();
            Console.WriteLine("Scope            TP   FP   FN   Prec    Rec     F1");
            Console.WriteLine("---------------  ---  ---  ---  ------  ------  ------");
            int totTp = 0;
            int totFp = 0;
            int totFn = 0;
            foreach (var kv in langStats.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                PrintMetricRow(kv.Key.ToUpperInvariant(), kv.Value.Tp, kv.Value.Fp, kv.Value.Fn);
                totTp += kv.Value.Tp;
                totFp += kv.Value.Fp;
                totFn += kv.Value.Fn;
            }

            PrintMetricRow("OVERALL", totTp, totFp, totFn);

            // Pass B+C contradiction evaluation (if contradictions/ subdirectory exists)
            string contraDir = Path.Combine(fixturesDir, "contradictions");
            if (Directory.Exists(contraDir))
            {
                string[] contraFiles = Directory.GetFiles(contraDir, "*.transcript.json")
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (contraFiles.Length > 0)
                {
                    var contraLangStats = new Dictionary<string, (int Tp, int Fp, int Fn)>(StringComparer.OrdinalIgnoreCase);
                    int contraWindows = 0;
                    var swContra = Stopwatch.StartNew();

                    Console.WriteLine();
                    Console.WriteLine($"Evaluating Pass B+C contradictions on {contraFiles.Length} multi-window fixtures...");

                    foreach (string trnPath in contraFiles)
                    {
                        string stem = trnPath[..^".transcript.json".Length];
                        string expectedPath = stem + ".expected.json";
                        if (!File.Exists(expectedPath))
                        {
                            continue;
                        }

                        Transcript transcript = JsonSerializer.Deserialize(
                            await File.ReadAllTextAsync(trnPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false),
                            VeritasJson.Context.Transcript)!;

                        ExpectedEvalFile expected = JsonSerializer.Deserialize<ExpectedEvalFile>(
                            await File.ReadAllTextAsync(expectedPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false),
                            jsonOpts)!;

                        var settings = new AnalysisSettings(
                            LanguageMode: expected.Language.Equals("bg", StringComparison.OrdinalIgnoreCase) ? LanguageMode.Bg : LanguageMode.En,
                            WhisperModel: "eval",
                            Denoise: false,
                            EnableVision: false,
                            EnableLlm: true,
                            BaselineSec: 30.0,
                            SubjectRanges: null,
                            Llm: evalOpts.ToSnapshot(),
                            Thresholds: new Thresholds(),
                            SubjectSpeaker: expected.SubjectSpeaker);

                        var (claims, predicted, winCount) = await analyzer.RunPassBCOnlyAsync(
                            transcript,
                            settings,
                            expected.SubjectSpeaker,
                            cancellationToken).ConfigureAwait(false);

                        contraWindows += Math.Max(1, winCount);

                        var matchedExpected = new bool[expected.Cues.Count];
                        int fileTp = 0;
                        int fileFp = 0;

                        foreach (Cue pred in predicted)
                        {
                            HashSet<string> predSegs = pred.Evidence
                                .Where(e => !string.IsNullOrWhiteSpace(e.SegmentId))
                                .Select(e => e.SegmentId!)
                                .ToHashSet(StringComparer.Ordinal);

                            int matchIdx = -1;
                            for (int i = 0; i < expected.Cues.Count; i++)
                            {
                                if (matchedExpected[i])
                                {
                                    continue;
                                }

                                ExpectedEvalCue exp = expected.Cues[i];
                                if (exp.SegmentIds.Count == 0 || exp.SegmentIds.All(predSegs.Contains))
                                {
                                    matchIdx = i;
                                    break;
                                }
                            }

                            if (matchIdx >= 0)
                            {
                                matchedExpected[matchIdx] = true;
                                fileTp++;
                                IncrementStat(contraLangStats, expected.Language, tp: 1, fp: 0, fn: 0);
                            }
                            else
                            {
                                fileFp++;
                                IncrementStat(contraLangStats, expected.Language, tp: 0, fp: 1, fn: 0);
                            }
                        }

                        int fileFn = 0;
                        for (int i = 0; i < expected.Cues.Count; i++)
                        {
                            if (!matchedExpected[i])
                            {
                                fileFn++;
                                IncrementStat(contraLangStats, expected.Language, tp: 0, fp: 0, fn: 1);
                            }
                        }

                        Console.WriteLine(FormattableString.Invariant(
                            $"  {Path.GetFileName(stem),-32} [{expected.Language}] wins={winCount} claims={claims.Count} exp={expected.Cues.Count} pred={predicted.Count} TP={fileTp} FP={fileFp} FN={fileFn}"));
                    }

                    swContra.Stop();
                    double contraSecPerWin = contraWindows > 0 ? swContra.Elapsed.TotalSeconds / contraWindows : 0.0;
                    Console.WriteLine();
                    Console.WriteLine(FormattableString.Invariant(
                        $"Pass B+C contradiction results for {model} ({contraWindows} windows, {swContra.Elapsed.TotalSeconds:0.0}s, {contraSecPerWin:0.00} s/window):"));
                    Console.WriteLine("Contradiction    TP   FP   FN   Prec    Rec     F1");
                    Console.WriteLine("---------------  ---  ---  ---  ------  ------  ------");
                    int cTp = 0;
                    int cFp = 0;
                    int cFn = 0;
                    foreach (var kv in contraLangStats.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        PrintMetricRow(kv.Key.ToUpperInvariant(), kv.Value.Tp, kv.Value.Fp, kv.Value.Fn);
                        cTp += kv.Value.Tp;
                        cFp += kv.Value.Fp;
                        cFn += kv.Value.Fn;
                    }

                    PrintMetricRow("OVERALL", cTp, cFp, cFn);
                }
            }

            return ExitOk;
        });

        return evalCmd;
    }

    private static Command BuildVisionBenchCommand(IServiceProvider services)
    {
        var filesArg = new Argument<string[]>("files")
        {
            Description = "One or more video files to benchmark with VeritasCue.Vision.",
            Arity = ArgumentArity.OneOrMore,
        };
        var linkSpeakersOpt = new Option<bool>("--link-speakers")
        {
            Description = "Run diarization first and link face tracks to speakers via lip motion.",
        };

        var speakersOpt = new Option<int?>("--speakers")
        {
            Description = "Known number of speakers for --link-speakers (default: automatic).",
        };

        var cmd = new Command("vision-bench", "Run VisionAnalyzer benchmark on video file(s) and print aggregate metrics.")
        {
            filesArg,
            linkSpeakersOpt,
            speakersOpt,
        };

        cmd.SetAction(async (parseResult, cancellationToken) =>
        {
            string[] files = parseResult.GetValue(filesArg) ?? [];
            bool linkSpeakers = parseResult.GetValue(linkSpeakersOpt);
            int? numSpeakers = parseResult.GetValue(speakersOpt);
            var analyzer = services.GetRequiredService<IVisionAnalyzer>() as VisionAnalyzer
                ?? throw new InvalidOperationException("VisionAnalyzer is not registered.");
            var settings = new AnalysisSettings(
                LanguageMode: LanguageMode.AutoCodeSwitch,
                WhisperModel: "bench",
                Denoise: false,
                EnableVision: true,
                EnableLlm: false,
                BaselineSec: 30.0,
                SubjectRanges: null,
                Llm: null,
                Thresholds: new Thresholds(),
                NumSpeakers: numSpeakers);

            foreach (string file in files)
            {
                if (!File.Exists(file))
                {
                    Console.Error.WriteLine($"File not found: {file}");
                    return ExitInputError;
                }

                IReadOnlyList<SpeakerTurn>? speakerTurns = null;
                string? subjectSpeaker = null;
                if (linkSpeakers)
                {
                    var probe = services.GetRequiredService<IMediaProbe>();
                    var extractor = services.GetRequiredService<IAudioExtractor>();
                    var diarizer = services.GetRequiredService<ISpeakerDiarizer>();
                    string tempDir = Path.Combine(Path.GetTempPath(), "vcue-vbench-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(tempDir);
                    try
                    {
                        MediaProbe probed = await probe.ProbeAsync(file, cancellationToken).ConfigureAwait(false);
                        ExtractedAudio extracted = await extractor.ExtractAsync(
                            file,
                            tempDir,
                            probed.DurationSec,
                            denoise: false,
                            audioStreamIndex: 0,
                            progress: null,
                            cancellationToken).ConfigureAwait(false);
                        var emptyTranscript = new Transcript(
                            VeritasJson.SchemaVersion,
                            LanguageCode.Unknown,
                            new Dictionary<LanguageCode, double>(),
                            false,
                            "bench",
                            []);
                        DiarizationOutcome diarOutcome = await diarizer.DiarizeAsync(
                            extracted.RawWavPath,
                            emptyTranscript,
                            settings,
                            progress: null,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        speakerTurns = diarOutcome.Diarization.Turns;
                        subjectSpeaker = diarOutcome.Diarization.SubjectSpeaker;
                    }
                    finally
                    {
                        try
                        {
                            Directory.Delete(tempDir, recursive: true);
                        }
                        catch
                        {
                            // Best-effort temp cleanup.
                        }
                    }
                }

                VisionBenchmarkResult r = await analyzer.AnalyzeWithBenchmarkAsync(
                    file,
                    acousticBaseline: null,
                    settings,
                    progress: null,
                    cancellationToken: cancellationToken,
                    speakerTurns: speakerTurns,
                    subjectSpeaker: subjectSpeaker).ConfigureAwait(false);

                string boxStr = r.MedianFaceWidthPx.HasValue && r.MedianFaceHeightPx.HasValue
                    ? FormattableString.Invariant($"{r.MedianFaceWidthPx:0.0}x{r.MedianFaceHeightPx:0.0} px")
                    : "n/a";
                string subjHeightStr = r.SubjectMedianFaceHeightPx.HasValue
                    ? FormattableString.Invariant($"{r.SubjectMedianFaceHeightPx:0.0} px")
                    : "n/a";
                string scoreStr = r.MedianDetectionScore.HasValue
                    ? FormattableString.Invariant($"{r.MedianDetectionScore:0.000}")
                    : "n/a";
                string earStr = r.EarMedian.HasValue
                    ? FormattableString.Invariant($"median={r.EarMedian:0.0000} p5={r.EarP5:0.0000} p95={r.EarP95:0.0000} min={r.EarMin:0.0000} mad={r.EarMad:0.0000}")
                    : "n/a";
                string thrStr = r.AdaptiveEarThreshold.HasValue
                    ? FormattableString.Invariant($"{r.AdaptiveEarThreshold:0.0000}")
                    : "n/a";
                string bpmStr = r.BlinksPerMin.HasValue
                    ? FormattableString.Invariant($"{r.BlinksPerMin:0.0}/min")
                    : "n/a";
                string flagsStr = string.Join(", ", r.Analysis.Quality);
                string notesStr = r.Analysis.QualityNotes is { Count: > 0 }
                    ? string.Join(" | ", r.Analysis.QualityNotes)
                    : "none";

                Console.WriteLine(FormattableString.Invariant(
                    $"=== {Path.GetFileName(file)} ==="));
                Console.WriteLine(FormattableString.Invariant(
                    $"  Duration: {r.DurationSec:0.00} s | Resolution: {r.Width}x{r.Height} | SourceFps: {r.SourceFps:0.00}"));
                Console.WriteLine(FormattableString.Invariant(
                    $"  EffectiveSampleFps: {r.EffectiveSampleFps:0.00} ({r.SampledFrames} frames) | EffectiveBlinkFps: {r.EffectiveBlinkFps:0.00} ({r.BlinkSamples} EAR samples, {r.BlinkEventsCount} blinks, {bpmStr} over {r.FaceVisibleSec:0.0}s face)"));
                Console.WriteLine(FormattableString.Invariant(
                    $"  Elapsed: {r.ElapsedSec:0.00} s | RTF: {r.Rtf:0.000}x"));
                Console.WriteLine(FormattableString.Invariant(
                    $"  FaceCoverage: {r.Analysis.FaceCoverage:0.000} | Faces/frame (0/1/2/3+): {r.Faces0Count}/{r.Faces1Count}/{r.Faces2Count}/{r.Faces3PlusCount}"));
                Console.WriteLine(FormattableString.Invariant(
                    $"  MedianFaceBox: {boxStr} | SubjectFaceHeight: {subjHeightStr} | MedianScore: {scoreStr} | Cues: {r.Analysis.Cues.Count}"));
                Console.WriteLine($"  ShotCuts: {r.Analysis.ShotCuts?.Count ?? 0}");
                Console.WriteLine($"  EAR: {earStr} | Threshold: {thrStr}");
                Console.WriteLine($"  QualityFlags: [{flagsStr}]");
                Console.WriteLine($"  QualityNotes: {notesStr}");
                if (linkSpeakers)
                {
                    int linkedCount = r.FaceSpeakerLinks?.Count ?? 0;
                    Console.WriteLine(FormattableString.Invariant(
                        $"  FaceSpeakerLinking: tracks={r.FaceTrackCount} linked={linkedCount} reliable={r.FaceSpeakerLinks?.Count(l => l.IsReliable) ?? 0} subjectSpeaker={subjectSpeaker ?? "none"}"));
                    foreach (FaceTrackInfo track in r.Analysis.FaceTracks ?? [])
                    {
                        Console.WriteLine(FormattableString.Invariant(
                            $"    Track: {track.TrackId} | visible={track.VisibleSec:0.0}s | best={track.BestSpeakerId ?? "none"} r={track.BestCorrelation:0.0000} | second r={track.SecondCorrelation:0.0000} | chunkWin={track.ChunkWinRate:P0} of {track.ChunkCount} | transitions={track.AgreeingTransitions}/{track.TransitionCount}"));
                    }

                    if (r.Analysis.FaceTracks is { Count: > 0 } faceTracks)
                    {
                        IReadOnlyList<ActiveFaceSpan> spans = ActiveSpeakerTimeline.Build(
                            faceTracks, r.FaceSpeakerLinks ?? [], speakerTurns ?? [], r.DurationSec, r.Analysis.ShotCuts).Spans;
                        string shares = string.Join(" ", spans
                            .GroupBy(s => $"{s.TrackId ?? "none"}/{s.Basis}")
                            .OrderBy(g => g.Key, StringComparer.Ordinal)
                            .Select(g => FormattableString.Invariant($"{g.Key}={g.Sum(s => s.EndSec - s.StartSec):0.0}s")));
                        Console.WriteLine($"    ActiveSpeaker: {shares} | spans={spans.Count}");
                    }

                    if (r.FaceSpeakerLinks is { Count: > 0 })
                    {
                        foreach (FaceSpeakerLink link in r.FaceSpeakerLinks)
                        {
                            Console.WriteLine(FormattableString.Invariant(
                                $"    Link: {link.TrackId} -> {link.SpeakerId} | r={link.Correlation:0.0000} | samples={link.SampleCount} | visible={link.VisibleSec:0.0}s | {(link.IsReliable ? "reliable" : "hint only")}"));
                        }
                    }
                }
            }

            return ExitOk;
        });

        return cmd;
    }

    private static Command BuildTranscribeBenchCommand(IServiceProvider services)
    {
        var filesArg = new Argument<string[]>("files")
        {
            Description = "One or more media files to benchmark with WhisperTranscriber.",
            Arity = ArgumentArity.OneOrMore,
        };
        var threadsOpt = new Option<int?>("--threads")
        {
            Description = "Optional Whisper thread cap override (defaults to detected physical cores).",
        };
        var modelOpt = new Option<string>("--model")
        {
            Description = "Whisper model filename or path.",
            DefaultValueFactory = _ => "ggml-large-v3-turbo-q5_0.bin",
        };
        var deviceOpt = new Option<string>("--device")
        {
            Description = "Whisper device: auto, cpu, vulkan, or cuda.",
            DefaultValueFactory = _ => "auto",
        };

        var cmd = new Command("transcribe-bench", "Run WhisperTranscriber benchmark on media file(s) and print aggregate timing metrics.")
        {
            filesArg,
            threadsOpt,
            modelOpt,
            deviceOpt,
        };

        cmd.SetAction(async (parseResult, cancellationToken) =>
        {
            string[] files = parseResult.GetValue(filesArg) ?? [];
            int? threadsCap = parseResult.GetValue(threadsOpt);
            string model = parseResult.GetValue(modelOpt) ?? "ggml-large-v3-turbo-q5_0.bin";
            string deviceRaw = (parseResult.GetValue(deviceOpt) ?? "auto").Trim().ToLowerInvariant();
            WhisperDevice device = deviceRaw switch
            {
                "auto" => WhisperDevice.Auto,
                "cpu" => WhisperDevice.Cpu,
                "vulkan" => WhisperDevice.Vulkan,
                "cuda" or "cuda12" => WhisperDevice.Cuda,
                _ => throw new ArgumentException($"Unsupported --device value '{deviceRaw}'. Use auto, cpu, vulkan, or cuda."),
            };

            var whisperOptions = services.GetRequiredService<IOptions<WhisperOptions>>().Value;
            whisperOptions.Threads = threadsCap;
            whisperOptions.Device = device;

            var probe = services.GetRequiredService<IMediaProbe>();
            var extractor = services.GetRequiredService<IAudioExtractor>();
            var transcriber = services.GetRequiredService<ITranscriber>() as WhisperTranscriber
                ?? throw new InvalidOperationException("WhisperTranscriber is not registered.");

            var settings = new AnalysisSettings(
                LanguageMode: LanguageMode.AutoCodeSwitch,
                WhisperModel: model,
                Denoise: false,
                EnableVision: false,
                EnableLlm: false,
                BaselineSec: 30.0,
                SubjectRanges: null,
                Llm: null,
                Thresholds: new Thresholds());

            int physicalCores = PhysicalCoreDetector.DetectPhysicalCoreCount();
            int effectiveThreads = transcriber.EffectiveThreadCount;
            Console.WriteLine(FormattableString.Invariant(
                $"PhysicalCores: {physicalCores} | LogicalProcessors: {Environment.ProcessorCount} | EffectiveThreads: {effectiveThreads} | RequestedDevice: {device} | Model: {model}"));

            foreach (string file in files)
            {
                if (!File.Exists(file))
                {
                    Console.Error.WriteLine($"File not found: {file}");
                    return ExitInputError;
                }

                string tempDir = Path.Combine(Path.GetTempPath(), "vcue-tbench-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                try
                {
                    MediaProbe probed = await probe.ProbeAsync(file, cancellationToken).ConfigureAwait(false);
                    ExtractedAudio extracted = await extractor.ExtractAsync(
                        file,
                        tempDir,
                        probed.DurationSec,
                        denoise: false,
                        audioStreamIndex: 0,
                        progress: null,
                        cancellationToken).ConfigureAwait(false);

                    Transcript transcript = await transcriber.TranscribeAsync(
                        extracted.RawWavPath,
                        settings,
                        progress: null,
                        cancellationToken).ConfigureAwait(false);

                    TranscriptionDiagnostics? diag = transcriber.LastDiagnostics;
                    double duration = diag?.AudioDurationSec ?? probed.DurationSec;
                    double elapsed = diag?.ElapsedSec ?? 0.0;
                    double rtf = diag?.RealTimeFactor ?? 0.0;
                    int words = transcript.Segments.Sum(s => s.Words.Count);
                    int replacementChars = transcript.Segments.Sum(s => s.Text.Count(c => c == '\uFFFD'));
                    string runtime = diag?.LoadedRuntime ?? "unknown";

                    Console.WriteLine(FormattableString.Invariant($"=== {Path.GetFileName(file)} ==="));
                    Console.WriteLine(FormattableString.Invariant(
                        $"  Runtime: {runtime} | Duration: {duration:0.00} s | Threads: {effectiveThreads} | Language: {transcript.DetectedLanguage} | Segments: {transcript.Segments.Count} | Words: {words} | U+FFFD: {replacementChars} (rawTokens: {diag?.RawTokensWithReplacementChar ?? 0})"));
                    Console.WriteLine(FormattableString.Invariant(
                        $"  Elapsed: {elapsed:0.00} s | RTF: {rtf:0.000}x"));
                    if (!string.IsNullOrWhiteSpace(diag?.FallbackNote))
                    {
                        Console.WriteLine($"  FallbackNote: {diag.FallbackNote}");
                    }
                }
                finally
                {
                    try
                    {
                        Directory.Delete(tempDir, recursive: true);
                    }
                    catch
                    {
                        // Best-effort temp cleanup.
                    }
                }
            }

            return ExitOk;
        });

        return cmd;
    }

    private static void IncrementStat(Dictionary<string, (int Tp, int Fp, int Fn)> map, string key, int tp, int fp, int fn)
    {
        (int Tp, int Fp, int Fn) cur = map.TryGetValue(key, out var existing) ? existing : (0, 0, 0);
        map[key] = (cur.Tp + tp, cur.Fp + fp, cur.Fn + fn);
    }

    private static void PrintMetricRow(string label, int tp, int fp, int fn)
    {
        double prec = (tp + fp) > 0 ? tp / (double)(tp + fp) : 1.0;
        double rec = (tp + fn) > 0 ? tp / (double)(tp + fn) : 1.0;
        double f1 = (prec + rec) > 0 ? (2.0 * prec * rec) / (prec + rec) : 0.0;
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{label,-15}  {tp,3}  {fp,3}  {fn,3}  {prec,6:0.00}  {rec,6:0.00}  {f1,6:0.00}"));
    }
}
