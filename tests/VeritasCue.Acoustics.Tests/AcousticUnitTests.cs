using FluentAssertions;
using NAudio.Wave;
using VeritasCue.Acoustics;
using VeritasCue.Core.Baseline;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;
using Xunit;
using Cue = VeritasCue.Core.Models.Cue;

namespace VeritasCue.Acoustics.Tests;

public sealed class AcousticUnitTests
{
    private const int SampleRate = WavReader.ExpectedSampleRate;

    [Fact]
    public void YinPitchTracker_200HzSine_TracksWithin2Hz()
    {
        float[] samples = GenerateSine(frequencyHz: 200.0, durationSec: 1.0, amplitude: 0.5f);
        FrameFeature[] features = FrameFeatureExtractor.Extract(samples);
        PitchFrame[] pitches = YinPitchTracker.Track(samples, features.Length);

        List<double> voiced = pitches
            .Where(p => p.F0Hz.HasValue)
            .Select(p => p.F0Hz!.Value)
            .ToList();

        voiced.Should().HaveCountGreaterThan(50);
        double median = RobustStats.Median(voiced);
        median.Should().BeApproximately(200.0, 2.0);
    }

    [Fact]
    public void YinPitchTracker_100To250HzChirp_TracksRisingPitch()
    {
        double durationSec = 2.0;
        int n = (int)(durationSec * SampleRate);
        float[] samples = new float[n];
        double f0 = 100.0;
        double f1 = 250.0;
        double k = (f1 - f0) / durationSec;

        for (int i = 0; i < n; i++)
        {
            double t = i / (double)SampleRate;
            double phase = 2.0 * Math.PI * ((f0 * t) + (0.5 * k * t * t));
            samples[i] = (float)(0.5 * Math.Sin(phase));
        }

        FrameFeature[] features = FrameFeatureExtractor.Extract(samples);
        PitchFrame[] pitches = YinPitchTracker.Track(samples, features.Length);

        List<double> early = pitches.Skip(5).Take(25).Where(p => p.F0Hz.HasValue).Select(p => p.F0Hz!.Value).ToList();
        List<double> mid = pitches.Skip(85).Take(25).Where(p => p.F0Hz.HasValue).Select(p => p.F0Hz!.Value).ToList();
        List<double> late = pitches.Skip(160).Take(25).Where(p => p.F0Hz.HasValue).Select(p => p.F0Hz!.Value).ToList();

        early.Should().NotBeEmpty();
        mid.Should().NotBeEmpty();
        late.Should().NotBeEmpty();

        RobustStats.Median(early).Should().BeInRange(100.0, 130.0);
        RobustStats.Median(mid).Should().BeInRange(160.0, 195.0);
        RobustStats.Median(late).Should().BeInRange(215.0, 250.0);
    }

