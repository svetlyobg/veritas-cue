using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Diarization;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Fusion;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using VeritasCue.Core.Text;

namespace VeritasCue.Core.Pipeline;

public sealed record MediaPipelineResult(
    string JobId,
    string JobDirectory,
    MediaSource Source,
    MediaProbe Probe,
    ExtractedAudio Audio);

public sealed record TranscriptionPipelineResult(
    string JobId,
    string JobDirectory,
    MediaSource Source,
    MediaProbe Probe,
    ExtractedAudio Audio,
    Transcript Transcript,
    string TranscriptJsonPath,
    IReadOnlyDictionary<string, string?>? SrtSpeakerLabels = null,
    bool HasSrtSpeakerHints = false);

public sealed record DiarizationPipelineResult(
    string JobId,
    string JobDirectory,
    MediaSource Source,
    MediaProbe Probe,
    ExtractedAudio Audio,
    Transcript Transcript,
    string TranscriptJsonPath,
    DiarizationResult? Diarization,
    string? SpeakersJsonPath);

public sealed record AcousticsPipelineResult(
    string JobId,
    string JobDirectory,
    MediaSource Source,
    MediaProbe Probe,
    ExtractedAudio Audio,
    Transcript Transcript,
    string TranscriptJsonPath,
    DiarizationResult? Diarization,
    string? SpeakersJsonPath,
    AcousticAnalysis Acoustics,
    string AcousticsJsonPath);

public sealed record FullPipelineResult(
    string JobId,
    string JobDirectory,
    MediaSource Source,
    MediaProbe Probe,
    ExtractedAudio Audio,
    Transcript Transcript,
    string TranscriptJsonPath,
    DiarizationResult? Diarization,
    string? SpeakersJsonPath,
    AcousticAnalysis Acoustics,
    string AcousticsJsonPath,
    AnalysisReport Report,
    string ReportJsonPath,
    LinguisticAnalysis? Linguistics = null,
    string? LinguisticsJsonPath = null,
    VisionAnalysis? Vision = null,
    string? VisionJsonPath = null);

public sealed class AnalysisPipeline
{
    public const string SourceArtifact = "source.json";
    public const string ProbeArtifact = "probe.json";
    public const string RawWavArtifact = "audio.wav";
    public const string DenoisedWavArtifact = "audio-denoised.wav";
    public const string TranscriptArtifact = "transcript.json";
    public const string ImportedSrtTranscriptArtifact = "transcript.srt-import.json";
    public const string SpeakersArtifact = "speakers.json";
    public const string SpeakerEditsArtifact = "speaker-edits.json";
    public const string SubjectRangesArtifact = "subject-ranges.json";
    public const string AttributedTranscriptArtifact = "transcript.attributed.json";
    public const string AcousticsArtifact = "acoustics.json";
    public const string VisionArtifact = "vision.json";
    public const string LinguisticsArtifact = "linguistics.json";
    public const string ReportArtifact = "report.json";

    private const string DefaultSegmentationModel = "diarization/pyannote-segmentation-3-0.onnx";
    private const string DefaultEmbeddingModel = "diarization/wespeaker_en_voxceleb_resnet34.onnx";
    private const string DefaultFaceDetectorModel = "vision/face_detection_yunet_2023mar.onnx";
    private const string DefaultLandmarkModel = "vision/lbfmodel.yaml";

    private readonly IMediaAcquirer _mediaAcquirer;
    private readonly IMediaProbe _mediaProbe;
    private readonly IAudioExtractor _audioExtractor;
    private readonly JobStore _jobStore;
    private readonly ITranscriber? _transcriber;
    private readonly IToolLocator? _toolLocator;
    private readonly IAcousticAnalyzer? _acousticAnalyzer;
    private readonly ISpeakerDiarizer? _speakerDiarizer;
    private readonly IVisionAnalyzer? _visionAnalyzer;
    private readonly ILinguisticAnalyzer? _linguisticAnalyzer;
    private readonly CueFusionService _cueFusionService;

    public AnalysisPipeline(
        IMediaAcquirer mediaAcquirer,
        IMediaProbe mediaProbe,
        IAudioExtractor audioExtractor,
        JobStore jobStore,
        ITranscriber? transcriber = null,
        IToolLocator? toolLocator = null,
        IAcousticAnalyzer? acousticAnalyzer = null,
        ISpeakerDiarizer? speakerDiarizer = null,
        ILinguisticAnalyzer? linguisticAnalyzer = null,
        CueFusionService? cueFusionService = null,
        IVisionAnalyzer? visionAnalyzer = null)
    {
        _mediaAcquirer = mediaAcquirer;
        _mediaProbe = mediaProbe;
        _audioExtractor = audioExtractor;
        _jobStore = jobStore;
        _transcriber = transcriber;
        _toolLocator = toolLocator;
        _acousticAnalyzer = acousticAnalyzer;
        _speakerDiarizer = speakerDiarizer;
        _visionAnalyzer = visionAnalyzer;
        _linguisticAnalyzer = linguisticAnalyzer;
        _cueFusionService = cueFusionService ?? new CueFusionService();
    }

    public Task<MediaPipelineResult> RunMediaStagesAsync(
        string input,
        AnalysisSettings settings,
        IProgress<PipelineProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return RunMediaStagesInternalAsync(input, settings, stageCount: 3, progress, cancellationToken);
    }

    public Task<TranscriptionPipelineResult> RunThroughTranscriptionAsync(
        string input,
        AnalysisSettings settings,
        IProgress<PipelineProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return RunThroughTranscriptionInternalAsync(input, settings, stageCount: 4, progress, cancellationToken);
    }

    public Task<DiarizationPipelineResult> RunThroughDiarizationAsync(
        string input,
        AnalysisSettings settings,
        IProgress<PipelineProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return RunThroughDiarizationInternalAsync(input, settings, stageCount: 5, progress, cancellationToken);
    }

    public Task<AcousticsPipelineResult> RunThroughAcousticsAsync(
        string input,
        AnalysisSettings settings,
        IProgress<PipelineProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return RunThroughAcousticsInternalAsync(input, settings, stageCount: 6, progress, cancellationToken);
    }

