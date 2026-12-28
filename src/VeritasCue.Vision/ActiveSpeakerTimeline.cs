using VeritasCue.Core.Models;

namespace VeritasCue.Vision;

public enum ActiveFaceBasis
{
    /// <summary>No face can be attributed to the current speech.</summary>
    None,

    /// <summary>The speaking diarized speaker is reliably linked to this face.</summary>
    SpeakerLink,

    /// <summary>No reliable link; this face has clearly the most lip motion right now.</summary>
    LipMotion,

    /// <summary>Nobody is speaking.</summary>
    Pause,
}

public sealed record ActiveFaceSpan(double StartSec, double EndSec, string? TrackId, ActiveFaceBasis Basis);

/// <summary>
/// Precomputes which face belongs to the person speaking at each moment. Computing it for the whole
/// clip up front (instead of statefully during playback) makes seeking exact and lets short flips be
/// removed without display latency. Prefers "no face" over a doubtful one.
/// </summary>
public sealed class ActiveSpeakerTimeline
{
    public const double StepSec = 0.25;
    public const double MinHoldSec = 0.7;
    public const double MaxPauseHoldSec = 2.0;
    public const double LipWindowSec = 0.5;

    /// <summary>Lip activity is relative to the track's own median, so 1.0 is that face's typical level.</summary>
    public const double MinLipActivity = 1.5;
    public const double MinLipLead = 1.4;

    /// <summary>A face counts as visible when it was sampled at most this far from the requested time.</summary>
    public const double MaxSampleDistanceSec = 0.45;

    private ActiveSpeakerTimeline(IReadOnlyList<ActiveFaceSpan> spans) => Spans = spans;

    public IReadOnlyList<ActiveFaceSpan> Spans { get; }

    public static ActiveSpeakerTimeline Build(
        IReadOnlyList<FaceTrackInfo> tracks,
        IReadOnlyList<FaceSpeakerLink> links,
        IReadOnlyList<SpeakerTurn> turns,
        double durationSec,
        IReadOnlyList<double>? shotCuts = null)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(links);
        ArgumentNullException.ThrowIfNull(turns);

        Dictionary<string, string> speakerByTrack = links
            .Where(l => l.IsReliable)
            .GroupBy(l => l.TrackId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().SpeakerId, StringComparer.Ordinal);

        var raw = new List<ActiveFaceSpan>();
        int steps = (int)Math.Ceiling(Math.Max(0.0, durationSec) / StepSec);
        for (int i = 0; i < steps; i++)
        {
            double t = i * StepSec;
            (string? trackId, ActiveFaceBasis basis) = SelectAt(t, tracks, speakerByTrack, turns, shotCuts);
            Append(raw, new ActiveFaceSpan(t, Math.Min(durationSec, t + StepSec), trackId, basis));
        }

