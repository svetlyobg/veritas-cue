using VeritasCue.Core.Models;

namespace VeritasCue.Core.Text;

public static class LanguageHeuristics
{
    private const double ScriptDominanceThreshold = 0.70;

    /// <summary>
    /// Classifies text as Bg or En when Cyrillic or Latin letters exceed 70% of all letters (SPEC §6.5).
    /// </summary>
    public static LanguageCode DetectByScriptRatio(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return LanguageCode.Unknown;
        }

        int cyrillic = 0;
        int latin = 0;
        int otherLetters = 0;

        foreach (char c in text)
        {
            if (!char.IsLetter(c))
            {
                continue;
            }

            if (IsCyrillicLetter(c))
            {
                cyrillic++;
            }
            else if (IsLatinLetter(c))
            {
                latin++;
            }
            else
            {
                otherLetters++;
            }
        }

        int total = cyrillic + latin + otherLetters;
        if (total == 0)
        {
            return LanguageCode.Unknown;
        }

        double cyrRatio = (double)cyrillic / total;
        double latRatio = (double)latin / total;

        if (cyrRatio > ScriptDominanceThreshold)
        {
            return LanguageCode.Bg;
        }

        if (latRatio > ScriptDominanceThreshold)
        {
            return LanguageCode.En;
        }

        return LanguageCode.Unknown;
    }

    /// <summary>
    /// Estimates syllable count for Bulgarian or English words (SPEC §6.6).
    /// </summary>
    public static int EstimateSyllables(string word, LanguageCode language)
    {
        if (string.IsNullOrWhiteSpace(word))
        {
            return 0;
        }

        LanguageCode effectiveLang = language;
        if (effectiveLang == LanguageCode.Unknown)
        {
            effectiveLang = DetectByScriptRatio(word);
        }

        return effectiveLang == LanguageCode.Bg
            ? EstimateBulgarianSyllables(word)
            : EstimateEnglishSyllables(word);
    }

    private static int EstimateBulgarianSyllables(string word)
    {
        int vowels = 0;
        bool hasLetter = false;
        foreach (char raw in word)
        {
            if (!char.IsLetter(raw))
            {
                continue;
            }

            hasLetter = true;
            char c = char.ToLowerInvariant(raw);
            if (c is 'а' or 'ъ' or 'о' or 'у' or 'е' or 'и' or 'ю' or 'я' or 'ѝ')
            {
                vowels++;
            }
        }

        return hasLetter ? Math.Max(1, vowels) : 0;
    }

    private static int EstimateEnglishSyllables(string word)
    {
        Span<char> letters = stackalloc char[Math.Min(word.Length, 128)];
        int len = 0;
        foreach (char raw in word)
        {
            if (char.IsLetter(raw) && len < letters.Length)
            {
                letters[len++] = char.ToLowerInvariant(raw);
            }
        }

        if (len == 0)
        {
            return 0;
        }

        int groups = 0;
        bool prevVowel = false;
        for (int i = 0; i < len; i++)
        {
            bool isVowel = letters[i] is 'a' or 'e' or 'i' or 'o' or 'u' or 'y';
            if (isVowel && !prevVowel)
            {
                groups++;
            }
            prevVowel = isVowel;
        }

        // Silent trailing 'e' (except "-le" after a consonant, e.g. "table")
        if (len > 2 && letters[len - 1] == 'e')
        {
            bool endsWithConsonantLe =
                letters[len - 2] == 'l' &&
                !(letters[len - 3] is 'a' or 'e' or 'i' or 'o' or 'u' or 'y');
            if (!endsWithConsonantLe && groups > 1)
            {
                groups--;
            }
        }

        return Math.Max(1, groups);
    }

    private static bool IsCyrillicLetter(char c) =>
        (c >= '\u0400' && c <= '\u04FF') || (c >= '\u0500' && c <= '\u052F');

    private static bool IsLatinLetter(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '\u00C0' && c <= '\u024F');
}
