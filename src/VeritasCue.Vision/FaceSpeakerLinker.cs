using OpenCvSharp;
using VeritasCue.Core.Models;

namespace VeritasCue.Vision;

public sealed record FaceTrackObservation(
    double TimeSec,
    FaceBox Box,
    double? Ear,
    double? YawDeg,
    double? PitchDeg,
    double? RollDeg,
    double? GazeX,
    double? GazeY,
    string? GazeDirection,
    double? HeadMotionDeg,
    double? InnerLipAperture,
    int FrameFaceCount);

public sealed record FaceTrack(
    string TrackId,
    IReadOnlyList<FaceTrackObservation> Observations,
    double VisibleSec);

public sealed record FaceSpeakerLinkingResult(
    int FaceTrackCount,
    IReadOnlyList<FaceSpeakerLink> Links,
    IReadOnlyDictionary<string, FaceTrack> TracksById);

/// <summary>
/// Tracks multiple simultaneous faces across sampled frames using spatial IoU / center distance.
/// </summary>
public sealed class MultiFaceTracker
{
    public const double MinMatchIoU = 0.25;
    public const double MaxNormalizedCenterDistance = 0.65;
    public const double MaxTrackGapSec = 2.5;
    public const int DefaultMinTrackObservations = 10;

    private readonly List<TrackState> _tracks = [];
    private int _nextTrackNumber = 1;

    public IReadOnlyList<(string TrackId, DetectedFace Face)> MatchFrame(
        IReadOnlyList<DetectedFace> faces,
        double timeSec)
    {
        if (faces.Count == 0)
        {
            return [];
        }

        var assigned = new List<(string TrackId, DetectedFace Face)>(faces.Count);
        var usedTrackIndices = new HashSet<int>();
        var usedFaceIndices = new HashSet<int>();

        // Score all (activeTrack, face) candidate pairs and assign greedily by highest affinity.
        var candidates = new List<(int TrackIdx, int FaceIdx, double Score)>();
        for (int ti = 0; ti < _tracks.Count; ti++)
        {
            TrackState trk = _tracks[ti];
            if (timeSec - trk.LastSeenSec > MaxTrackGapSec)
            {
                continue;
            }

            for (int fi = 0; fi < faces.Count; fi++)
            {
                double iou = SubjectFaceTracker.ComputeIoU(trk.LastBox, faces[fi].Box);
                double normDist = ComputeNormalizedCenterDistance(trk.LastBox, faces[fi].Box);
                if (iou >= MinMatchIoU || normDist <= MaxNormalizedCenterDistance)
                {
                    double score = (iou * 2.0) + Math.Max(0.0, 1.0 - normDist);
                    candidates.Add((ti, fi, score));
                }
            }
        }

        foreach ((int ti, int fi, _) in candidates.OrderByDescending(c => c.Score))
        {
            if (usedTrackIndices.Contains(ti) || usedFaceIndices.Contains(fi))
            {
                continue;
            }

            usedTrackIndices.Add(ti);
            usedFaceIndices.Add(fi);
            TrackState trk = _tracks[ti];
            trk.LastBox = faces[fi].Box;
            trk.LastSeenSec = timeSec;
            assigned.Add((trk.TrackId, faces[fi]));
        }

        // Start new tracks for unmatched faces.
        for (int fi = 0; fi < faces.Count; fi++)
        {
            if (usedFaceIndices.Contains(fi))
            {
                continue;
            }

            string id = FormattableString.Invariant($"F{_nextTrackNumber++}");
            var trk = new TrackState(id, faces[fi].Box, timeSec);
            _tracks.Add(trk);
            assigned.Add((id, faces[fi]));
        }

        return assigned;
    }

    public void RecordObservation(string trackId, FaceTrackObservation observation, HeadPose? currentPose)
    {
        TrackState? trk = _tracks.FirstOrDefault(t => string.Equals(t.TrackId, trackId, StringComparison.Ordinal));
        if (trk is null)
        {
            return;
        }

        trk.Observations.Add(observation);
        trk.LastPose = currentPose;
    }

