using System.Text;

namespace VeritasCue.Core.Text;

public static class TextNormalizer
{
    public static string NormalizeNfc(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// NFC-normalizes, lowercases invariant, strips punctuation, and collapses whitespace (SPEC §5.5).
    /// </summary>
    public static string NormalizeForMatching(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string nfc = text.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        var sb = new StringBuilder(nfc.Length);
        bool lastWasSpace = true;

        foreach (char c in nfc)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                lastWasSpace = false;
            }
            else if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c))
            {
                if (!lastWasSpace)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }

        return sb.ToString();
    }
}
