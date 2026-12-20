using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;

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
    string TranscriptJsonPath);

public sealed record AcousticsPipelineResult(
    string JobId,
    string JobDirectory,
    MediaSource Source,
    MediaProbe Probe,
    ExtractedAudio Audio,
    Transcript Transcript,
    string TranscriptJsonPath,
    AcousticAnalysis Acoustics,
    string AcousticsJsonPath);

public sealed class AnalysisPipeline
{
    public const string SourceArtifact = "source.json";
    public const string ProbeArtifact = "probe.json";
    public const string RawWavArtifact = "audio.wav";
    public const string DenoisedWavArtifact = "audio-denoised.wav";
    public const string TranscriptArtifact = "transcript.json";
    public const string AcousticsArtifact = "acoustics.json";

    private readonly IMediaAcquirer _mediaAcquirer;
    private readonly IMediaProbe _mediaProbe;
    private readonly IAudioExtractor _audioExtractor;
    private readonly JobStore _jobStore;
    private readonly ITranscriber? _transcriber;
    private readonly IToolLocator? _toolLocator;
    private readonly IAcousticAnalyzer? _acousticAnalyzer;

    public AnalysisPipeline(
        IMediaAcquirer mediaAcquirer,
        IMediaProbe mediaProbe,
        IAudioExtractor audioExtractor,
        JobStore jobStore,
        ITranscriber? transcriber = null,
        IToolLocator? toolLocator = null,
        IAcousticAnalyzer? acousticAnalyzer = null)
    {
        _mediaAcquirer = mediaAcquirer;
        _mediaProbe = mediaProbe;
        _audioExtractor = audioExtractor;
        _jobStore = jobStore;
        _transcriber = transcriber;
        _toolLocator = toolLocator;
        _acousticAnalyzer = acousticAnalyzer;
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

    public async Task<AcousticsPipelineResult> RunThroughAcousticsAsync(
        string input,
        AnalysisSettings settings,
        IProgress<PipelineProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (_acousticAnalyzer is null)
        {
            throw new InvalidOperationException("IAcousticAnalyzer is not registered in AnalysisPipeline.");
        }

        const int stageCount = 5;
        TranscriptionPipelineResult trn = await RunThroughTranscriptionInternalAsync(
            input,
            settings,
            stageCount,
            progress,
            cancellationToken).ConfigureAwait(false);

        string overallSettingsHash = JobStore.ComputeSettingsHash(settings);
        long? modelSizeBytes = TryGetWhisperModelSize(settings.WhisperModel);
        var hashContext = new StageHashContext(WhisperModelSizeBytes: modelSizeBytes);
        string acousticsHash = JobStore.ComputeStageSettingsHash(PipelineStage.Acoustics, settings, hashContext);

        var stages = new Dictionary<PipelineStage, StageRecord>();
        JobManifest? existing = await _jobStore.LoadManifestAsync(trn.JobId, cancellationToken).ConfigureAwait(false);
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
            if (CanResume(stages, PipelineStage.Acoustics, acousticsHash, trn.JobDirectory, AcousticsArtifact))
            {
                acoustics = await _jobStore.ReadArtifactAsync(
                    trn.JobId,
                    AcousticsArtifact,
                    VeritasJson.Context.AcousticAnalysis,
                    cancellationToken).ConfigureAwait(false);
            }

            if (acoustics is null)
            {
                await MarkStageAsync(
                    trn.JobId,
                    input,
                    overallSettingsHash,
                    stages,
                    PipelineStage.Acoustics,
                    StageStatus.Running,
                    AcousticsArtifact,
                    acousticsHash,
                    null,
                    cancellationToken).ConfigureAwait(false);

                var stageProgress = CreateStageProgress(progress, PipelineStage.Acoustics, 4, stageCount, "Analyzing acoustic cues...");
                // Always analyze raw WAV (never denoised) per SPEC §6.6
                acoustics = await _acousticAnalyzer.AnalyzeAsync(
                    trn.Audio.RawWavPath,
                    trn.Transcript,
                    settings,
                    stageProgress,
                    cancellationToken).ConfigureAwait(false);

                await _jobStore.WriteArtifactAsync(
                    trn.JobId,
                    AcousticsArtifact,
                    acoustics,
                    VeritasJson.Context.AcousticAnalysis,
                    cancellationToken).ConfigureAwait(false);

                await MarkStageAsync(
                    trn.JobId,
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
                progress?.Report(new PipelineProgress(PipelineStage.Acoustics, 4, stageCount, 1.0, "Resumed acoustic analysis."));
            }

            string acousticsPath = Path.Combine(trn.JobDirectory, AcousticsArtifact);
            return new AcousticsPipelineResult(
                trn.JobId,
                trn.JobDirectory,
                trn.Source,
                trn.Probe,
                trn.Audio,
                trn.Transcript,
                trn.TranscriptJsonPath,
                acoustics,
                acousticsPath);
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
        if (_transcriber is null)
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
        long? modelSizeBytes = TryGetWhisperModelSize(settings.WhisperModel);
        var hashContext = new StageHashContext(WhisperModelSizeBytes: modelSizeBytes);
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
                transcript = await _transcriber.TranscribeAsync(wavForAsr, settings, stageProgress, cancellationToken)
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