    public HeadPose? GetPreviousPose(string trackId)
    {
        TrackState? trk = _tracks.FirstOrDefault(t => string.Equals(t.TrackId, trackId, StringComparison.Ordinal));
        return trk?.LastPose;
    }

    public IReadOnlyList<FaceTrack> BuildTracks(double sampleStepSec, int minObservations = DefaultMinTrackObservations)
    {
        double step = Math.Max(0.05, sampleStepSec);
        var result = new List<FaceTrack>();
        foreach (TrackState trk in _tracks)
        {
            if (trk.Observations.Count < minObservations)
            {
                continue;
            }

            double visibleSec = Math.Round(trk.Observations.Count * step, 2);
            result.Add(new FaceTrack(trk.TrackId, trk.Observations, visibleSec));
        }

        return result;
    }

    private static double ComputeNormalizedCenterDistance(FaceBox a, FaceBox b)
    {
        double ax = a.X + (0.5 * a.Width);
        double ay = a.Y + (0.5 * a.Height);
        double bx = b.X + (0.5 * b.Width);
        double by = b.Y + (0.5 * b.Height);
        double dist = Math.Sqrt(((ax - bx) * (ax - bx)) + ((ay - by) * (ay - by)));
        double scale = Math.Max(1.0, 0.5 * (Math.Max(a.Width, a.Height) + Math.Max(b.Width, b.Height)));
        return dist / scale;
    }

    private sealed class TrackState(string trackId, FaceBox lastBox, double lastSeenSec)
    {
        public string TrackId { get; } = trackId;
        public FaceBox LastBox { get; set; } = lastBox;
        public double LastSeenSec { get; set; } = lastSeenSec;
        public HeadPose? LastPose { get; set; }
        public List<FaceTrackObservation> Observations { get; } = [];
    }
}

/// <summary>
/// Active-speaker face↔speaker linking via inner-lip aperture variance correlated with
/// diarized speaker speech segments (SPEC §7 M9 item 3).
/// </summary>
public static class FaceSpeakerLinker
{
    public const double MotionWindowHalfSec = 0.5;
    public const int MinWindowSamples = 3;
    public const int MinCorrelationSamples = 10;
    public const double MinSpeakerSpeechSec = 2.0;
    public const double MinCorrelation = 0.15;
    public const double MinCorrelationMargin = 0.05;

    /// <summary>
    /// Computes normalized inner-lip aperture from iBUG 68-point facial landmarks (indices 60..67).
    /// Returns mean vertical inner-lip opening divided by horizontal mouth width (scale-invariant).
    /// </summary>
    public static double? ComputeInnerLipAperture(Point2f[]? landmarks)
    {
        if (landmarks is null || landmarks.Length < 68)
        {
            return null;
        }

        double v1 = Distance(landmarks[61], landmarks[67]);
        double v2 = Distance(landmarks[62], landmarks[66]);
        double v3 = Distance(landmarks[63], landmarks[65]);
        double vertical = (v1 + v2 + v3) / 3.0;

        double horizontal = Distance(landmarks[60], landmarks[64]);
        if (horizontal < 1e-3)
        {
            horizontal = Distance(landmarks[48], landmarks[54]);
        }

        if (horizontal < 1e-3)
        {
            return null;
        }

        return vertical / horizontal;
    }

