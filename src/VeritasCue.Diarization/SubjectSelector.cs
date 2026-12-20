using VeritasCue.Core.Models;

namespace VeritasCue.Diarization;

public static class SubjectSelector
{
    private const double AmbiguityRatioMargin = 0.05;

    public sealed record SelectionResult(string SubjectSpeaker, bool IsUncertain);

    /// <summary>
    /// Selects the subject speaker: explicit <paramref name="overrideSpeaker"/> when valid,
    /// otherwise the speaker with the most speech seconds; ties broken by longest single turn,
    /// then by speaker ID.
    /// </summary>
    public static SelectionResult Select(
        IReadOnlyList<SpeakerInfo> speakers,
        IReadOnlyList<SpeakerTurn> turns,
        string? overrideSpeaker = null)
    {
        if (speakers.Count == 0)
        {
            return new SelectionResult(string.Empty, IsUncertain: true);
        }

        if (!string.IsNullOrWhiteSpace(overrideSpeaker))
        {
            string normalized = overrideSpeaker.Trim();
            SpeakerInfo? matched = speakers.FirstOrDefault(
                s => string.Equals(s.Id, normalized, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                return new SelectionResult(matched.Id, IsUncertain: false);
            }
        }

        var longestTurnBySpeaker = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (SpeakerTurn turn in turns)
        {
            double dur = Math.Max(0.0, turn.EndSec - turn.StartSec);
            if (!longestTurnBySpeaker.TryGetValue(turn.Speaker, out double prev) || dur > prev)
            {
                longestTurnBySpeaker[turn.Speaker] = dur;
            }
        }

        List<SpeakerInfo> ordered = speakers
            .OrderByDescending(s => s.TotalSpeechSec)
            .ThenByDescending(s => longestTurnBySpeaker.TryGetValue(s.Id, out double maxDur) ? maxDur : 0.0)
            .ThenBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        SpeakerInfo winner = ordered[0];
        bool uncertain = !string.IsNullOrWhiteSpace(overrideSpeaker); // override did not match any detected speaker

        if (!uncertain && ordered.Count >= 2)
        {
            double totalSpeech = ordered.Sum(s => s.TotalSpeechSec);
            if (totalSpeech > 0.0)
            {
                double topShare = winner.TotalSpeechSec / totalSpeech;
                double secondShare = ordered[1].TotalSpeechSec / totalSpeech;
                if (topShare - secondShare < AmbiguityRatioMargin)
                {
                    uncertain = true;
                }
            }
        }

        return new SelectionResult(winner.Id, uncertain);
    }
}
