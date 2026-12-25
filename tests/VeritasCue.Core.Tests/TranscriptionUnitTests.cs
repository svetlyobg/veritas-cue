using FluentAssertions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Text;
using VeritasCue.Transcription;
using Xunit;

namespace VeritasCue.Core.Tests;

public sealed class TranscriptionUnitTests
{
    [Fact]
    public void WordAssembler_AssemblesMultiTokenBulgarianWords()
    {
        var tokens = new List<TokenSlice>
        {
            new("[_BEG_]", 0.0, 0.0, 1.0f),
            new(" Доб", 0.0, 0.2, 0.90f),
            new("ър", 0.2, 0.41, 0.94f),
            new(" ден,", 0.42, 0.80, 0.96f),
            new(" благодаря.", 0.85, 1.50, 0.98f),
        };

        WordAssemblyResult result = WordAssembler.Assemble(
            "s0001",
            "Добър ден, благодаря.",
            segmentStartSec: 0.0,
            segmentEndSec: 1.50,
            segmentAvgProbability: 0.95f,
            tokens);

        result.UsedUtf8Fallback.Should().BeFalse();
        result.Words.Should().HaveCount(3);
        result.Words[0].Id.Should().Be("s0001w001");
        result.Words[0].Text.Should().Be("Добър");
        result.Words[0].StartSec.Should().Be(0.0);
        result.Words[0].EndSec.Should().Be(0.41);
        result.Words[0].Probability.Should().BeApproximately(0.92f, 0.001f);

        result.Words[1].Id.Should().Be("s0001w002");
        result.Words[1].Text.Should().Be("ден,");
        result.Words[2].Id.Should().Be("s0001w003");
        result.Words[2].Text.Should().Be("благодаря.");
    }

    [Fact]
    public void WordAssembler_FallsBackProportionally_WhenTokenContainsUtf8ReplacementChar()
    {
        // Simulates a split multi-byte Cyrillic BPE token emitting U+FFFD (SPEC §6.4)
        var brokenTokens = new List<TokenSlice>
        {
            new(" Доб\uFFFD", 0.0, 0.2, 0.85f),
            new("\uFFFDр", 0.2, 0.4, 0.80f),
            new(" ден", 0.4, 0.8, 0.90f),
        };

        WordAssemblyResult result = WordAssembler.Assemble(
            "s0001",
            "Добър ден",
            segmentStartSec: 1.0,
            segmentEndSec: 2.6,
            segmentAvgProbability: 0.91f,
            brokenTokens);

        result.UsedUtf8Fallback.Should().BeTrue();
        result.Words.Should().HaveCount(2);
        result.Words[0].Text.Should().Be("Добър");
        result.Words[0].StartSec.Should().Be(1.0);
        result.Words[0].EndSec.Should().Be(2.0); // 5 / (5 + 3) * 1.6 = 1.0
        result.Words[0].Probability.Should().Be(0.91f);

        result.Words[1].Text.Should().Be("ден");
        result.Words[1].StartSec.Should().Be(2.0);
        result.Words[1].EndSec.Should().Be(2.6);
        result.Words[1].Probability.Should().Be(0.91f);
    }

    [Theory]
    [InlineData("Добър ден, благодаря за поканата.", LanguageCode.Bg)]
    [InlineData("Good morning, thank you for having me.", LanguageCode.En)]
    [InlineData("12345 !!!", LanguageCode.Unknown)]
    [InlineData("hello здравей", LanguageCode.Unknown)]
    public void LanguageHeuristics_DetectByScriptRatio_WorksForBgAndEn(string text, LanguageCode expected)
    {
        LanguageHeuristics.DetectByScriptRatio(text).Should().Be(expected);
    }

    [Theory]
    [InlineData("Добър", LanguageCode.Bg, 2)]
    [InlineData("интервю", LanguageCode.Bg, 3)]
    [InlineData("table", LanguageCode.En, 2)]
    [InlineData("make", LanguageCode.En, 1)]
    [InlineData("information", LanguageCode.En, 4)]
    public void LanguageHeuristics_EstimateSyllables_ReturnsExpectedCount(string word, LanguageCode lang, int expected)
    {
        LanguageHeuristics.EstimateSyllables(word, lang).Should().Be(expected);
    }

    [Fact]
    public void TextNormalizer_NormalizesForMatching()
    {
        string normalized = TextNormalizer.NormalizeForMatching("  Доколкото си спомням,   може би! ");
        normalized.Should().Be("доколкото си спомням може би");
    }

    [Fact]
    public void LanguageDetector_SplitIntoPauseChunks_SplitsLongAudioAtPause()
    {
        // 40 seconds at 16 kHz: speech [0..18s], silence [18..19s], speech [19..40s]
        int sr = LanguageDetector.SampleRate;
        float[] samples = new float[sr * 40];
        for (int i = 0; i < samples.Length; i++)
        {
            double t = (double)i / sr;
            if (t < 18.0 || t > 19.0)
            {
                samples[i] = 0.2f * MathF.Sin(2f * MathF.PI * 300f * (float)t);
            }
        }

        IReadOnlyList<AudioChunk> chunks = LanguageDetector.SplitIntoPauseChunks(samples);
        chunks.Should().HaveCount(2);
        chunks[0].EndSec.Should().BeInRange(18.0, 19.0);
        chunks[1].StartSec.Should().Be(chunks[0].EndSec);
        chunks[1].EndSec.Should().BeApproximately(40.0, 0.01);
    }

    [Fact]
    public void SrtWriter_FormatsSegmentsWithValidTimestamps()
    {
        var transcript = new Transcript(
            "1.0",
            LanguageCode.Bg,
            new Dictionary<LanguageCode, double> { [LanguageCode.Bg] = 1.0 },
            false,
            "ggml-large-v3-turbo-q5_0.bin",
            [
                new TranscriptSegment("s0001", 0.5, 4.325, "Добър ден.", LanguageCode.Bg, 0.95f, 0.01f, []),
                new TranscriptSegment("s0002", 65.1, 70.0, "Благодаря.", LanguageCode.Bg, 0.93f, 0.02f, []),
            ]);

        string srt = SrtWriter.Format(transcript);
        srt.Should().Contain("1\r\n00:00:00,500 --> 00:00:04,325\r\nДобър ден.\r\n\r\n");
        srt.Should().Contain("2\r\n00:01:05,100 --> 00:01:10,000\r\nБлагодаря.\r\n\r\n");
        srt.Replace("\r\n", string.Empty, StringComparison.Ordinal).Should().NotContain("\n", "SRT must use CRLF line endings");
    }
}