    /// <summary>
    /// Computes local inner-lip aperture standard deviation (sqrt of variance) in a sliding
    /// <c>±MotionWindowHalfSec</c> window around each observation.
    /// </summary>
    public static IReadOnlyList<(double TimeSec, double Motion)> ComputeLipMotionSeries(
        IReadOnlyList<FaceTrackObservation> observations,
        double halfWindowSec = MotionWindowHalfSec)
    {
        if (observations.Count < MinWindowSamples)
        {
            return [];
        }

        var valid = observations
            .Where(o => o.InnerLipAperture.HasValue && double.IsFinite(o.InnerLipAperture.Value))
            .OrderBy(o => o.TimeSec)
            .ToList();

        if (valid.Count < MinWindowSamples)
        {
            return [];
        }

        var motion = new List<(double TimeSec, double Motion)>(valid.Count);
        int left = 0;
        int right = 0;

        for (int i = 0; i < valid.Count; i++)
        {
            double t = valid[i].TimeSec;
            while (left < valid.Count && valid[left].TimeSec < t - halfWindowSec - 1e-6)
            {
                left++;
            }

            while (right < valid.Count && valid[right].TimeSec <= t + halfWindowSec + 1e-6)
            {
                right++;
            }

            int count = right - left;
            if (count < MinWindowSamples)
            {
                continue;
            }

            double sum = 0.0;
            for (int j = left; j < right; j++)
            {
                sum += valid[j].InnerLipAperture!.Value;
            }

            double mean = sum / count;
            double varSum = 0.0;
            for (int j = left; j < right; j++)
            {
                double diff = valid[j].InnerLipAperture!.Value - mean;
                varSum += diff * diff;
            }

            double std = Math.Sqrt(varSum / count);
            motion.Add((t, std));
        }

        return motion;
    }

    /// <summary>
    /// Correlates each face track's lip-motion series with each diarized speaker's speech segments
    /// and performs unambiguous one-to-one assignment. Ambiguous or low-correlation tracks are left unlinked.
    /// </summary>
    public static FaceSpeakerLinkingResult Link(
        IReadOnlyList<FaceTrack> tracks,
        IReadOnlyList<SpeakerTurn> speakerTurns,
        double minCorrelation = MinCorrelation,
        double minMargin = MinCorrelationMargin)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(speakerTurns);

        var tracksById = tracks.ToDictionary(t => t.TrackId, StringComparer.Ordinal);
        if (tracks.Count == 0 || speakerTurns.Count == 0)
        {
            return new FaceSpeakerLinkingResult(tracks.Count, [], tracksById);
        }