        return new ActiveSpeakerTimeline(Smooth(raw));
    }

    public ActiveFaceSpan? At(double timeSec)
    {
        int lo = 0;
        int hi = Spans.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (timeSec < Spans[mid].StartSec)
            {
                hi = mid - 1;
            }
            else if (timeSec >= Spans[mid].EndSec)
            {
                lo = mid + 1;
            }
            else
            {
                return Spans[mid];
            }
        }

        return null;
    }

    public static FaceTrackSample? FindSample(FaceTrackInfo track, double timeSec, IReadOnlyList<double>? shotCuts = null)
    {
        ArgumentNullException.ThrowIfNull(track);
        int next = FirstSampleAtOrAfter(track.Samples, timeSec);
        FaceTrackSample? best = null;
        for (int i = Math.Max(0, next - 1); i <= next && i < track.Samples.Count; i++)
        {
            double distance = Math.Abs(track.Samples[i].TimeSec - timeSec);
            if (distance <= MaxSampleDistanceSec &&
                ShotCutDetector.IsSameShot(shotCuts, track.Samples[i].TimeSec, timeSec) &&
                (best is null || distance < Math.Abs(best.TimeSec - timeSec)))
            {
                best = track.Samples[i];
            }
        }

        return best;
    }

    private static (string? TrackId, ActiveFaceBasis Basis) SelectAt(
        double t,
        IReadOnlyList<FaceTrackInfo> tracks,
        Dictionary<string, string> speakerByTrack,
        IReadOnlyList<SpeakerTurn> turns,
        IReadOnlyList<double>? shotCuts)
    {
        List<string> speaking = turns
            .Where(turn => turn.StartSec <= t && t < turn.EndSec)
            .Select(turn => turn.Speaker)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (speaking.Count == 0)
        {
            return (null, ActiveFaceBasis.Pause);
        }

        List<(FaceTrackInfo Track, double Lip)> visible = tracks
            .Where(track => FindSample(track, t, shotCuts) is not null)
            .Select(track => (track, MeanLipActivity(track, t)))
            .OrderByDescending(v => v.Item2)
            .ToList();

        (FaceTrackInfo Track, double Lip) linked = visible.FirstOrDefault(v =>
            speakerByTrack.TryGetValue(v.Track.TrackId, out string? spk) && speaking.Contains(spk));
        if (linked.Track is not null)
        {
            return (linked.Track.TrackId, ActiveFaceBasis.SpeakerLink);
        }

        // Everyone speaking has a known face in this shot and none of those is on screen: any other face
        // would be wrong. Links from other shots say nothing about the faces here.
        bool HasKnownFaceInThisShot(string speaker) => tracks.Any(track =>
            speakerByTrack.TryGetValue(track.TrackId, out string? spk) &&
            string.Equals(spk, speaker, StringComparison.Ordinal) &&
            ShotCutDetector.IsSameShot(shotCuts, track.Samples[0].TimeSec, t));
        if (visible.Count == 0 || speaking.All(HasKnownFaceInThisShot))
        {
            return (null, ActiveFaceBasis.None);
        }

        (FaceTrackInfo top, double topLip) = visible[0];
        double secondLip = visible.Count > 1 ? visible[1].Lip : 0.0;
        bool clear = topLip >= MinLipActivity && topLip >= secondLip * MinLipLead;

        // A face known to belong to somebody who is not speaking now is never shown as the speaker.
        return clear && !speakerByTrack.ContainsKey(top.TrackId)
            ? (top.TrackId, ActiveFaceBasis.LipMotion)
            : (null, ActiveFaceBasis.None);
    }

    private static double MeanLipActivity(FaceTrackInfo track, double t)
    {
        double sum = 0.0;
        int count = 0;
        for (int i = FirstSampleAtOrAfter(track.Samples, t - LipWindowSec);
             i < track.Samples.Count && track.Samples[i].TimeSec <= t;
             i++)
        {
            if (track.Samples[i].LipActivity is double lip)
            {
                sum += lip;
                count++;
            }
        }

        return count > 0 ? sum / count : 0.0;
    }

    /// <summary>Keeps the last face through short pauses and removes selections shorter than the hold time.</summary>
    private static List<ActiveFaceSpan> Smooth(List<ActiveFaceSpan> raw)
    {
        var bridged = new List<ActiveFaceSpan>(raw.Count);
        foreach (ActiveFaceSpan span in raw)
        {
            bool shortPause = span.Basis == ActiveFaceBasis.Pause && span.EndSec - span.StartSec <= MaxPauseHoldSec;
            Append(bridged, shortPause && bridged.Count > 0
                ? span with { TrackId = bridged[^1].TrackId, Basis = bridged[^1].Basis }
                : span);
        }

        var result = new List<ActiveFaceSpan>(bridged.Count);
        foreach (ActiveFaceSpan span in bridged)
        {
            if (result.Count > 0 && span.EndSec - span.StartSec < MinHoldSec)
            {
                result[^1] = result[^1] with { EndSec = span.EndSec };
            }
            else
            {
                Append(result, span);
            }
        }

        // Only the very first span can still be too short.
        if (result.Count > 1 && result[0].EndSec - result[0].StartSec < MinHoldSec)
        {
            result[1] = result[1] with { StartSec = result[0].StartSec };
            result.RemoveAt(0);
        }

        return result;
    }

    private static void Append(List<ActiveFaceSpan> spans, ActiveFaceSpan next)
    {
        if (spans.Count > 0 && spans[^1].TrackId == next.TrackId && spans[^1].Basis == next.Basis)
        {
            spans[^1] = spans[^1] with { EndSec = next.EndSec };
        }
        else
        {
            spans.Add(next);
        }
    }

    private static int FirstSampleAtOrAfter(IReadOnlyList<FaceTrackSample> samples, double timeSec)
    {
        int lo = 0;
        int hi = samples.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (samples[mid].TimeSec < timeSec)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}
