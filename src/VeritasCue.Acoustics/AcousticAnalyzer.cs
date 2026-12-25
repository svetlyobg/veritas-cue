using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;

namespace VeritasCue.Acoustics;

public sealed class AcousticAnalyzer : IAcousticAnalyzer
{
    public const double MinTotalSpeechSec = 5.0; // SPEC §6.2: VAD speech < 5 s -> NoSpeech

    public Task<AcousticAnalysis> AnalyzeAsync(
        string rawWavPath,
        Transcript transcript,
        AnalysisSettings settings,
        DiarizationResult? diarization = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawWavPath);
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(settings);

        return Task.Run(() => AnalyzeCore(rawWavPath, transcript, settings, diarization, progress, cancellationToken), cancellationToken);
    }

    public static AcousticAnalysis AnalyzeSamples(
        float[] samples,
        Transcript transcript,
        AnalysisSettings settings,
        DiarizationResult? diarization = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(0.05);

        double totalDurationSec = samples.Length / (double)WavReader.ExpectedSampleRate;
        FrameFeature[] features = FrameFeatureExtractor.Extract(samples);
        progress?.Report(0.20);

        cancellationToken.ThrowIfCancellationRequested();
        VadResult vad = EnergyVad.Detect(features);
        SnrEstimate snr = SnrEstimator.Estimate(samples, features, vad.IsSpeech);
        progress?.Report(0.35);

        cancellationToken.ThrowIfCancellationRequested();
        PitchFrame[] pitchFrames = YinPitchTracker.Track(samples, features.Length);
        progress?.Report(0.70);

        var frameSamples = new AcousticFrameSample[features.Length];
        for (int i = 0; i < features.Length; i++)
        {
            frameSamples[i] = new AcousticFrameSample(
                StartSec: features[i].StartSec,
                EndSec: features[i].EndSec,
                RmsDb: features[i].RmsDb,
                F0Hz: pitchFrames[i].F0Hz,
                IsSpeech: vad.IsSpeech[i]);
        }

        bool hasManualSubjectRanges = settings.SubjectRanges is { Count: > 0 };
        string? subjectSpeaker = !hasManualSubjectRanges && diarization is { Enabled: true } && !string.IsNullOrWhiteSpace(diarization.SubjectSpeaker)
            ? diarization.SubjectSpeaker
            : null;
        IReadOnlyList<TimeRange>? effectiveSubjectRanges = ResolveEffectiveSubjectRanges(diarization, settings.SubjectRanges);

        IReadOnlyList<PauseSample> pauses = PauseDetector.ExtractPauses(
            transcript,
            features,
            vad.IsSpeech,
            effectiveSubjectRanges,
            subjectSpeaker);

        IReadOnlyList<SpeechRateSample> rateWindows = SpeechRateAnalyzer.Analyze(
            transcript,
            features,
            vad.IsSpeech,
            totalDurationSec,
            effectiveSubjectRanges,
            subjectSpeaker);
        progress?.Report(0.85);

        BaselineStats baseline = BaselineService.Compute(
            frameSamples,
            rateWindows,
            pauses,
            totalDurationSec,
            settings.BaselineSec,
            effectiveSubjectRanges);

        var quality = new List<QualityFlag>();
        quality.AddRange(SnrEstimator.ToQualityFlags(snr));

        if (diarization is { Enabled: false } && diarization.Quality.Contains(QualityFlag.DiarizationUnavailable))
        {
            quality.Add(QualityFlag.DiarizationUnavailable);
        }

        if (vad.TotalSpeechSec < MinTotalSpeechSec)
        {
            quality.Add(QualityFlag.NoSpeech);
            progress?.Report(1.0);
            return new AcousticAnalysis(
                SchemaVersion: VeritasJson.SchemaVersion,
                SnrDb: snr.SnrDb,
                Quality: quality.Distinct().ToList(),
                Baseline: baseline,
                Windows: [],
                Cues: []);
        }

        if (baseline.IsFallback)
        {
            quality.Add(QualityFlag.ShortBaseline);
        }

        AcousticDetectionOutput detected = AcousticCueDetector.Detect(
            frameSamples,
            rateWindows,
            pauses,
            baseline,
            snr,
            transcript,
            settings,
            totalDurationSec,
            diarization,
            effectiveSubjectRanges);

        if (detected.MultipleSpeakersSuspected)
        {
            quality.Add(QualityFlag.MultipleSpeakersSuspected);
        }

        List<QualityFlag> finalQuality = quality.Count == 0
            ? [QualityFlag.Ok]
            : quality.Distinct().ToList();

        progress?.Report(1.0);
        return new AcousticAnalysis(
            SchemaVersion: VeritasJson.SchemaVersion,
            SnrDb: snr.SnrDb,
            Quality: finalQuality,
            Baseline: baseline,
            Windows: detected.Windows,
            Cues: detected.Cues,
            ResponseLatencies: detected.ResponseLatencies,
            Fillers: detected.Fillers);
    }

    public static IReadOnlyList<TimeRange>? ResolveEffectiveSubjectRanges(
        DiarizationResult? diarization,
        IReadOnlyList<TimeRange>? manualSubjectRanges)
    {
        // Manual SubjectRanges act as an explicit override/fallback for diarization (SPEC §0 D9, M9.1).
        if (manualSubjectRanges is { Count: > 0 })
        {
            return SubjectRangeEditApplier.Normalize(manualSubjectRanges);
        }

        if (diarization is not { Enabled: true } || string.IsNullOrWhiteSpace(diarization.SubjectSpeaker))
        {
            return null;
        }

        List<TimeRange> subjectTurns = diarization.Turns
            .Where(t => string.Equals(t.Speaker, diarization.SubjectSpeaker, StringComparison.Ordinal) && t.EndSec > t.StartSec)
            .Select(t => new TimeRange(t.StartSec, t.EndSec))
            .ToList();

        return subjectTurns.Count > 0 ? subjectTurns : null;
    }

    private static AcousticAnalysis AnalyzeCore(
        string rawWavPath,
        Transcript transcript,
        AnalysisSettings settings,
        DiarizationResult? diarization,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        float[] samples = WavReader.ReadMono16k(rawWavPath);

        // Precompute waveform.bin and spectrogram PNG tiles once per job directory (SPEC §7 M7.5 item 1).
        string? jobDir = Path.GetDirectoryName(rawWavPath);
        if (!string.IsNullOrWhiteSpace(jobDir))
        {
            string waveformPath = Path.Combine(jobDir, WaveformGenerator.FileName);
            if (!File.Exists(waveformPath))
            {
                WaveformGenerator.GenerateAndSave(samples, waveformPath);
            }

            string firstSpecTile = Path.Combine(jobDir, SpectrogramGenerator.GetTileFileName(0));
            if (!File.Exists(firstSpecTile))
            {
                SpectrogramGenerator.GenerateTiles(samples, jobDir);
            }
        }

        return AnalyzeSamples(samples, transcript, settings, diarization, progress, cancellationToken);
    }
}
