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

public sealed class AnalysisPipeline
{
    public const string SourceArtifact = "source.json";
    public const string ProbeArtifact = "probe.json";
    public const string RawWavArtifact = "audio.wav";
    public const string DenoisedWavArtifact = "audio-denoised.wav";

    private readonly IMediaAcquirer _mediaAcquirer;
    private readonly IMediaProbe _mediaProbe;
    private readonly IAudioExtractor _audioExtractor;
    private readonly JobStore _jobStore;

    public AnalysisPipeline(
        IMediaAcquirer mediaAcquirer,
        IMediaProbe mediaProbe,
        IAudioExtractor audioExtractor,
        JobStore jobStore)
    {
        _mediaAcquirer = mediaAcquirer;
        _mediaProbe = mediaProbe;
        _audioExtractor = audioExtractor;
        _jobStore = jobStore;
    }

    public async Task<MediaPipelineResult> RunMediaStagesAsync(
        string input,
        AnalysisSettings settings,
        IProgress<PipelineProgress>? progress = null,
        CancellationToken cancellationToken = default)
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

        const int stageCount = 3;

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
            _jobStore.CleanupTempFiles(jobId);
            foreach (PipelineStage st in stages.Keys.ToList())
            {
                if (stages[st].Status == StageStatus.Running)
                {
                    stages[st] = stages[st] with { Status = StageStatus.Pending, FinishedUtc = null, Error = null };
                }
            }
            await SaveManifestSafeAsync(jobId, input, overallSettingsHash, stages).ConfigureAwait(false);
            throw;
        }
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
