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
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawWavPath);
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(settings);

        return Task.Run(() => AnalyzeCore(rawWavPath, transcript, settings, progress, cancellationToken), cancellationToken);
    }

    public static AcousticAnalysis AnalyzeSamples(
        float[] samples,
        Transcript transcript,
        AnalysisSettings settings,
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

        IReadOnlyList<PauseSample> pauses = PauseDetector.ExtractPauses(
            transcript,
            features,
            vad.IsSpeech,
            settings.SubjectRanges);

        IReadOnlyList<SpeechRateSample> rateWindows = SpeechRateAnalyzer.Analyze(
            transcript,
            features,
            vad.IsSpeech,
            totalDurationSec,
            settings.SubjectRanges);
        progress?.Report(0.85);

        BaselineStats baseline = BaselineService.Compute(
            frameSamples,
            rateWindows,
            pauses,
            totalDurationSec,
            settings.BaselineSec,
            settings.SubjectRanges);

        var quality = new List<QualityFlag>();
        quality.AddRange(SnrEstimator.ToQualityFlags(snr));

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
            totalDurationSec);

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
            Cues: detected.Cues);
    }

    private static AcousticAnalysis AnalyzeCore(
        string rawWavPath,
        Transcript transcript,
        AnalysisSettings settings,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        float[] samples = WavReader.ReadMono16k(rawWavPath);
        return AnalyzeSamples(samples, transcript, settings, progress, cancellationToken);
    }
}