        // Group turns by speaker and keep speakers with meaningful speech duration.
        var turnsBySpeaker = speakerTurns
            .Where(t => !string.IsNullOrWhiteSpace(t.Speaker) && t.EndSec > t.StartSec)
            .GroupBy(t => t.Speaker, StringComparer.Ordinal)
            .Where(g => g.Sum(t => t.EndSec - t.StartSec) >= MinSpeakerSpeechSec)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(t => t.StartSec).ToList(),
                StringComparer.Ordinal);

        if (turnsBySpeaker.Count == 0)
        {
            return new FaceSpeakerLinkingResult(tracks.Count, [], tracksById);
        }

        List<string> speakers = turnsBySpeaker.Keys.OrderBy(s => s, StringComparer.Ordinal).ToList();

        // Compute correlation matrix r(track, speaker).
        var clearCandidates = new List<(FaceTrack Track, string Speaker, double Correlation, int SampleCount)>();

        foreach (FaceTrack track in tracks)
        {
            IReadOnlyList<(double TimeSec, double Motion)> motionSeries = ComputeLipMotionSeries(track.Observations);
            if (motionSeries.Count < MinCorrelationSamples)
            {
                continue;
            }

            // Precompute how many speakers are active at each motion timestamp so overlap frames can be filtered when possible.
            var activeSpeakersPerSample = new List<string>[motionSeries.Count];
            for (int i = 0; i < motionSeries.Count; i++)
            {
                double t = motionSeries[i].TimeSec;
                var active = new List<string>(2);
                foreach (string spk in speakers)
                {
                    if (IsSpeakerActiveAt(turnsBySpeaker[spk], t))
                    {
                        active.Add(spk);
                    }
                }

                activeSpeakersPerSample[i] = active;
            }

            var scoresForTrack = new List<(string Speaker, double R, int Count)>(speakers.Count);
            foreach (string spk in speakers)
            {
                // Prefer non-overlap samples if enough exist; otherwise use all samples.
                (double r, int n) = ComputeTrackSpeakerCorrelation(motionSeries, activeSpeakersPerSample, spk, excludeOverlap: true);
                if (n < MinCorrelationSamples || double.IsNaN(r))
                {
                    (r, n) = ComputeTrackSpeakerCorrelation(motionSeries, activeSpeakersPerSample, spk, excludeOverlap: false);
                }

                if (n >= MinCorrelationSamples && double.IsFinite(r))
                {
                    scoresForTrack.Add((spk, r, n));
                }
            }

            if (scoresForTrack.Count == 0)
            {
                continue;
            }

            scoresForTrack.Sort((a, b) => b.R.CompareTo(a.R));
            (string bestSpk, double bestR, int bestN) = scoresForTrack[0];
            double secondR = scoresForTrack.Count > 1 ? scoresForTrack[1].R : double.NegativeInfinity;

            bool hasClearMargin = scoresForTrack.Count == 1 || (bestR - Math.Max(0.0, secondR)) >= minMargin;
            if (bestR >= minCorrelation && hasClearMargin)
            {
                clearCandidates.Add((track, bestSpk, bestR, bestN));
            }
        }

        // One-to-one greedy assignment by highest correlation.
        var assignedTracks = new HashSet<string>(StringComparer.Ordinal);
        var assignedSpeakers = new HashSet<string>(StringComparer.Ordinal);
        var links = new List<FaceSpeakerLink>();

        foreach (var cand in clearCandidates.OrderByDescending(c => c.Correlation))
        {
            if (assignedTracks.Contains(cand.Track.TrackId) || assignedSpeakers.Contains(cand.Speaker))
            {
                continue;
            }

            assignedTracks.Add(cand.Track.TrackId);
            assignedSpeakers.Add(cand.Speaker);
            links.Add(new FaceSpeakerLink(
                TrackId: cand.Track.TrackId,
                SpeakerId: cand.Speaker,
                Correlation: Math.Round(cand.Correlation, 4),
                SampleCount: cand.SampleCount,
                VisibleSec: cand.Track.VisibleSec));
        }

        return new FaceSpeakerLinkingResult(tracks.Count, links, tracksById);
    }

    private static (double R, int Count) ComputeTrackSpeakerCorrelation(
        IReadOnlyList<(double TimeSec, double Motion)> motionSeries,
        List<string>[] activeSpeakersPerSample,
        string targetSpeaker,
        bool excludeOverlap)
    {
        var xs = new List<double>(motionSeries.Count);
        var ys = new List<double>(motionSeries.Count);
        int activeCount = 0;

        for (int i = 0; i < motionSeries.Count; i++)
        {
            List<string> active = activeSpeakersPerSample[i];
            if (excludeOverlap && active.Count > 1)
            {
                continue;
            }

            bool isActive = active.Contains(targetSpeaker);
            if (isActive)
            {
                activeCount++;
            }

            xs.Add(motionSeries[i].Motion);
            ys.Add(isActive ? 1.0 : 0.0);
        }

        int n = xs.Count;
        int inactiveCount = n - activeCount;
        if (n < MinCorrelationSamples || activeCount < 2 || inactiveCount < 2)
        {
            return (double.NaN, n);
        }

        double meanX = 0.0;
        double meanY = 0.0;
        for (int i = 0; i < n; i++)
        {
            meanX += xs[i];
            meanY += ys[i];
        }

        meanX /= n;
        meanY /= n;

        double cov = 0.0;
        double varX = 0.0;
        double varY = 0.0;
        for (int i = 0; i < n; i++)
        {
            double dx = xs[i] - meanX;
            double dy = ys[i] - meanY;
            cov += dx * dy;
            varX += dx * dx;
            varY += dy * dy;
        }

        if (varX <= 1e-12 || varY <= 1e-12)
        {
            return (double.NaN, n);
        }

        double r = cov / Math.Sqrt(varX * varY);
        return (Math.Clamp(r, -1.0, 1.0), n);
    }

    private static bool IsSpeakerActiveAt(List<SpeakerTurn> sortedTurns, double timeSec)
    {
        int lo = 0;
        int hi = sortedTurns.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            SpeakerTurn turn = sortedTurns[mid];
            if (timeSec < turn.StartSec)
            {
                hi = mid - 1;
            }
            else if (timeSec > turn.EndSec)
            {
                lo = mid + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    private static double Distance(Point2f a, Point2f b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}