    [Fact]
    public void AcousticAnalyzer_Injected1500msSilence_EmitsSinglePauseCue()
    {
        // 70 s of steady 180 Hz speech-like tone (so first 25% = 17.5 s >= 15 s baseline requirement)
        // with normal short pauses during baseline, plus ONE injected 1.5 s silence at t = 50.0..51.5 s.
        double durationSec = 70.0;
        float[] samples = GenerateSine(frequencyHz: 180.0, durationSec: durationSec, amplitude: 0.3f);

        var rng = new Random(42);
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] += (float)((rng.NextDouble() * 2.0 - 1.0) * 0.001);
        }

        // Inject normal short pauses (0.45 s) every 5 s during baseline (5..35 s)
        for (double pStart = 5.0; pStart <= 35.0; pStart += 5.0)
        {
            int s0 = (int)(pStart * SampleRate);
            int s1 = (int)((pStart + 0.45) * SampleRate);
            for (int i = s0; i < s1; i++)
            {
                samples[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.001);
            }
        }

        // Inject 1.5 s silence at 50.0..51.5 s
        int silenceStart = (int)(50.0 * SampleRate);
        int silenceEnd = (int)(51.5 * SampleRate);
        for (int i = silenceStart; i < silenceEnd; i++)
        {
            samples[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 0.001);
        }

        Transcript emptyTranscript = CreateEmptyTranscript();
        AnalysisSettings settings = CreateDefaultSettings();

        AcousticAnalysis analysis = AcousticAnalyzer.AnalyzeSamples(samples, emptyTranscript, settings);

        analysis.Baseline.IsFallback.Should().BeFalse();
        List<Cue> pauseCues = analysis.Cues.Where(c => c.Category == CueCategory.Pause).ToList();
        pauseCues.Should().ContainSingle();
        pauseCues[0].StartSec.Should().BeApproximately(50.2, 0.3);
        pauseCues[0].EndSec.Should().BeApproximately(51.5, 0.3);
    }

    [Fact]
    public void AcousticAnalyzer_ShortRecording_SetsShortBaselineFallback()
    {
        float[] samples = GenerateSine(frequencyHz: 180.0, durationSec: 20.0, amplitude: 0.3f);
        AcousticAnalysis analysis = AcousticAnalyzer.AnalyzeSamples(samples, CreateEmptyTranscript(), CreateDefaultSettings());

        analysis.Baseline.IsFallback.Should().BeTrue();
        analysis.Quality.Should().Contain(QualityFlag.ShortBaseline);
    }

    [Fact]
    public void SnrEstimator_WhiteNoiseAtMinus30Dbfs_FlagsLowSnr()
    {
        // White noise at RMS ≈ -30 dBFS (amplitude peak ≈ 0.0548 -> RMS = peak / sqrt(3) ≈ 0.0316 = -30 dBFS)
        int n = 10 * SampleRate;
        float[] noise = new float[n];
        var rng = new Random(123);
        double peak = Math.Pow(10.0, -30.0 / 20.0) * Math.Sqrt(3.0);
        for (int i = 0; i < n; i++)
        {
            noise[i] = (float)(((rng.NextDouble() * 2.0) - 1.0) * peak);
        }

        FrameFeature[] features = FrameFeatureExtractor.Extract(noise);
        VadResult vad = EnergyVad.Detect(features);
        SnrEstimate snr = SnrEstimator.Estimate(noise, features, vad.IsSpeech);

        snr.SnrDb.Should().BeLessThan(SnrEstimator.LowSnrThresholdDb);
        snr.IsLowSnr.Should().BeTrue();
        SnrEstimator.ToQualityFlags(snr).Should().Contain(QualityFlag.LowSnr);
    }

    [Fact]
    public void SnrEstimator_ClippedSignal_FlagsClipping()
    {
        float[] samples = GenerateSine(180.0, 2.0, amplitude: 0.5f);
        // Clip 1% of samples (> 0.1% threshold)
        for (int i = 0; i < samples.Length / 100; i++)
        {
            samples[i] = 0.995f;
        }

        FrameFeature[] features = FrameFeatureExtractor.Extract(samples);
        VadResult vad = EnergyVad.Detect(features);
        SnrEstimate snr = SnrEstimator.Estimate(samples, features, vad.IsSpeech);

        snr.IsClipping.Should().BeTrue();
        SnrEstimator.ToQualityFlags(snr).Should().Contain(QualityFlag.Clipping);
    }

    [Fact]
    public void AcousticAnalyzer_PitchSpikeAboveBaseline_EmitsVocalPitchCue()
    {
        // 45 s audio: 0..38 s steady 150 Hz, 38..41 s elevated 240 Hz, 41..45 s steady 150 Hz
        int totalSamples = 45 * SampleRate;
        float[] samples = new float[totalSamples];
        var rng = new Random(7);

        // Put a 5 s quiet lead-out so noise floor p10 is clean
        for (int i = 0; i < totalSamples; i++)
        {
            double t = i / (double)SampleRate;
            if (t >= 41.0)
            {
                samples[i] = (float)(((rng.NextDouble() * 2.0) - 1.0) * 0.001);
                continue;
            }

            double freq = t is >= 38.0 and < 40.5 ? 240.0 : 150.0;
            samples[i] = (float)(0.35 * Math.Sin(2.0 * Math.PI * freq * t));
        }

        AcousticAnalysis analysis = AcousticAnalyzer.AnalyzeSamples(samples, CreateEmptyTranscript(), CreateDefaultSettings());

        analysis.Baseline.F0MedianHz.Should().BeApproximately(150.0, 3.0);
        List<Cue> pitchCues = analysis.Cues.Where(c => c.Category == CueCategory.VocalPitch).ToList();
        pitchCues.Should().NotBeEmpty();
        pitchCues.Should().Contain(c => c.StartSec >= 37.0 && c.EndSec <= 41.5);
    }

    [Fact]
    public void AcousticAnalyzer_SilentAudio_FlagsNoSpeechAndReturnsNoCues()
    {
        float[] silence = new float[10 * SampleRate];
        AcousticAnalysis analysis = AcousticAnalyzer.AnalyzeSamples(silence, CreateEmptyTranscript(), CreateDefaultSettings());

        analysis.Quality.Should().Contain(QualityFlag.NoSpeech);
        analysis.Cues.Should().BeEmpty();
    }

    [Fact]
    public void AcousticAnalyzer_TwoDistinctPitchClusters_FlagsMultipleSpeakersSuspected()
    {
        // 60 s: 0..30 s at 120 Hz (speaker A), 30..54 s at 220 Hz (speaker B), 54..60 s quiet
        int n = 60 * SampleRate;
        float[] samples = new float[n];
        var rng = new Random(99);
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)SampleRate;
            if (t >= 54.0)
            {
                samples[i] = (float)(((rng.NextDouble() * 2.0) - 1.0) * 0.001);
                continue;
            }

            double freq = t < 30.0 ? 120.0 : 220.0;
            samples[i] = (float)(0.35 * Math.Sin(2.0 * Math.PI * freq * t));
        }

        AcousticAnalysis analysis = AcousticAnalyzer.AnalyzeSamples(samples, CreateEmptyTranscript(), CreateDefaultSettings());

        analysis.Quality.Should().Contain(QualityFlag.MultipleSpeakersSuspected);
    }

    [Fact]
    public void RobustStats_ZeroMad_UsesMadFloorWithoutExploding()
    {
        double z = RobustStats.RobustZ(value: 215.0, median: 200.0, mad: 0.0, madFloor: RobustStats.F0MadFloorHz);
        z.Should().BeApproximately(0.6745 * 15.0 / 5.0, 1e-6);
    }

    [Fact]
    public void WavReader_ReadsMono16kWavWrittenByNAudio()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"vcue-wav-{Guid.NewGuid():N}.wav");
        try
        {
            float[] expected = GenerateSine(200.0, 0.5, 0.4f);
            using (var writer = new WaveFileWriter(tmp, new WaveFormat(SampleRate, 16, 1)))
            {
                writer.WriteSamples(expected, 0, expected.Length);
            }

            float[] actual = WavReader.ReadMono16k(tmp);
            actual.Length.Should().Be(expected.Length);
            actual[100].Should().BeApproximately(expected[100], 1e-3f);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    private static float[] GenerateSine(double frequencyHz, double durationSec, float amplitude)
    {
        int n = (int)(durationSec * SampleRate);
        float[] samples = new float[n];
        for (int i = 0; i < n; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * frequencyHz * i / SampleRate));
        }

        return samples;
    }

    private static Transcript CreateEmptyTranscript() => new(
        SchemaVersion: VeritasJson.SchemaVersion,
        DetectedLanguage: LanguageCode.Bg,
        LanguageShare: new Dictionary<LanguageCode, double>(),
        CodeSwitchingDetected: false,
        ModelName: "test",
        Segments: []);

    private static AnalysisSettings CreateDefaultSettings() => new(
        LanguageMode: LanguageMode.AutoCodeSwitch,
        WhisperModel: "ggml-large-v3-turbo-q5_0.bin",
        Denoise: false,
        EnableVision: false,
        EnableLlm: false,
        BaselineSec: 30.0,
        SubjectRanges: null,
        Llm: null,
        Thresholds: new Thresholds());
}
