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

    [Fact]
    public void ResponseLatencyDetector_QuestionVsStatement_OnlyFlagsQuestionAndIgnoresInterruptions()
    {
        IReadOnlyList<SpeakerTurn> turns =
        [
            new SpeakerTurn("S1", 0.0, 3.0),
            new SpeakerTurn("S2", 4.6, 8.0),   // +1.6 s after question '?' -> CUE
            new SpeakerTurn("S1", 8.5, 11.0),
            new SpeakerTurn("S2", 12.8, 16.0), // +1.8 s after statement '.' -> NO CUE
            new SpeakerTurn("S1", 16.5, 19.0),
            new SpeakerTurn("S2", 18.7, 22.0), // -0.3 s interruption -> NO CUE
        ];

        var transcript = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.Bg,
            new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 1.0 },
            CodeSwitchingDetected: false,
            ModelName: "test",
            Segments:
            [
                new TranscriptSegment("s0001", 0.0, 3.0, "Къде бяхте вчера?", LanguageCode.Bg, 0.95f, 0.01f, [], Speaker: "S1"),
                new TranscriptSegment("s0002", 4.6, 8.0, "В офиса.", LanguageCode.Bg, 0.95f, 0.01f, [], Speaker: "S2"),
                new TranscriptSegment("s0003", 8.5, 11.0, "Разбирам, продължете.", LanguageCode.Bg, 0.95f, 0.01f, [], Speaker: "S1"),
                new TranscriptSegment("s0004", 12.8, 16.0, "След това се прибрах.", LanguageCode.Bg, 0.95f, 0.01f, [], Speaker: "S2"),
                new TranscriptSegment("s0005", 16.5, 19.0, "Сигурен ли сте?", LanguageCode.Bg, 0.95f, 0.01f, [], Speaker: "S1"),
                new TranscriptSegment("s0006", 18.7, 22.0, "Да, напълно.", LanguageCode.Bg, 0.95f, 0.01f, [], Speaker: "S2"),
            ]);

        var baseline = new BaselineStats(
            WindowStartSec: 0, WindowEndSec: 30, SpeechSec: 15, IsFallback: false,
            F0MedianHz: 140, F0MadHz: 10, RmsMedianDb: -20, RmsMadDb: 2,
            SyllablesPerSecMedian: 4.0, SyllablesPerSecMad: 0.5, PauseP95Sec: 0.5,
            BlinksPerMinute: null, HeadMotionStdDeg: null);

        IReadOnlyList<Cue> cues = ResponseLatencyDetector.Detect(
            turns,
            subjectSpeaker: "S2",
            transcript,
            frames: [],
            baseline,
            new Thresholds(),
            isLowSnr: false);

        cues.Should().HaveCount(1);
        cues[0].Category.Should().Be(CueCategory.ResponseLatency);
        cues[0].Speaker.Should().Be("S2");
        cues[0].StartSec.Should().BeApproximately(3.0, 1e-3);
        cues[0].EndSec.Should().BeApproximately(4.6, 1e-3);
        // Only 2 non-negative baseline latencies (< 3) -> confidence halved (< 0.5)
        cues[0].Confidence.Should().BeLessThan(0.5);
    }

    [Fact]
    public void ResponseLatencyDetector_RisingFinalF0_FlagsQuestionWithoutPunctuation()
    {
        IReadOnlyList<SpeakerTurn> turns =
        [
            new SpeakerTurn("S1", 0.0, 2.0),
            new SpeakerTurn("S2", 3.5, 6.0), // +1.5 s latency
        ];

        // No '?' in transcript, but rising F0 from 150 Hz to 210 Hz in final 300 ms [1.7..2.0]
        var frames = new List<AcousticFrameSample>();
        for (int i = 0; i < 200; i++)
        {
            double t = i * 0.01;
            double f0 = t < 1.85 ? 150.0 : 210.0;
            frames.Add(new AcousticFrameSample(t, t + 0.025, -20.0, f0, IsSpeech: true));
        }

        var transcript = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.En,
            new Dictionary<LanguageCode, double> { [LanguageCode.En] = 1.0 },
            CodeSwitchingDetected: false,
            ModelName: "test",
            Segments:
            [
                new TranscriptSegment("s0001", 0.0, 2.0, "You were there", LanguageCode.En, 0.90f, 0.01f, [], Speaker: "S1"),
                new TranscriptSegment("s0002", 3.5, 6.0, "Yes I was", LanguageCode.En, 0.90f, 0.01f, [], Speaker: "S2"),
            ]);

        var baseline = new BaselineStats(
            WindowStartSec: 0, WindowEndSec: 10, SpeechSec: 5, IsFallback: true,
            F0MedianHz: 140, F0MadHz: 10, RmsMedianDb: -20, RmsMadDb: 2,
            SyllablesPerSecMedian: 4.0, SyllablesPerSecMad: 0.5, PauseP95Sec: 0.5,
            BlinksPerMinute: null, HeadMotionStdDeg: null);

        IReadOnlyList<Cue> cues = ResponseLatencyDetector.Detect(
            turns, "S2", transcript, frames, baseline, new Thresholds(), isLowSnr: false);

        cues.Should().HaveCount(1);
        cues[0].Category.Should().Be(CueCategory.ResponseLatency);
        cues[0].Evidence[0].Metrics!["questionByRisingF0"].Should().Be(1.0);
    }

    [Fact]
    public void AcousticAnalyzer_WithDiarization_CuesFallOnlyInsideSubjectTurns()
    {
        // 60 s clip:
        // S2 (subject): [0..40s] at 150 Hz steady, [50..60s] at 150 Hz steady (no deviation)
        // S1 (interviewer): [40..50s] at 320 Hz (huge pitch difference from S2!)
        int totalSamples = 60 * SampleRate;
        var samples = new float[totalSamples];
        for (int i = 0; i < totalSamples; i++)
        {
            double t = i / (double)SampleRate;
            double freq = (t >= 40.0 && t < 50.0) ? 320.0 : 150.0;
            samples[i] = (float)(0.35 * Math.Sin(2.0 * Math.PI * freq * t));
        }

        var diarization = new DiarizationResult(
            SchemaVersion: VeritasJson.SchemaVersion,
            Enabled: true,
            NumSpeakers: 2,
            NumSpeakersWasGiven: false,
            SubjectSpeaker: "S2",
            Speakers:
            [
                new SpeakerInfo("S2", null, 50.0, 2, 150.0),
                new SpeakerInfo("S1", null, 10.0, 1, 320.0),
            ],
            Turns:
            [
                new SpeakerTurn("S2", 0.0, 40.0),
                new SpeakerTurn("S1", 40.0, 50.0),
                new SpeakerTurn("S2", 50.0, 60.0),
            ],
            OverlapSec: 0.0,
            Quality: [QualityFlag.Ok]);

        AcousticAnalysis analysis = AcousticAnalyzer.AnalyzeSamples(
            samples,
            CreateEmptyTranscript(),
            CreateDefaultSettings(),
            diarization);

        // S1's 320 Hz turn [40..50s] must NEVER trigger pitch cues for S2
        analysis.Cues.Should().NotContain(c => c.StartSec >= 40.0 && c.EndSec <= 50.0);
        // When diarization is enabled, fallback MultipleSpeakersSuspected heuristic must NOT fire
        analysis.Quality.Should().NotContain(QualityFlag.MultipleSpeakersSuspected);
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

    [Fact]
    public void SpeechRateAnalyzer_SkipsPartialEndWindows_WindowsPastLastWord_AndRatesOverNineSylPerSec()
    {
        // Media is 12.0 s, last word ends at 10.0 s:
        // - Windows [6..11], [7..12], [8..12] extend past lastWordEnd (10.0) or are < 5 s => must be skipped.
        // - In [0..5] we place 20 syllables across 5.0 s of speech => 4.0 syl/s (valid).
        // - In [5..10] we place 60 syllables across 5.0 s of speech => 12.0 syl/s (> 9.0 ASR artifact => dropped & logged).
        var words = new List<TranscriptWord>();
        for (int i = 0; i < 10; i++)
        {
            // "mama" = 2 syllables => 10 * 2 = 20 syllables in [0..5]
            words.Add(new TranscriptWord($"s0001w{i + 1:000}", "mama", i * 0.5, (i + 1) * 0.5, 0.95f));
        }

        for (int i = 0; i < 10; i++)
        {
            // "университетите" = 6 syllables => 10 * 6 = 60 syllables in [5..10] => 12 syl/s
            words.Add(new TranscriptWord($"s0001w{i + 11:000}", "университетите", 5.0 + (i * 0.5), 5.0 + ((i + 1) * 0.5), 0.95f));
        }

        var transcript = new Transcript(
            VeritasJson.SchemaVersion,
            LanguageCode.Bg,
            new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 1.0 },
            false,
            "test",
            [new TranscriptSegment("s0001", 0.0, 10.0, "test", LanguageCode.Bg, 0.95f, 0.01f, words, "S1")]);

        int frameCount = 1200; // 12.0 s at 10 ms hop
        var frames = new FrameFeature[frameCount];
        var isSpeech = new bool[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            frames[i] = new FrameFeature(i, i * 0.01, (i * 0.01) + 0.025, -20.0, 0.05);
            isSpeech[i] = i < 1000; // speech during [0..10]
        }

        var debugMessages = new List<string>();
        IReadOnlyList<SpeechRateSample> samples = SpeechRateAnalyzer.Analyze(
            transcript,
            frames,
            isSpeech,
            totalDurationSec: 12.0,
            debugLog: debugMessages.Add);

        samples.Should().NotBeEmpty();
        samples.Should().OnlyContain(s => Math.Abs((s.EndSec - s.StartSec) - 5.0) < 1e-6, "all windows must be full 5 s");
        samples.Should().OnlyContain(s => s.EndSec <= 10.0 + 1e-6, "no window may extend past the last word");
        samples.Should().OnlyContain(s => s.SyllablesPerSec <= SpeechRateAnalyzer.MaxPlausibleSyllablesPerSec,
            "rates > 9 syl/s must be dropped as ASR-timing artifacts");
        debugMessages.Should().Contain(m => m.Contains("ASR-timing artifact", StringComparison.Ordinal));
    }

    [Fact]
    public void AcousticCueDetector_UnderBgCulture_FormatsExplanationsWithDotDecimals()
    {
        System.Globalization.CultureInfo originalCulture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo originalUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            var bgCulture = new System.Globalization.CultureInfo("bg-BG");
            System.Globalization.CultureInfo.CurrentCulture = bgCulture;
            System.Globalization.CultureInfo.CurrentUICulture = bgCulture;

            var frames = new List<AcousticFrameSample>();
            for (int i = 0; i < 4000; i++) // 40 s at 10 ms hop
            {
                double start = i * 0.01;
                double f0 = start is >= 32.0 and < 36.0 ? 245.5 : 145.2;
                double rms = start is >= 32.0 and < 36.0 ? -12.3 : -24.6;
                frames.Add(new AcousticFrameSample(start, start + 0.025, rms, f0, IsSpeech: true));
            }

            var rateWindows = new List<SpeechRateSample>
            {
                new(0.0, 5.0, 4.10, 4.5),
                new(31.0, 36.0, 2.25, 4.5),
            };
            var pauses = new List<PauseSample>
            {
                new(36.0, 37.85, 1.85, "s0001"),
            };

            var baseline = new BaselineStats(0, 30, 30, false, 145.2, 8.0, -24.6, 2.0, 4.10, 0.30, 0.55, null, null);
            var snr = new SnrEstimate(22.0, -24.0, -46.0, 0.0, IsLowSnr: false, IsClipping: false);
            Transcript transcript = CreateEmptyTranscript();
            AnalysisSettings settings = CreateDefaultSettings();

            AcousticDetectionOutput output = AcousticCueDetector.Detect(
                frames,
                rateWindows,
                pauses,
                baseline,
                snr,
                transcript,
                settings,
                totalDurationSec: 40.0);

            output.Cues.Should().NotBeEmpty();
            output.Cues.Should().AllSatisfy(c =>
            {
                c.Explanation.Should().MatchRegex(@"\d+\.\d+", "explanations must use '.' as decimal separator");
                c.Explanation.Should().NotMatchRegex(@"\d+,\d+", "explanations must not use ',' as decimal separator under bg-BG");
            });
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = originalCulture;
            System.Globalization.CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void ResolveEffectiveSubjectRanges_ManualRangesOverrideDiarizationAndServeAsFallback()
    {
        var diarization = new DiarizationResult(
            SchemaVersion: "1.0",
            Enabled: true,
            NumSpeakers: 2,
            NumSpeakersWasGiven: false,
            SubjectSpeaker: "S1",
            Speakers:
            [
                new SpeakerInfo("S1", null, 20.0, 1, 140.0),
                new SpeakerInfo("S2", null, 15.0, 1, 210.0),
            ],
            Turns:
            [
                new SpeakerTurn("S1", 0.0, 20.0),
                new SpeakerTurn("S2", 25.0, 40.0),
            ],
            OverlapSec: 0.0,
            Quality: [QualityFlag.Ok]);

        // Without manual ranges -> falls back to diarization's subject turns
        IReadOnlyList<TimeRange>? autoRanges = AcousticAnalyzer.ResolveEffectiveSubjectRanges(diarization, null);
        autoRanges.Should().ContainSingle().Which.Should().Be(new TimeRange(0.0, 20.0));

        // With manual ranges -> overrides diarization (even covering S2's turn)
        IReadOnlyList<TimeRange> manual = [new TimeRange(25.0, 40.0)];
        IReadOnlyList<TimeRange>? overrideRanges = AcousticAnalyzer.ResolveEffectiveSubjectRanges(diarization, manual);
        overrideRanges.Should().ContainSingle().Which.Should().Be(new TimeRange(25.0, 40.0));

        // With diarization disabled -> uses manual ranges as fallback
        IReadOnlyList<TimeRange>? fallbackRanges = AcousticAnalyzer.ResolveEffectiveSubjectRanges(
            diarization with { Enabled = false },
            manual);
        fallbackRanges.Should().ContainSingle().Which.Should().Be(new TimeRange(25.0, 40.0));
    }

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