    public async Task<FullPipelineResult> RunThroughFusionAsync(
        string input,
        AnalysisSettings settings,
        IProgress<PipelineProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        const int stageCount = 9;
        AcousticsPipelineResult ac = await RunThroughAcousticsInternalAsync(
            input,
            settings,
            stageCount,
            progress,
            cancellationToken).ConfigureAwait(false);

        string overallSettingsHash = JobStore.ComputeSettingsHash(settings);
        AnalysisSettings effectiveSettings = await ResolveEffectiveSubjectRangesSettingsAsync(
            ac.JobId,
            settings,
            cancellationToken).ConfigureAwait(false);
        string speakerEditsHash = await ComputeSpeakerEditsHashAsync(ac.JobId, cancellationToken).ConfigureAwait(false);
        StageHashContext hashContext = BuildHashContext(effectiveSettings, speakerEditsHash);
        string visionHash = JobStore.ComputeStageSettingsHash(PipelineStage.Vision, effectiveSettings, hashContext);
        string linguisticsHash = JobStore.ComputeStageSettingsHash(PipelineStage.Linguistics, effectiveSettings, hashContext);
        string fusionHash = JobStore.ComputeStageSettingsHash(PipelineStage.Fusion, effectiveSettings, hashContext);

        var stages = new Dictionary<PipelineStage, StageRecord>();
        JobManifest? existing = await _jobStore.LoadManifestAsync(ac.JobId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            foreach (StageRecord rec in existing.Stages)
            {
                stages[rec.Stage] = rec;
            }
        }

        try
        {
            // Stage 5: vision (optional)
            VisionAnalysis? vision = null;
            string? visionPath = null;

            if (!settings.EnableVision || _visionAnalyzer is null || !ac.Probe.HasVideo)
            {
                await MarkStageAsync(
                    ac.JobId,
                    input,
                    overallSettingsHash,
                    stages,
                    PipelineStage.Vision,
                    StageStatus.Skipped,
                    null,
                    visionHash,
                    null,
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new PipelineProgress(PipelineStage.Vision, 6, stageCount, 1.0, "Vision analysis skipped."));
            }
            else
            {
                if (CanResume(stages, PipelineStage.Vision, visionHash, ac.JobDirectory, VisionArtifact))
                {
                    vision = await _jobStore.ReadArtifactAsync(
                        ac.JobId,
                        VisionArtifact,
                        VeritasJson.Context.VisionAnalysis,
                        cancellationToken).ConfigureAwait(false);
                }

                if (vision is null)
                {
                    await MarkStageAsync(
                        ac.JobId,
                        input,
                        overallSettingsHash,
                        stages,
                        PipelineStage.Vision,
                        StageStatus.Running,
                        VisionArtifact,
                        visionHash,
                        null,
                        cancellationToken).ConfigureAwait(false);

                    var visionProgress = CreateStageProgress(progress, PipelineStage.Vision, 6, stageCount, "Analyzing facial cues...");
                    try
                    {
                        IReadOnlyList<SpeakerTurn>? effectiveTurns = ac.Diarization?.Turns;
                        if (ac.Transcript.Segments.Any(s => !string.IsNullOrWhiteSpace(s.Speaker)))
                        {
                            effectiveTurns = ac.Transcript.Segments
                                .Where(s => !string.IsNullOrWhiteSpace(s.Speaker) && s.EndSec > s.StartSec)
                                .Select(s => new SpeakerTurn(s.Speaker!, s.StartSec, s.EndSec))
                                .ToList();
                        }

                        string? effectiveSubjectSpeaker = !string.IsNullOrWhiteSpace(effectiveSettings.SubjectSpeaker)
                            ? effectiveSettings.SubjectSpeaker
                            : ac.Diarization?.SubjectSpeaker;

                        vision = await _visionAnalyzer.AnalyzeAsync(
                            ac.Source.LocalPath,
                            ac.Acoustics.Baseline,
                            effectiveSettings,
                            visionProgress,
                            cancellationToken,
                            effectiveTurns,
                            effectiveSubjectSpeaker).ConfigureAwait(false);

                        await _jobStore.WriteArtifactAsync(
                            ac.JobId,
                            VisionArtifact,
                            vision,
                            VeritasJson.Context.VisionAnalysis,
                            cancellationToken).ConfigureAwait(false);

                        await MarkStageAsync(
                            ac.JobId,
                            input,
                            overallSettingsHash,
                            stages,
                            PipelineStage.Vision,
                            StageStatus.Completed,
                            VisionArtifact,
                            visionHash,
                            null,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // SPEC §6.1: Stage 5 failure is non-fatal; report is still produced with NoFace quality flag.
                        string detail = ex is VeritasCueException vce ? vce.UserMessage : ex.Message;
                        vision = new VisionAnalysis(
                            VeritasJson.SchemaVersion,
                            SampleFps: 0.0,
                            Quality: [QualityFlag.NoFace],
                            FaceCoverage: 0.0,
                            Samples: [],
                            Cues: [],
                            QualityNotes: [$"Vision analysis unavailable: {detail}"]);

                        await _jobStore.WriteArtifactAsync(
                            ac.JobId,
                            VisionArtifact,
                            vision,
                            VeritasJson.Context.VisionAnalysis,
                            cancellationToken).ConfigureAwait(false);

                        await MarkStageAsync(
                            ac.JobId,
                            input,
                            overallSettingsHash,
                            stages,
                            PipelineStage.Vision,
                            StageStatus.Failed,
                            VisionArtifact,
                            visionHash,
                            detail,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    progress?.Report(new PipelineProgress(PipelineStage.Vision, 6, stageCount, 1.0, "Resumed vision analysis."));
                }

                visionPath = Path.Combine(ac.JobDirectory, VisionArtifact);
            }

            // Stage 6: linguistics
            LinguisticAnalysis? linguistics = null;
            string? linguisticsPath = null;

            if (!settings.EnableLlm || _linguisticAnalyzer is null)
            {
                await MarkStageAsync(
                    ac.JobId,
                    input,
                    overallSettingsHash,
                    stages,
                    PipelineStage.Linguistics,
                    StageStatus.Skipped,
                    null,
                    linguisticsHash,
                    null,
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new PipelineProgress(PipelineStage.Linguistics, 7, stageCount, 1.0, "Linguistic analysis skipped."));
            }
            else
            {
                if (CanResume(stages, PipelineStage.Linguistics, linguisticsHash, ac.JobDirectory, LinguisticsArtifact))
                {
                    linguistics = await _jobStore.ReadArtifactAsync(
                        ac.JobId,
                        LinguisticsArtifact,
                        VeritasJson.Context.LinguisticAnalysis,
                        cancellationToken).ConfigureAwait(false);
                }

                if (linguistics is null)
                {
                    await MarkStageAsync(
                        ac.JobId,
                        input,
                        overallSettingsHash,
                        stages,
                        PipelineStage.Linguistics,
                        StageStatus.Running,
                        LinguisticsArtifact,
                        linguisticsHash,
                        null,
                        cancellationToken).ConfigureAwait(false);

                    var lingProgress = CreateStageProgress(progress, PipelineStage.Linguistics, 7, stageCount, "Running linguistic analysis...");
                    try
                    {
                        linguistics = await _linguisticAnalyzer.AnalyzeAsync(
                            ac.Transcript,
                            effectiveSettings,
                            ac.Diarization,
                            lingProgress,
                            cancellationToken).ConfigureAwait(false);

                        await _jobStore.WriteArtifactAsync(
                            ac.JobId,
                            LinguisticsArtifact,
                            linguistics,
                            VeritasJson.Context.LinguisticAnalysis,
                            cancellationToken).ConfigureAwait(false);

                        StageStatus status = !linguistics.Completed && linguistics.Quality.Contains(QualityFlag.LlmUnavailable)
                            ? StageStatus.Skipped
                            : StageStatus.Completed;

                        await MarkStageAsync(
                            ac.JobId,
                            input,
                            overallSettingsHash,
                            stages,
                            PipelineStage.Linguistics,
                            status,
                            LinguisticsArtifact,
                            linguisticsHash,
                            null,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (LlmUnavailableException ex)
                    {
                        // SPEC §6.1: Stage 6 failure is non-fatal; report is still produced with LlmUnavailable.
                        linguistics = new LinguisticAnalysis(
                            VeritasJson.SchemaVersion,
                            settings.Llm?.Provider ?? "ollama",
                            settings.Llm?.Model ?? "unknown",
                            Completed: false,
                            Quality: [QualityFlag.LlmUnavailable],
                            Claims: [],
                            Cues: []);

                        await _jobStore.WriteArtifactAsync(
                            ac.JobId,
                            LinguisticsArtifact,
                            linguistics,
                            VeritasJson.Context.LinguisticAnalysis,
                            cancellationToken).ConfigureAwait(false);

                        await MarkStageAsync(
                            ac.JobId,
                            input,
                            overallSettingsHash,
                            stages,
                            PipelineStage.Linguistics,
                            StageStatus.Failed,
                            LinguisticsArtifact,
                            linguisticsHash,
                            ex.UserMessage,
                            cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    progress?.Report(new PipelineProgress(PipelineStage.Linguistics, 7, stageCount, 1.0, "Resumed linguistic analysis."));
                }

                linguisticsPath = Path.Combine(ac.JobDirectory, LinguisticsArtifact);
            }

            // Stage 7: fusion
            AnalysisReport? report = null;
            if (CanResume(stages, PipelineStage.Fusion, fusionHash, ac.JobDirectory, ReportArtifact))
            {
                report = await _jobStore.ReadArtifactAsync(
                    ac.JobId,
                    ReportArtifact,
                    VeritasJson.Context.AnalysisReport,
                    cancellationToken).ConfigureAwait(false);
            }

            if (report is null)
            {
                await MarkStageAsync(
                    ac.JobId,
                    input,
                    overallSettingsHash,
                    stages,
                    PipelineStage.Fusion,
                    StageStatus.Running,
                    ReportArtifact,
                    fusionHash,
                    null,
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new PipelineProgress(PipelineStage.Fusion, 8, stageCount, 0.0, "Fusing cues and building report..."));

                report = _cueFusionService.Fuse(
                    ac.Source,
                    ac.Probe,
                    effectiveSettings,
                    ac.Transcript,
                    ac.Diarization,
                    ac.Acoustics,
                    vision: vision,
                    linguistics: linguistics);

                await _jobStore.WriteArtifactAsync(
                    ac.JobId,
                    ReportArtifact,
                    report,
                    VeritasJson.Context.AnalysisReport,
                    cancellationToken).ConfigureAwait(false);

                await MarkStageAsync(
                    ac.JobId,
                    input,
                    overallSettingsHash,
                    stages,
                    PipelineStage.Fusion,
                    StageStatus.Completed,
                    ReportArtifact,
                    fusionHash,
                    null,
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new PipelineProgress(PipelineStage.Fusion, 8, stageCount, 1.0, "Fusion complete."));
            }
            else
            {
                progress?.Report(new PipelineProgress(PipelineStage.Fusion, 8, stageCount, 1.0, "Resumed fused report."));
            }

            string reportPath = Path.Combine(ac.JobDirectory, ReportArtifact);
            return new FullPipelineResult(
                ac.JobId,
                ac.JobDirectory,
                ac.Source,
                ac.Probe,
                ac.Audio,
                ac.Transcript,
                ac.TranscriptJsonPath,
                ac.Diarization,
                ac.SpeakersJsonPath,
                ac.Acoustics,
                ac.AcousticsJsonPath,
                report,
                reportPath,
                linguistics,
                linguisticsPath,
                vision,
                visionPath);
        }
        catch (OperationCanceledException)
        {
            await HandleCancellationAsync(ac.JobId, input, overallSettingsHash, stages).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<AcousticsPipelineResult> RunThroughAcousticsInternalAsync(
        string input,
        AnalysisSettings settings,
        int stageCount,
        IProgress<PipelineProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (_acousticAnalyzer is null)
        {
            throw new InvalidOperationException("IAcousticAnalyzer is not registered in AnalysisPipeline.");
        }

        DiarizationPipelineResult dia = await RunThroughDiarizationInternalAsync(
            input,
            settings,
            stageCount,
            progress,
            cancellationToken).ConfigureAwait(false);

        string overallSettingsHash = JobStore.ComputeSettingsHash(settings);
        AnalysisSettings effectiveSettings = await ResolveEffectiveSubjectRangesSettingsAsync(
            dia.JobId,
            settings,
            cancellationToken).ConfigureAwait(false);
        string speakerEditsHash = await ComputeSpeakerEditsHashAsync(dia.JobId, cancellationToken).ConfigureAwait(false);
        StageHashContext hashContext = BuildHashContext(effectiveSettings, speakerEditsHash);
        string acousticsHash = JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, effectiveSettings, hashContext);

        var stages = new Dictionary<PipelineStage, StageRecord>();
        JobManifest? existing = await _jobStore.LoadManifestAsync(dia.JobId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            foreach (StageRecord rec in existing.Stages)
            {
                stages[rec.Stage] = rec;
            }
        }

        try
        {
            AcousticAnalysis? acoustics = null;
            if (CanResume(stages, PipelineStage.Acoustics, acousticsHash, dia.JobDirectory, AcousticsArtifact))
            {
                acoustics = await _jobStore.ReadArtifactAsync(
                    dia.JobId,
                    AcousticsArtifact,
                    VeritasJson.Context.AcousticAnalysis,
                    cancellationToken).ConfigureAwait(false);
            }

            if (acoustics is null)
            {
                await MarkStageAsync(
                    dia.JobId,
                    input,
                    overallSettingsHash,
                    stages,
                    PipelineStage.Acoustics,
                    StageStatus.Running,
                    AcousticsArtifact,
                    acousticsHash,
                    null,
                    cancellationToken).ConfigureAwait(false);

                var stageProgress = CreateStageProgress(progress, PipelineStage.Acoustics, 5, stageCount, "Analyzing acoustic cues...");
                // Always analyze raw WAV (never denoised) per SPEC §6.6
                acoustics = await _acousticAnalyzer.AnalyzeAsync(
                    dia.Audio.RawWavPath,
                    dia.Transcript,
                    effectiveSettings,
                    dia.Diarization,
                    stageProgress,
                    cancellationToken).ConfigureAwait(false);

                await _jobStore.WriteArtifactAsync(
                    dia.JobId,
                    AcousticsArtifact,
                    acoustics,
                    VeritasJson.Context.AcousticAnalysis,
                    cancellationToken).ConfigureAwait(false);

                await MarkStageAsync(
                    dia.JobId,
                    input,
                    overallSettingsHash,
                    stages,
                    PipelineStage.Acoustics,
                    StageStatus.Completed,
                    AcousticsArtifact,
                    acousticsHash,
                    null,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                progress?.Report(new PipelineProgress(PipelineStage.Acoustics, 5, stageCount, 1.0, "Resumed acoustic analysis."));
            }

            string acousticsPath = Path.Combine(dia.JobDirectory, AcousticsArtifact);
            return new AcousticsPipelineResult(
                dia.JobId,
                dia.JobDirectory,
                dia.Source,
                dia.Probe,
                dia.Audio,
                dia.Transcript,
                dia.TranscriptJsonPath,
                dia.Diarization,
                dia.SpeakersJsonPath,
                acoustics,
                acousticsPath);
        }
        catch (OperationCanceledException)
        {
            await HandleCancellationAsync(dia.JobId, input, overallSettingsHash, stages).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<DiarizationPipelineResult> RunThroughDiarizationInternalAsync(
        string input,
        AnalysisSettings settings,
        int stageCount,
        IProgress<PipelineProgress>? progress,
        CancellationToken cancellationToken)
    {
        TranscriptionPipelineResult trn = await RunThroughTranscriptionInternalAsync(
            input,
            settings,
            stageCount,
            progress,
            cancellationToken).ConfigureAwait(false);

        string overallSettingsHash = JobStore.ComputeSettingsHash(settings);
        StageHashContext hashContext = BuildHashContext(settings);
        string diarizeHash = JobStore.ComputeStageSettingsHash(PipelineStage.Diarize, settings, hashContext);

        var stages = new Dictionary<PipelineStage, StageRecord>();
        JobManifest? existing = await _jobStore.LoadManifestAsync(trn.JobId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            foreach (StageRecord rec in existing.Stages)
            {
                stages[rec.Stage] = rec;
            }
        }

        if (!settings.EnableDiarization || _speakerDiarizer is null)
        {
            if (!string.IsNullOrWhiteSpace(settings.ImportedSrtPath) && trn.HasSrtSpeakerHints)
            {
                (DiarizationResult srtDia, Transcript srtAttr) = await BuildSrtHintDiarizationAsync(
                    trn.JobId,
                    trn.Transcript,
                    trn.SrtSpeakerLabels,
                    settings.SubjectSpeaker,
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new PipelineProgress(PipelineStage.Diarize, 4, stageCount, 1.0, "Applied speaker labels from SRT."));
                return new DiarizationPipelineResult(
                    trn.JobId,
                    trn.JobDirectory,
                    trn.Source,
                    trn.Probe,
                    trn.Audio,
                    srtAttr,
                    trn.TranscriptJsonPath,
                    srtDia,
                    SpeakersJsonPath: null);
            }

            await MarkStageAsync(
                trn.JobId,
                input,
                overallSettingsHash,
                stages,
                PipelineStage.Diarize,
                StageStatus.Skipped,
                null,
                diarizeHash,
                null,
                cancellationToken).ConfigureAwait(false);

            progress?.Report(new PipelineProgress(PipelineStage.Diarize, 4, stageCount, 1.0, "Speaker diarization skipped."));
            return new DiarizationPipelineResult(
                trn.JobId,
                trn.JobDirectory,
                trn.Source,
                trn.Probe,
                trn.Audio,
                trn.Transcript,
                trn.TranscriptJsonPath,
                Diarization: null,
                SpeakersJsonPath: null);
        }

        // For SRT imports: never overwrite cached Whisper speakers.json / transcript.attributed.json / Diarize stage record.
        if (!string.IsNullOrWhiteSpace(settings.ImportedSrtPath))
        {
            if (trn.HasSrtSpeakerHints)
            {
                (DiarizationResult srtDia, Transcript srtAttr) = await BuildSrtHintDiarizationAsync(
                    trn.JobId,
                    trn.Transcript,
                    trn.SrtSpeakerLabels,
                    settings.SubjectSpeaker,
                    cancellationToken).ConfigureAwait(false);

                await _jobStore.WriteArtifactAsync(
                    trn.JobId,
                    ImportedSrtTranscriptArtifact,
                    srtAttr,
                    VeritasJson.Context.Transcript,
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new PipelineProgress(PipelineStage.Diarize, 4, stageCount, 1.0, "Applied speaker labels from SRT."));
                return new DiarizationPipelineResult(
                    trn.JobId,
                    trn.JobDirectory,
                    trn.Source,
                    trn.Probe,
                    trn.Audio,
                    srtAttr,
                    Path.Combine(trn.JobDirectory, ImportedSrtTranscriptArtifact),
                    srtDia,
                    SpeakersJsonPath: null);
            }

            // Plain SRT without speaker prefixes: reuse cached speakers.json if available, else run diarizer without clobbering Whisper's attributed transcript.
            DiarizationResult? existingDia = await _jobStore.ReadArtifactAsync(
                trn.JobId,
                SpeakersArtifact,
                VeritasJson.Context.DiarizationResult,
                cancellationToken).ConfigureAwait(false);

            Transcript plainAttributed;
            if (existingDia is null)
            {
                var stageProgress = CreateStageProgress(progress, PipelineStage.Diarize, 4, stageCount, "Diarizing speakers...");
                DiarizationOutcome outcome = await _speakerDiarizer.DiarizeAsync(
                    trn.Audio.RawWavPath,
                    trn.Transcript,
                    settings,
                    stageProgress,
                    cancellationToken).ConfigureAwait(false);
                existingDia = outcome.Diarization;
                plainAttributed = outcome.AttributedTranscript;
            }
            else
            {
                progress?.Report(new PipelineProgress(PipelineStage.Diarize, 4, stageCount, 1.0, "Attributed SRT using cached diarization."));
                SpeakerEditLog? editLog = await _jobStore.ReadArtifactAsync(
                    trn.JobId,
                    SpeakerEditsArtifact,
                    VeritasJson.Context.SpeakerEditLog,
                    cancellationToken).ConfigureAwait(false);
                string? preservedSubject = await ResolvePreservedSubjectAsync(trn.JobId, settings.SubjectSpeaker, cancellationToken)
                    .ConfigureAwait(false);
                SpeakerEditApplyResult applied = SpeakerEditApplier.Apply(
                    trn.Transcript,
                    existingDia,
                    editLog?.Edits,
                    preservedSubject);
                existingDia = applied.Diarization;
                plainAttributed = applied.AttributedTranscript;
            }

            await _jobStore.WriteArtifactAsync(
                trn.JobId,
                ImportedSrtTranscriptArtifact,
                plainAttributed,
                VeritasJson.Context.Transcript,
                cancellationToken).ConfigureAwait(false);

            return new DiarizationPipelineResult(
                trn.JobId,
                trn.JobDirectory,
                trn.Source,
                trn.Probe,
                trn.Audio,
                plainAttributed,
                Path.Combine(trn.JobDirectory, ImportedSrtTranscriptArtifact),
                existingDia,
                SpeakersJsonPath: null);
        }

        try
        {
            DiarizationResult? diarization = null;
            Transcript? attributed = null;

            bool canResumeDiarize =
                CanResume(stages, PipelineStage.Diarize, diarizeHash, trn.JobDirectory, SpeakersArtifact) &&
                File.Exists(Path.Combine(trn.JobDirectory, AttributedTranscriptArtifact));

            if (canResumeDiarize)
            {
                diarization = await _jobStore.ReadArtifactAsync(
                    trn.JobId,
                    SpeakersArtifact,
                    VeritasJson.Context.DiarizationResult,
                    cancellationToken).ConfigureAwait(false);
                attributed = await _jobStore.ReadArtifactAsync(
                    trn.JobId,
                    AttributedTranscriptArtifact,
                    VeritasJson.Context.Transcript,
                    cancellationToken).ConfigureAwait(false);
            }

            if (diarization is null || attributed is null)
            {
                await MarkStageAsync(
                    trn.JobId,
                    input,
                    overallSettingsHash,
                    stages,
                    PipelineStage.Diarize,
                    StageStatus.Running,
                    SpeakersArtifact,
                    diarizeHash,
                    null,
                    cancellationToken).ConfigureAwait(false);

                var stageProgress = CreateStageProgress(progress, PipelineStage.Diarize, 4, stageCount, "Diarizing speakers...");
                DiarizationOutcome outcome = await _speakerDiarizer.DiarizeAsync(
                    trn.Audio.RawWavPath,
                    trn.Transcript,
                    settings,
                    stageProgress,
                    cancellationToken).ConfigureAwait(false);

                diarization = outcome.Diarization;
                attributed = outcome.AttributedTranscript;

                await _jobStore.WriteArtifactAsync(
                    trn.JobId,
                    SpeakersArtifact,
                    diarization,
                    VeritasJson.Context.DiarizationResult,
                    cancellationToken).ConfigureAwait(false);

                await _jobStore.WriteArtifactAsync(
                    trn.JobId,
                    AttributedTranscriptArtifact,
                    attributed,
                    VeritasJson.Context.Transcript,
                    cancellationToken).ConfigureAwait(false);

                await MarkStageAsync(
                    trn.JobId,
                    input,
                    overallSettingsHash,
                    stages,
                    PipelineStage.Diarize,
                    StageStatus.Completed,
                    SpeakersArtifact,
                    diarizeHash,
                    null,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                progress?.Report(new PipelineProgress(PipelineStage.Diarize, 4, stageCount, 1.0, "Resumed speaker diarization."));
            }

            // Re-apply ordered speaker-edits.json on top of base speakers.json and regenerate transcript.attributed.json (M7.1 item 8)
            SpeakerEditLog? editLog = await _jobStore.ReadArtifactAsync(
                trn.JobId,
                SpeakerEditsArtifact,
                VeritasJson.Context.SpeakerEditLog,
                cancellationToken).ConfigureAwait(false);

            if (editLog is { Edits.Count: > 0 } || !string.IsNullOrWhiteSpace(settings.SubjectSpeaker))
            {
                SpeakerEditApplyResult applied = SpeakerEditApplier.Apply(
                    trn.Transcript,
                    diarization,
                    editLog?.Edits,
                    settings.SubjectSpeaker);

                diarization = applied.Diarization;
                attributed = applied.AttributedTranscript;

                await _jobStore.WriteArtifactAsync(
                    trn.JobId,
                    AttributedTranscriptArtifact,
                    attributed,
                    VeritasJson.Context.Transcript,
                    cancellationToken).ConfigureAwait(false);
            }
            else if (canResumeDiarize)
            {
                diarization = ApplySubjectOverride(diarization, settings.SubjectSpeaker);
            }

            string speakersPath = Path.Combine(trn.JobDirectory, SpeakersArtifact);
            string attributedPath = Path.Combine(trn.JobDirectory, AttributedTranscriptArtifact);
            return new DiarizationPipelineResult(
                trn.JobId,
                trn.JobDirectory,
                trn.Source,
                trn.Probe,
                trn.Audio,
                attributed,
                attributedPath,
                diarization,
                speakersPath);
        }
        catch (OperationCanceledException)
        {
            await HandleCancellationAsync(trn.JobId, input, overallSettingsHash, stages).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<TranscriptionPipelineResult> RunThroughTranscriptionInternalAsync(
        string input,
        AnalysisSettings settings,
        int stageCount,
        IProgress<PipelineProgress>? progress,
        CancellationToken cancellationToken)
    {
        bool useSrtImport = !string.IsNullOrWhiteSpace(settings.ImportedSrtPath);
        if (!useSrtImport && _transcriber is null)
        {
            throw new InvalidOperationException("ITranscriber is not registered in AnalysisPipeline.");
        }

        MediaPipelineResult media = await RunMediaStagesInternalAsync(
            input,
            settings,
            stageCount,
            progress,
            cancellationToken).ConfigureAwait(false);

        string overallSettingsHash = JobStore.ComputeSettingsHash(settings);
        StageHashContext hashContext = BuildHashContext(settings);
        string transcribeHash = JobStore.ComputeStageSettingsHash(PipelineStage.Transcribe, settings, hashContext);

        var stages = new Dictionary<PipelineStage, StageRecord>();
        JobManifest? existing = await _jobStore.LoadManifestAsync(media.JobId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            foreach (StageRecord rec in existing.Stages)
            {
                stages[rec.Stage] = rec;
            }
        }

        try
        {
            // SRT import writes to a separate artifact and never overwrites cached Whisper transcript.json or job.json Transcribe stage.
            if (useSrtImport)
            {
                progress?.Report(new PipelineProgress(PipelineStage.Transcribe, 3, stageCount, 0.2, "Importing SRT subtitles..."));
                Dictionary<string, string?> knownLabels = await LoadKnownSpeakerLabelsAsync(media.JobId, cancellationToken)
                    .ConfigureAwait(false);
                SrtParseResult srtParsed = await SrtReader.ReadFileWithSpeakersAsync(
                    settings.ImportedSrtPath!,
                    settings.LanguageMode,
                    knownLabels,
                    cancellationToken).ConfigureAwait(false);

                await _jobStore.WriteArtifactAsync(
                    media.JobId,
                    ImportedSrtTranscriptArtifact,
                    srtParsed.Transcript,
                    VeritasJson.Context.Transcript,
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new PipelineProgress(PipelineStage.Transcribe, 3, stageCount, 1.0, "Imported SRT subtitles."));
                return new TranscriptionPipelineResult(
                    media.JobId,
                    media.JobDirectory,
                    media.Source,
                    media.Probe,
                    media.Audio,
                    srtParsed.Transcript,
                    Path.Combine(media.JobDirectory, ImportedSrtTranscriptArtifact),
                    srtParsed.SpeakerLabels,
                    srtParsed.HasSpeakerHints);
            }

            Transcript? transcript = null;
            if (CanResume(stages, PipelineStage.Transcribe, transcribeHash, media.JobDirectory, TranscriptArtifact))
            {
                transcript = await _jobStore.ReadArtifactAsync(
                    media.JobId,
                    TranscriptArtifact,
                    VeritasJson.Context.Transcript,
                    cancellationToken).ConfigureAwait(false);
            }

            if (transcript is null)
            {
                await MarkStageAsync(
                    media.JobId,
                    input,
                    overallSettingsHash,
                    stages,
                    PipelineStage.Transcribe,
                    StageStatus.Running,
                    TranscriptArtifact,
                    transcribeHash,
                    null,
                    cancellationToken).ConfigureAwait(false);

                string wavForAsr = settings.Denoise && !string.IsNullOrWhiteSpace(media.Audio.DenoisedWavPath)
                    ? media.Audio.DenoisedWavPath
                    : media.Audio.RawWavPath;

                var stageProgress = CreateStageProgress(progress, PipelineStage.Transcribe, 3, stageCount, "Transcribing speech...");
                transcript = await _transcriber!.TranscribeAsync(wavForAsr, settings, stageProgress, cancellationToken)
                    .ConfigureAwait(false);

                await _jobStore.WriteArtifactAsync(
                    media.JobId,
                    TranscriptArtifact,
                    transcript,
                    VeritasJson.Context.Transcript,
                    cancellationToken).ConfigureAwait(false);

                await MarkStageAsync(
                    media.JobId,
                    input,
                    overallSettingsHash,
                    stages,
                    PipelineStage.Transcribe,
                    StageStatus.Completed,
                    TranscriptArtifact,
                    transcribeHash,
                    null,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                progress?.Report(new PipelineProgress(PipelineStage.Transcribe, 3, stageCount, 1.0, "Resumed transcript."));
            }

            string transcriptPath = Path.Combine(media.JobDirectory, TranscriptArtifact);
            return new TranscriptionPipelineResult(
                media.JobId,
                media.JobDirectory,
                media.Source,
                media.Probe,
                media.Audio,
                transcript,
                transcriptPath);
        }
        catch (OperationCanceledException)
        {
            await HandleCancellationAsync(media.JobId, input, overallSettingsHash, stages).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<MediaPipelineResult> RunMediaStagesInternalAsync(
        string input,
        AnalysisSettings settings,
        int stageCount,
        IProgress<PipelineProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        ArgumentNullException.ThrowIfNull(settings);

        string sourceIdentity = ComputeSourceIdentity(input);
        string overallSettingsHash = JobStore.ComputeSettingsHash(settings);
        string jobId = JobStore.ComputeJobId(sourceIdentity);
        string jobDir = _jobStore.EnsureJobDirectory(jobId);
        var hashContext = new StageHashContext();

        string acquireHash = JobStore.ComputeStageSettingsHash(PipelineStage.Acquire, settings, hashContext);
        string probeHash = JobStore.ComputeStageSettingsHash(PipelineStage.Probe, settings, hashContext);
        string extractHash = JobStore.ComputeStageSettingsHash(PipelineStage.ExtractAudio, settings, hashContext);

        var stages = new Dictionary<PipelineStage, StageRecord>();
        JobManifest? existing = await _jobStore.LoadManifestAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            foreach (StageRecord rec in existing.Stages)
            {
                stages[rec.Stage] = rec;
            }
        }

        try
        {
            // Stage 0: acquire
            MediaSource? source = null;
            if (CanResume(stages, PipelineStage.Acquire, acquireHash, jobDir, SourceArtifact))
            {
                source = await _jobStore.ReadArtifactAsync(jobId, SourceArtifact, VeritasJson.Context.MediaSource, cancellationToken)
                    .ConfigureAwait(false);
                if (source is not null && !File.Exists(source.LocalPath))
                {
                    source = null;
                }
            }

            if (source is null)
            {
                await MarkStageAsync(jobId, input, overallSettingsHash, stages, PipelineStage.Acquire, StageStatus.Running, SourceArtifact, acquireHash, null, cancellationToken)
                    .ConfigureAwait(false);

                var stageProgress = CreateStageProgress(progress, PipelineStage.Acquire, 0, stageCount, "Acquiring media...");
                source = await _mediaAcquirer.AcquireAsync(input, jobDir, stageProgress, cancellationToken).ConfigureAwait(false);
                await _jobStore.WriteArtifactAsync(jobId, SourceArtifact, source, VeritasJson.Context.MediaSource, cancellationToken)
                    .ConfigureAwait(false);

                await MarkStageAsync(jobId, input, overallSettingsHash, stages, PipelineStage.Acquire, StageStatus.Completed, SourceArtifact, acquireHash, null, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                progress?.Report(new PipelineProgress(PipelineStage.Acquire, 0, stageCount, 1.0, "Resumed media source."));
            }

            // Stage 1: probe
            MediaProbe? probe = null;
            if (CanResume(stages, PipelineStage.Probe, probeHash, jobDir, ProbeArtifact))
            {
                probe = await _jobStore.ReadArtifactAsync(jobId, ProbeArtifact, VeritasJson.Context.MediaProbe, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (probe is null)
            {
                await MarkStageAsync(jobId, input, overallSettingsHash, stages, PipelineStage.Probe, StageStatus.Running, ProbeArtifact, probeHash, null, cancellationToken)
                    .ConfigureAwait(false);

                progress?.Report(new PipelineProgress(PipelineStage.Probe, 1, stageCount, 0.0, "Probing media streams..."));
                probe = await _mediaProbe.ProbeAsync(source.LocalPath, cancellationToken).ConfigureAwait(false);
                await _jobStore.WriteArtifactAsync(jobId, ProbeArtifact, probe, VeritasJson.Context.MediaProbe, cancellationToken)
                    .ConfigureAwait(false);

                await MarkStageAsync(jobId, input, overallSettingsHash, stages, PipelineStage.Probe, StageStatus.Completed, ProbeArtifact, probeHash, null, cancellationToken)
                    .ConfigureAwait(false);
                progress?.Report(new PipelineProgress(PipelineStage.Probe, 1, stageCount, 1.0, "Probe complete."));
            }
            else
            {
                progress?.Report(new PipelineProgress(PipelineStage.Probe, 1, stageCount, 1.0, "Resumed probe metadata."));
            }

            if (!probe.HasAudio)
            {
                throw new NoAudioStreamException(source.LocalPath);
            }

            // Stage 2: extract-audio
            string expectedRawWav = Path.Combine(jobDir, RawWavArtifact);
            string? expectedDenoisedWav = settings.Denoise ? Path.Combine(jobDir, DenoisedWavArtifact) : null;
            bool audioResumable =
                CanResume(stages, PipelineStage.ExtractAudio, extractHash, jobDir, RawWavArtifact) &&
                File.Exists(expectedRawWav) &&
                (!settings.Denoise || File.Exists(expectedDenoisedWav));

            ExtractedAudio audio;
            if (audioResumable)
            {
                audio = new ExtractedAudio(expectedRawWav, expectedDenoisedWav);
                progress?.Report(new PipelineProgress(PipelineStage.ExtractAudio, 2, stageCount, 1.0, "Resumed extracted audio."));
            }
            else
            {
                await MarkStageAsync(jobId, input, overallSettingsHash, stages, PipelineStage.ExtractAudio, StageStatus.Running, RawWavArtifact, extractHash, null, cancellationToken)
                    .ConfigureAwait(false);

                var stageProgress = CreateStageProgress(progress, PipelineStage.ExtractAudio, 2, stageCount, "Extracting 16 kHz mono WAV...");
                audio = await _audioExtractor.ExtractAsync(
                    source.LocalPath,
                    jobDir,
                    probe.DurationSec,
                    settings.Denoise,
                    audioStreamIndex: 0,
                    stageProgress,
                    cancellationToken).ConfigureAwait(false);

                await MarkStageAsync(jobId, input, overallSettingsHash, stages, PipelineStage.ExtractAudio, StageStatus.Completed, RawWavArtifact, extractHash, null, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new MediaPipelineResult(jobId, jobDir, source, probe, audio);
        }
        catch (OperationCanceledException)
        {
            await HandleCancellationAsync(jobId, input, overallSettingsHash, stages).ConfigureAwait(false);
            throw;
        }
    }

    public string? TryGetJobId(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        try
        {
            return JobStore.ComputeJobId(ComputeSourceIdentity(input));
        }
        catch
        {
            return null;
        }
    }

    public async Task<SpeakerEditLog> LoadSpeakerEditsAsync(string jobId, CancellationToken cancellationToken = default)
    {
        SpeakerEditLog? log = await _jobStore.ReadArtifactAsync(
            jobId,
            SpeakerEditsArtifact,
            VeritasJson.Context.SpeakerEditLog,
            cancellationToken).ConfigureAwait(false);
        return log ?? new SpeakerEditLog(VeritasJson.SchemaVersion, []);
    }

    public Task SaveSpeakerEditsAsync(string jobId, SpeakerEditLog log, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(log);
        return _jobStore.WriteArtifactAsync(jobId, SpeakerEditsArtifact, log, VeritasJson.Context.SpeakerEditLog, cancellationToken);
    }

    public async Task<SubjectRangeEditLog> LoadSubjectRangesAsync(string jobId, CancellationToken cancellationToken = default)
    {
        SubjectRangeEditLog? log = await _jobStore.ReadArtifactAsync(
            jobId,
            SubjectRangesArtifact,
            VeritasJson.Context.SubjectRangeEditLog,
            cancellationToken).ConfigureAwait(false);
        return log ?? new SubjectRangeEditLog(VeritasJson.SchemaVersion, []);
    }

    public Task SaveSubjectRangesAsync(string jobId, SubjectRangeEditLog log, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(log);
        return _jobStore.WriteArtifactAsync(jobId, SubjectRangesArtifact, log, VeritasJson.Context.SubjectRangeEditLog, cancellationToken);
    }

    private async Task<AnalysisSettings> ResolveEffectiveSubjectRangesSettingsAsync(
        string jobId,
        AnalysisSettings settings,
        CancellationToken cancellationToken)
    {
        if (settings.SubjectRanges is { Count: > 0 })
        {
            return settings with { SubjectRanges = SubjectRangeEditApplier.Normalize(settings.SubjectRanges) };
        }

        SubjectRangeEditLog? log = await _jobStore.ReadArtifactAsync(
            jobId,
            SubjectRangesArtifact,
            VeritasJson.Context.SubjectRangeEditLog,
            cancellationToken).ConfigureAwait(false);
        IReadOnlyList<TimeRange> ranges = SubjectRangeEditApplier.Apply(log?.Edits);
        return ranges.Count > 0
            ? settings with { SubjectRanges = ranges }
            : settings with { SubjectRanges = null };
    }

    public Task<Transcript?> LoadBaseTranscriptAsync(string jobId, CancellationToken cancellationToken = default)
    {
        return _jobStore.ReadArtifactAsync(jobId, TranscriptArtifact, VeritasJson.Context.Transcript, cancellationToken);
    }

    public Task<DiarizationResult?> LoadBaseDiarizationAsync(string jobId, CancellationToken cancellationToken = default)
    {
        return _jobStore.ReadArtifactAsync(jobId, SpeakersArtifact, VeritasJson.Context.DiarizationResult, cancellationToken);
    }

    public Task SaveReportArtifactAsync(string jobId, AnalysisReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        return _jobStore.WriteArtifactAsync(jobId, ReportArtifact, report, VeritasJson.Context.AnalysisReport, cancellationToken);
    }

    private async Task<Dictionary<string, string?>> LoadKnownSpeakerLabelsAsync(
        string jobId,
        CancellationToken cancellationToken)
    {
        var labels = new Dictionary<string, string?>(StringComparer.Ordinal);
        DiarizationResult? baseDia = await _jobStore.ReadArtifactAsync(
            jobId,
            SpeakersArtifact,
            VeritasJson.Context.DiarizationResult,
            cancellationToken).ConfigureAwait(false);
        if (baseDia is not null)
        {
            foreach (SpeakerInfo s in baseDia.Speakers)
            {
                labels[s.Id] = s.Label;
            }
        }

        SpeakerEditLog? editLog = await _jobStore.ReadArtifactAsync(
            jobId,
            SpeakerEditsArtifact,
            VeritasJson.Context.SpeakerEditLog,
            cancellationToken).ConfigureAwait(false);
        if (editLog is { Edits.Count: > 0 })
        {
            foreach (SpeakerEdit edit in editLog.Edits)
            {
                if (edit.Kind == SpeakerEditKind.Label && !string.IsNullOrWhiteSpace(edit.SpeakerId))
                {
                    labels[edit.SpeakerId] = string.IsNullOrWhiteSpace(edit.Label) ? null : edit.Label.Trim();
                }
                else if (edit.Kind is SpeakerEditKind.Merge or SpeakerEditKind.Dissolve &&
                         !string.IsNullOrWhiteSpace(edit.SourceSpeakerId))
                {
                    labels.Remove(edit.SourceSpeakerId);
                }
            }
        }

        return labels;
    }

    private async Task<string?> ResolvePreservedSubjectAsync(
        string jobId,
        string? explicitSubjectOverride,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitSubjectOverride))
        {
            return explicitSubjectOverride.Trim();
        }

        AnalysisReport? existingReport = await _jobStore.ReadArtifactAsync(
            jobId,
            ReportArtifact,
            VeritasJson.Context.AnalysisReport,
            cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(existingReport?.Diarization?.SubjectSpeaker))
        {
            return existingReport.Diarization.SubjectSpeaker;
        }

        DiarizationResult? baseDia = await _jobStore.ReadArtifactAsync(
            jobId,
            SpeakersArtifact,
            VeritasJson.Context.DiarizationResult,
            cancellationToken).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(baseDia?.SubjectSpeaker) ? baseDia.SubjectSpeaker : null;
    }

    private async Task<(DiarizationResult Diarization, Transcript AttributedTranscript)> BuildSrtHintDiarizationAsync(
        string jobId,
        Transcript srtTranscript,
        IReadOnlyDictionary<string, string?>? srtSpeakerLabels,
        string? explicitSubjectOverride,
        CancellationToken cancellationToken)
    {
        DiarizationResult? existingDia = await _jobStore.ReadArtifactAsync(
            jobId,
            SpeakersArtifact,
            VeritasJson.Context.DiarizationResult,
            cancellationToken).ConfigureAwait(false);

        var f0BySpeaker = new Dictionary<string, double?>(StringComparer.Ordinal);
        var labels = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (existingDia is not null)
        {
            foreach (SpeakerInfo s in existingDia.Speakers)
            {
                f0BySpeaker[s.Id] = s.F0MedianHz;
                labels[s.Id] = s.Label;
            }
        }

        if (srtSpeakerLabels is not null)
        {
            foreach (KeyValuePair<string, string?> kv in srtSpeakerLabels)
            {
                labels[kv.Key] = kv.Value;
            }
        }

        // Build turns from SRT segments, coalescing touching/overlapping segments of the same speaker.
        var turns = new List<SpeakerTurn>();
        foreach (TranscriptSegment seg in srtTranscript.Segments.OrderBy(s => s.StartSec).ThenBy(s => s.EndSec))
        {
            if (string.IsNullOrWhiteSpace(seg.Speaker) || seg.EndSec <= seg.StartSec)
            {
                continue;
            }

            if (turns.Count > 0 &&
                string.Equals(turns[^1].Speaker, seg.Speaker, StringComparison.Ordinal) &&
                seg.StartSec <= turns[^1].EndSec + 0.05)
            {
                turns[^1] = turns[^1] with { EndSec = Math.Max(turns[^1].EndSec, seg.EndSec) };
            }
            else
            {
                turns.Add(new SpeakerTurn(seg.Speaker, seg.StartSec, seg.EndSec));
            }
        }

        IReadOnlyList<TimeRange> overlaps = InterruptionCounter.ComputeOverlapIntervals(turns);
        double overlapSec = Math.Round(InterruptionCounter.ComputeTotalOverlapSec(turns), 3);

        List<TranscriptSegment> updatedSegments = srtTranscript.Segments
            .Select(seg =>
            {
                bool ov = overlaps.Any(r => Math.Min(seg.EndSec, r.EndSec) - Math.Max(seg.StartSec, r.StartSec) > 0.05);
                return seg.Overlap == ov ? seg : seg with { Overlap = ov };
            })
            .ToList();

        var speakerIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (SpeakerTurn t in turns)
        {
            speakerIds.Add(t.Speaker);
        }

        foreach (TranscriptSegment s in updatedSegments)
        {
            if (!string.IsNullOrWhiteSpace(s.Speaker))
            {
                speakerIds.Add(s.Speaker);
            }
        }

        List<SpeakerInfo> speakers = speakerIds
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .Select(id =>
            {
                double totalSec = 0.0;
                int turnCount = 0;
                foreach (SpeakerTurn t in turns)
                {
                    if (string.Equals(t.Speaker, id, StringComparison.Ordinal))
                    {
                        totalSec += Math.Max(0.0, t.EndSec - t.StartSec);
                        turnCount++;
                    }
                }

                labels.TryGetValue(id, out string? label);
                f0BySpeaker.TryGetValue(id, out double? f0);
                return new SpeakerInfo(id, label, Math.Round(totalSec, 3), turnCount, f0);
            })
            .ToList();

        string? preservedSubject = await ResolvePreservedSubjectAsync(jobId, explicitSubjectOverride, cancellationToken)
            .ConfigureAwait(false);

        string finalSubject = string.Empty;
        if (!string.IsNullOrWhiteSpace(preservedSubject) &&
            speakers.Any(s => string.Equals(s.Id, preservedSubject, StringComparison.OrdinalIgnoreCase)))
        {
            finalSubject = speakers.First(s => string.Equals(s.Id, preservedSubject, StringComparison.OrdinalIgnoreCase)).Id;
        }
        else if (speakers.Count > 0)
        {
            finalSubject = speakers
                .OrderByDescending(s => s.TotalSpeechSec)
                .ThenBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
                .First().Id;
        }

        List<QualityFlag> quality = speakers.Count == 0
            ? [QualityFlag.NoSpeech]
            : overlapSec >= 2.0
                ? [QualityFlag.OverlappingSpeech]
                : [QualityFlag.Ok];

        var diarization = new DiarizationResult(
            SchemaVersion: VeritasJson.SchemaVersion,
            Enabled: true,
            NumSpeakers: speakers.Count,
            NumSpeakersWasGiven: false,
            SubjectSpeaker: finalSubject,
            Speakers: speakers,
            Turns: turns,
            OverlapSec: overlapSec,
            Quality: quality);

        return (diarization, srtTranscript with { Segments = updatedSegments });
    }

    private async Task<string> ComputeSpeakerEditsHashAsync(string jobId, CancellationToken cancellationToken)
    {
        SpeakerEditLog? log = await _jobStore.ReadArtifactAsync(
            jobId,
            SpeakerEditsArtifact,
            VeritasJson.Context.SpeakerEditLog,
            cancellationToken).ConfigureAwait(false);
        return SpeakerEditApplier.ComputeStructuralEditsHash(log?.Edits);
    }

    private StageHashContext BuildHashContext(AnalysisSettings settings, string? speakerEditsHash = null)
    {
        long? whisperSize = TryGetWhisperModelSize(settings.WhisperModel);
        long? segSize = TryGetModelSize(DefaultSegmentationModel);
        long? embSize = TryGetModelSize(DefaultEmbeddingModel);
        long? faceSize = TryGetModelSize(DefaultFaceDetectorModel);
        long? lbfSize = TryGetModelSize(DefaultLandmarkModel);
        string? srtIdentity = TryGetFileIdentity(settings.ImportedSrtPath);
        return new StageHashContext(
            WhisperModelSizeBytes: whisperSize,
            SegmentationModelName: Path.GetFileName(DefaultSegmentationModel),
            SegmentationModelSizeBytes: segSize,
            EmbeddingModelName: Path.GetFileName(DefaultEmbeddingModel),
            EmbeddingModelSizeBytes: embSize,
            SpeakerEditsHash: speakerEditsHash,
            ImportedSrtIdentity: srtIdentity,
            FaceDetectorModelName: Path.GetFileName(DefaultFaceDetectorModel),
            FaceDetectorModelSizeBytes: faceSize,
            LandmarkModelName: Path.GetFileName(DefaultLandmarkModel),
            LandmarkModelSizeBytes: lbfSize);
    }

    private static string? TryGetFileIdentity(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        try
        {
            string full = Path.GetFullPath(filePath);
            if (!File.Exists(full))
            {
                return full;
            }

            var info = new FileInfo(full);
            return $"{full.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch
        {
            return filePath;
        }
    }

    private long? TryGetModelSize(string relativeModelPath)
    {
        string? path = _toolLocator?.TryFindModel(relativeModelPath);
        return path is not null && File.Exists(path) ? new FileInfo(path).Length : null;
    }

    private static DiarizationResult ApplySubjectOverride(DiarizationResult diarization, string? subjectSpeakerOverride)
    {
        if (!diarization.Enabled || diarization.Speakers.Count == 0)
        {
            return diarization;
        }

        if (!string.IsNullOrWhiteSpace(subjectSpeakerOverride))
        {
            SpeakerInfo? matched = diarization.Speakers.FirstOrDefault(
                s => string.Equals(s.Id, subjectSpeakerOverride.Trim(), StringComparison.OrdinalIgnoreCase));
            if (matched is not null && !string.Equals(diarization.SubjectSpeaker, matched.Id, StringComparison.Ordinal))
            {
                return diarization with { SubjectSpeaker = matched.Id };
            }
        }
        else
        {
            // Restore default subject (most speech seconds) if a previous run had an override
            SpeakerInfo top = diarization.Speakers
                .OrderByDescending(s => s.TotalSpeechSec)
                .ThenBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
                .First();
            if (!string.Equals(diarization.SubjectSpeaker, top.Id, StringComparison.Ordinal))
            {
                return diarization with { SubjectSpeaker = top.Id };
            }
        }

        return diarization;
    }

    private long? TryGetWhisperModelSize(string whisperModel)
    {
        string? path = null;
        if (Path.IsPathRooted(whisperModel) && File.Exists(whisperModel))
        {
            path = whisperModel;
        }
        else if (_toolLocator is not null)
        {
            path = _toolLocator.TryFindModel(Path.Combine("whisper", whisperModel))
                   ?? _toolLocator.TryFindModel(whisperModel);
        }

        return path is not null && File.Exists(path) ? new FileInfo(path).Length : null;
    }

    private async Task HandleCancellationAsync(
        string jobId,
        string input,
        string overallSettingsHash,
        Dictionary<PipelineStage, StageRecord> stages)
    {
        _jobStore.CleanupTempFiles(jobId);
        foreach (PipelineStage st in stages.Keys.ToList())
        {
            if (stages[st].Status == StageStatus.Running)
            {
                stages[st] = stages[st] with { Status = StageStatus.Pending, FinishedUtc = null, Error = null };
            }
        }
        await SaveManifestSafeAsync(jobId, input, overallSettingsHash, stages).ConfigureAwait(false);
    }

    private static string ComputeSourceIdentity(string input)
    {
        if (Uri.TryCreate(input, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return JobStore.ComputeUrlSourceIdentity(input);
        }

        if (!File.Exists(input))
        {
            throw new MediaInvalidException($"Input file not found: '{input}'.");
        }

        return JobStore.ComputeLocalSourceIdentity(input);
    }

    private static bool CanResume(
        Dictionary<PipelineStage, StageRecord> stages,
        PipelineStage stage,
        string settingsHash,
        string jobDir,
        string artifactFile)
    {
        return stages.TryGetValue(stage, out StageRecord? rec) &&
               rec.Status == StageStatus.Completed &&
               string.Equals(rec.SettingsHash, settingsHash, StringComparison.Ordinal) &&
               File.Exists(Path.Combine(jobDir, artifactFile));
    }

    private static IProgress<double>? CreateStageProgress(
        IProgress<PipelineProgress>? outer,
        PipelineStage stage,
        int stageIndex,
        int stageCount,
        string message)
    {
        return outer is null
            ? null
            : new Progress<double>(f => outer.Report(new PipelineProgress(stage, stageIndex, stageCount, f, message)));
    }

    private async Task MarkStageAsync(
        string jobId,
        string input,
        string overallSettingsHash,
        Dictionary<PipelineStage, StageRecord> stages,
        PipelineStage stage,
        StageStatus status,
        string? artifact,
        string stageSettingsHash,
        string? error,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset? started = status == StageStatus.Running
            ? now
            : stages.TryGetValue(stage, out StageRecord? prev) ? prev.StartedUtc : now;
        DateTimeOffset? finished = status is StageStatus.Completed or StageStatus.Failed or StageStatus.Skipped
            ? now
            : null;

        stages[stage] = new StageRecord(stage, status, started, finished, artifact, stageSettingsHash, error);
        var manifest = new JobManifest(
            VeritasJson.SchemaVersion,
            jobId,
            input,
            overallSettingsHash,
            stages.Values.OrderBy(s => s.Stage).ToList());
        await _jobStore.SaveManifestAsync(jobId, manifest, cancellationToken).ConfigureAwait(false);
    }

    private async Task SaveManifestSafeAsync(
        string jobId,
        string input,
        string settingsHash,
        Dictionary<PipelineStage, StageRecord> stages)
    {
        try
        {
            var manifest = new JobManifest(
                VeritasJson.SchemaVersion,
                jobId,
                input,
                settingsHash,
                stages.Values.OrderBy(s => s.Stage).ToList());
            await _jobStore.SaveManifestAsync(jobId, manifest, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort manifest save on cancellation.
        }
    }
}
