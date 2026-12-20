using System.Text;
using VeritasCue.Core.Models;
using VeritasCue.Core.Text;

namespace VeritasCue.Transcription;

public sealed record TokenSlice(string Text, double StartSec, double EndSec, float Probability);

public sealed record WordAssemblyResult(
    IReadOnlyList<TranscriptWord> Words,
    bool UsedUtf8Fallback);

public static class WordAssembler
{
    public const char ReplacementChar = '\uFFFD';

    /// <summary>
    /// Assembles word-level timestamps from Whisper BPE tokens with UTF-8 integrity check (SPEC §6.4).
    /// If any token or assembled word contains U+FFFD, falls back to segment text and distributes
    /// timestamps proportionally by character count across whitespace-split words.
    /// </summary>
    public static WordAssemblyResult Assemble(
        string segmentId,
        string segmentText,
        double segmentStartSec,
        double segmentEndSec,
        float segmentAvgProbability,
        IReadOnlyList<TokenSlice>? tokens)
    {
        string normalizedSegmentText = TextNormalizer.NormalizeNfc(segmentText).Trim();
        if (string.IsNullOrWhiteSpace(normalizedSegmentText))
        {
            return new WordAssemblyResult([], UsedUtf8Fallback: false);
        }

        if (tokens is null || tokens.Count == 0)
        {
            return new WordAssemblyResult(
                DistributeProportionally(segmentId, normalizedSegmentText, segmentStartSec, segmentEndSec, segmentAvgProbability),
                UsedUtf8Fallback: false);
        }

        // Check if any non-special token contains U+FFFD (split multi-byte UTF-8 sequence)
        foreach (TokenSlice tok in tokens)
        {
            if (IsSpecialToken(tok.Text))
            {
                continue;
            }

            if (tok.Text.Contains(ReplacementChar))
            {
                return new WordAssemblyResult(
                    DistributeProportionally(segmentId, normalizedSegmentText, segmentStartSec, segmentEndSec, segmentAvgProbability),
                    UsedUtf8Fallback: true);
            }
        }

        var assembled = new List<TranscriptWord>();
        var currentText = new StringBuilder();
        double wordStart = 0;
        double wordEnd = 0;
        double probSum = 0;
        int tokenCountInWord = 0;

        void FlushWord()
        {
            if (currentText.Length == 0)
            {
                return;
            }

            string text = TextNormalizer.NormalizeNfc(currentText.ToString()).Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                double start = Math.Clamp(wordStart, segmentStartSec, segmentEndSec);
                double end = Math.Clamp(Math.Max(start, wordEnd), segmentStartSec, segmentEndSec);
                float avgProb = tokenCountInWord > 0
                    ? (float)Math.Clamp(probSum / tokenCountInWord, 0.0, 1.0)
                    : segmentAvgProbability;

                int idx = assembled.Count + 1;
                assembled.Add(new TranscriptWord(
                    Id: $"{segmentId}w{idx:D3}",
                    Text: text,
                    StartSec: Math.Round(start, 3),
                    EndSec: Math.Round(end, 3),
                    Probability: avgProb));
            }

            currentText.Clear();
            probSum = 0;
            tokenCountInWord = 0;
        }

        foreach (TokenSlice tok in tokens)
        {
            if (string.IsNullOrEmpty(tok.Text) || IsSpecialToken(tok.Text))
            {
                continue;
            }

            // Whisper tokens starting with whitespace begin a new word
            if (char.IsWhiteSpace(tok.Text[0]) && currentText.Length > 0)
            {
                FlushWord();
            }

            string piece = tok.Text.TrimStart();
            if (piece.Length == 0)
            {
                continue;
            }

            // If token itself contains internal whitespace, flush split parts
            if (piece.Any(char.IsWhiteSpace))
            {
                string[] parts = piece.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    if (i > 0)
                    {
                        FlushWord();
                    }

                    if (currentText.Length == 0)
                    {
                        wordStart = tok.StartSec;
                    }
                    currentText.Append(parts[i]);
                    wordEnd = tok.EndSec;
                    probSum += tok.Probability;
                    tokenCountInWord++;
                }
            }
            else
            {
                if (currentText.Length == 0)
                {
                    wordStart = tok.StartSec;
                }
                currentText.Append(piece);
                wordEnd = tok.EndSec;
                probSum += tok.Probability;
                tokenCountInWord++;
            }
        }

        FlushWord();

        if (assembled.Count == 0 || assembled.Any(w => w.Text.Contains(ReplacementChar)))
        {
            return new WordAssemblyResult(
                DistributeProportionally(segmentId, normalizedSegmentText, segmentStartSec, segmentEndSec, segmentAvgProbability),
                UsedUtf8Fallback: true);
        }

        return new WordAssemblyResult(assembled, UsedUtf8Fallback: false);
    }

    public static IReadOnlyList<TranscriptWord> DistributeProportionally(
        string segmentId,
        string segmentText,
        double segmentStartSec,
        double segmentEndSec,
        float probability)
    {
        string[] rawWords = segmentText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (rawWords.Length == 0)
        {
            return [];
        }

        int totalChars = rawWords.Sum(w => w.Length);
        if (totalChars <= 0)
        {
            return [];
        }

        double duration = Math.Max(0, segmentEndSec - segmentStartSec);
        double cursor = segmentStartSec;
        var words = new List<TranscriptWord>(rawWords.Length);

        for (int i = 0; i < rawWords.Length; i++)
        {
            string w = TextNormalizer.NormalizeNfc(rawWords[i]);
            double share = duration * ((double)w.Length / totalChars);
            double start = cursor;
            double end = i == rawWords.Length - 1 ? segmentEndSec : start + share;
            cursor = end;

            words.Add(new TranscriptWord(
                Id: $"{segmentId}w{i + 1:D3}",
                Text: w,
                StartSec: Math.Round(start, 3),
                EndSec: Math.Round(Math.Max(start, end), 3),
                Probability: probability));
        }

        return words;
    }

    private static bool IsSpecialToken(string text)
    {
        string trimmed = text.Trim();
        return trimmed.Length >= 4 &&
               ((trimmed.StartsWith("[_", StringComparison.Ordinal) && trimmed.EndsWith(']')) ||
                (trimmed.StartsWith("<|", StringComparison.Ordinal) && trimmed.EndsWith("|>", StringComparison.Ordinal)));
    }
}
