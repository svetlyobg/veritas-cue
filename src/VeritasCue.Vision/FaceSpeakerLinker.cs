using OpenCvSharp;
using VeritasCue.Core.Baseline;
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

/// <summary>Landmark measurements from the dense (blink-rate) ROI stream of one face.</summary>
public sealed record DenseFaceSample(double TimeSec, double? InnerLipAperture, double? Ear);

public sealed record FaceTrack(
    string TrackId,
    IReadOnlyList<FaceTrackObservation> Observations,
    double VisibleSec,
    IReadOnlyList<DenseFaceSample>? DenseSamples = null);

/// <summary>Best speaker match of one face track, whether or not it is strong enough to be linked.</summary>
public sealed record FaceTrackScore(
    FaceTrack Track,
    string SpeakerId,
    double Correlation,
    double? SecondCorrelation,
    int SampleCount,
    int ChunkWins,
    int ChunkCount,
    int TransitionCount,
    int AgreeingTransitions)
{
    public double Margin => Correlation - Math.Max(0.0, SecondCorrelation ?? 0.0);

    public double ChunkWinRate => ChunkCount > 0 ? (double)ChunkWins / ChunkCount : 0.0;

    public bool IsReliable =>
        Correlation >= FaceSpeakerLinker.ReliableCorrelation &&
        Margin >= FaceSpeakerLinker.ReliableMargin - 1e-9 &&
        ChunkCount > 0 &&
        ChunkWinRate >= FaceSpeakerLinker.MinChunkWinRate &&
        AgreeingTransitions >= FaceSpeakerLinker.MinAgreeingTransitions &&
        AgreeingTransitions >= TransitionCount * FaceSpeakerLinker.MinTransitionAgreement;
}

public sealed record FaceSpeakerLinkingResult(
    int FaceTrackCount,
    IReadOnlyList<FaceSpeakerLink> Links,
    IReadOnlyDictionary<string, FaceTrack> TracksById,
    IReadOnlyList<FaceTrackScore> Scores,
    IReadOnlyDictionary<string, IReadOnlyList<(double TimeSec, double Activity)>> ActivityById);

/// <summary>
/// Tracks multiple simultaneous faces across sampled frames using IoU / center distance against each
/// track's constant-velocity predicted position, so ids do not swap when faces move past each other.
/// </summary>
public sealed class MultiFaceTracker
{
    public const double MinMatchIoU = 0.25;
    public const double MaxNormalizedCenterDistance = 0.65;
    public const double MaxTrackGapSec = 2.5;
    public const int DefaultMinTrackObservations = 10;

    private const double MaxPredictionSec = 0.6;
    private const double VelocitySmoothing = 0.5;
    private const double LandmarkBoxSmoothing = 0.4;

    private readonly List<TrackState> _tracks = [];
    private int _nextTrackNumber = 1;
    private int _firstOpenTrack;

    /// <summary>
    /// Closes every track, e.g. at a shot cut: a face at the same place in the next shot may be another
    /// person, so it always gets a new id.
    /// </summary>
    public void EndAllTracks() => _firstOpenTrack = _tracks.Count;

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
        for (int ti = _firstOpenTrack; ti < _tracks.Count; ti++)
        {
            TrackState trk = _tracks[ti];
            if (timeSec - trk.LastSeenSec > MaxTrackGapSec)
            {
                continue;
            }

            FaceBox predicted = trk.PredictBox(timeSec);
            for (int fi = 0; fi < faces.Count; fi++)
            {
                double iou = SubjectFaceTracker.ComputeIoU(predicted, faces[fi].Box);
                double normDist = ComputeNormalizedCenterDistance(predicted, faces[fi].Box);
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
            trk.Update(faces[fi].Box, timeSec);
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

    public void RecordDenseSample(string trackId, DenseFaceSample sample)
    {
        _tracks.FirstOrDefault(t => string.Equals(t.TrackId, trackId, StringComparison.Ordinal))?.DenseSamples.Add(sample);
    }

    /// <summary>
    /// Faces matched in the frame at <paramref name="timeSec"/>, with a temporally smoothed box for landmark
    /// fitting: detector box jitter would otherwise leak into the lip signal at the detection rate.
    /// </summary>
    public IReadOnlyList<(string TrackId, FaceBox LandmarkBox)> GetTracksSeenAt(double timeSec) =>
        _tracks.Where(t => t.LastSeenSec == timeSec).Select(t => (t.TrackId, t.LandmarkBox)).ToList();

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
            result.Add(new FaceTrack(trk.TrackId, trk.Observations, visibleSec, trk.DenseSamples));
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
        public FaceBox LastBox { get; private set; } = lastBox;
        public FaceBox LandmarkBox { get; private set; } = lastBox;
        public double LastSeenSec { get; private set; } = lastSeenSec;
        public HeadPose? LastPose { get; set; }
        public List<FaceTrackObservation> Observations { get; } = [];
        public List<DenseFaceSample> DenseSamples { get; } = [];

        private double _velocityX;
        private double _velocityY;

        public FaceBox PredictBox(double timeSec)
        {
            double dt = Math.Clamp(timeSec - LastSeenSec, 0.0, MaxPredictionSec);
            return LastBox with { X = LastBox.X + (_velocityX * dt), Y = LastBox.Y + (_velocityY * dt) };
        }

        public void Update(FaceBox box, double timeSec)
        {
            double dt = timeSec - LastSeenSec;
            if (dt > 1e-3)
            {
                double vx = (box.X + (0.5 * box.Width) - LastBox.X - (0.5 * LastBox.Width)) / dt;
                double vy = (box.Y + (0.5 * box.Height) - LastBox.Y - (0.5 * LastBox.Height)) / dt;
                _velocityX += VelocitySmoothing * (vx - _velocityX);
                _velocityY += VelocitySmoothing * (vy - _velocityY);
            }

            LandmarkBox = ComputeNormalizedCenterDistance(LandmarkBox, box) > 0.1
                ? box
                : new FaceBox(
                    Blend(LandmarkBox.X, box.X),
                    Blend(LandmarkBox.Y, box.Y),
                    Blend(LandmarkBox.Width, box.Width),
                    Blend(LandmarkBox.Height, box.Height));
            LastBox = box;
            LastSeenSec = timeSec;
        }

        private static double Blend(double previous, double current) =>
            previous + (LandmarkBoxSmoothing * (current - previous));
    }
}

/// <summary>
/// Active-speaker face↔speaker linking via band-limited inner-lip motion correlated with
/// diarized speaker speech, with a 30 s chunk consistency check (SPEC §7 M9 item 3).
/// </summary>
public static class FaceSpeakerLinker
{
    public const double MotionWindowHalfSec = 0.5;
    public const int MinWindowSamples = 3;
    public const int MinCorrelationSamples = 10;
    public const double MinSpeakerSpeechSec = 2.0;
    public const int MinClassSamples = 5;

    /// <summary>Weak evidence: stored in vision.json as a hint, never used to pick a face.</summary>
    public const double HintCorrelation = 0.15;
    public const double HintMargin = 0.05;

    public const double ReliableCorrelation = 0.30;
    public const double ReliableMargin = 0.10;
    public const double ChunkSec = 30.0;
    public const double MinChunkWinRate = 0.70;

    /// <summary>
    /// A speaker with one or two long turns gives a high correlation from slow drift alone (a step function
    /// of time), so the lips must follow the speaker starting or stopping at least this many times on screen.
    /// </summary>
    public const int MinAgreeingTransitions = 4;

    /// <summary>With many turns a few agreeing transitions happen by chance, so most of them must agree.</summary>
    public const double MinTransitionAgreement = 0.70;

    /// <summary>Lip activity is compared over at most this long before and after a transition.</summary>
    public const double TransitionWindowSec = 2.0;

    private const double HighPassHalfWindowSec = 0.35;
    private const double LowPassNeighbourWeight = 0.25;
    private const double LowPassMaxGapSec = 0.1;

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
    /// Computes a band-limited speaking-activity score: the aperture is high-passed with a centred
    /// moving mean (removes slow pose/expression drift), lightly low-passed (landmark jitter), and its
    /// RMS is taken in a <c>±MotionWindowHalfSec</c> window. Values are clipped at the 95th percentile so
    /// isolated large movements (laughing, head turns) do not dominate the correlation.
    /// </summary>
    public static IReadOnlyList<(double TimeSec, double Activity)> ComputeSpeakingActivity(FaceTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);

        List<(double TimeSec, double Value)> valid = (track.DenseSamples is { Count: > 0 } dense
                ? dense.Select(s => (s.TimeSec, s.InnerLipAperture))
                : track.Observations.Select(o => (o.TimeSec, o.InnerLipAperture)))
            .Where(s => s.InnerLipAperture.HasValue && double.IsFinite(s.InnerLipAperture.Value))
            .Select(s => (s.TimeSec, s.InnerLipAperture!.Value))
            .OrderBy(s => s.TimeSec)
            .ToList();

        if (valid.Count < MinWindowSamples)
        {
            return [];
        }

        List<(double TimeSec, double Mean, int Count)> trend = MovingMean(valid, HighPassHalfWindowSec);
        var highPassed = new List<(double TimeSec, double Value)>(valid.Count);
        for (int i = 0; i < valid.Count; i++)
        {
            highPassed.Add((valid[i].TimeSec, valid[i].Value - trend[i].Mean));
        }

        var energy = new List<(double TimeSec, double Value)>(valid.Count);
        for (int i = 0; i < highPassed.Count; i++)
        {
            double t = highPassed[i].TimeSec;
            double weighted = highPassed[i].Value;
            double weight = 1.0;
            for (int j = i - 1; j <= i + 1; j += 2)
            {
                if (j >= 0 && j < highPassed.Count && Math.Abs(highPassed[j].TimeSec - t) <= LowPassMaxGapSec)
                {
                    weighted += LowPassNeighbourWeight * highPassed[j].Value;
                    weight += LowPassNeighbourWeight;
                }
            }

            double smoothed = weighted / weight;
            energy.Add((t, smoothed * smoothed));
        }

        List<(double TimeSec, double Activity)> activity = MovingMean(energy, MotionWindowHalfSec)
            .Where(m => m.Count >= MinWindowSamples)
            .Select(m => (m.TimeSec, Math.Sqrt(m.Mean)))
            .ToList();
        if (activity.Count == 0)
        {
            return [];
        }

        double ceiling = RobustStats.Percentile(activity.Select(a => a.Activity).ToList(), 95);
        return activity.Select(a => (a.TimeSec, Math.Min(a.Activity, ceiling))).ToList();
    }

    /// <summary>
    /// Correlates each face track's speaking activity with each diarized speaker's speech and performs
    /// one-to-one assignment. Every returned link is at least a hint; only links with
    /// <see cref="FaceSpeakerLink.IsReliable"/> may drive the subject face or Face Cam.
    /// </summary>
    public static FaceSpeakerLinkingResult Link(
        IReadOnlyList<FaceTrack> tracks,
        IReadOnlyList<SpeakerTurn> speakerTurns)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(speakerTurns);

        var tracksById = tracks.ToDictionary(t => t.TrackId, StringComparer.Ordinal);
        var activityById = tracks.ToDictionary(t => t.TrackId, ComputeSpeakingActivity, StringComparer.Ordinal);
        var scores = new List<FaceTrackScore>(tracks.Count);

        // Group turns by speaker and keep speakers with meaningful speech duration.
        var turnsBySpeaker = speakerTurns
            .Where(t => !string.IsNullOrWhiteSpace(t.Speaker) && t.EndSec > t.StartSec)
            .GroupBy(t => t.Speaker, StringComparer.Ordinal)
            .Where(g => g.Sum(t => t.EndSec - t.StartSec) >= MinSpeakerSpeechSec)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(t => t.StartSec).ToList(),
                StringComparer.Ordinal);
        List<string> speakers = turnsBySpeaker.Keys.OrderBy(s => s, StringComparer.Ordinal).ToList();

        var labelled = new Dictionary<string, List<ActivitySample>>(StringComparer.Ordinal);
        foreach (FaceTrack track in tracks)
        {
            labelled[track.TrackId] = activityById[track.TrackId]
                .Select(a => new ActivitySample(
                    a.TimeSec,
                    a.Activity,
                    speakers.Where(spk => IsSpeakerActiveAt(turnsBySpeaker[spk], a.TimeSec)).ToList()))
                .ToList();
        }

        foreach (FaceTrack track in tracks)
        {
            var perSpeaker = new List<(string Speaker, double R, int Count)>(speakers.Count);
            foreach (string spk in speakers)
            {
                // Prefer non-overlap samples if enough exist; otherwise use all samples.
                (double r, int n) = Correlate(labelled[track.TrackId], spk, excludeOverlap: true);
                if (!double.IsFinite(r))
                {
                    (r, n) = Correlate(labelled[track.TrackId], spk, excludeOverlap: false);
                }

                if (double.IsFinite(r))
                {
                    perSpeaker.Add((spk, r, n));
                }
            }

            if (perSpeaker.Count == 0)
            {
                continue;
            }

            perSpeaker.Sort((a, b) => b.R.CompareTo(a.R));
            (string best, double bestR, int bestN) = perSpeaker[0];
            double? secondR = perSpeaker.Count > 1 ? perSpeaker[1].R : null;
            (int wins, int chunks) = CountChunkWins(track.TrackId, best, labelled);
            (int transitions, int agreeing) = CountTransitions(activityById[track.TrackId], turnsBySpeaker[best]);
            scores.Add(new FaceTrackScore(track, best, bestR, secondR, bestN, wins, chunks, transitions, agreeing));
        }

        // Greedy assignment: reliable evidence first, then highest correlation. A speaker can have several
        // tracks (one per shot), but never two that are on screen at the same time.
        var assignedTracks = new Dictionary<string, List<FaceTrack>>(StringComparer.Ordinal);
        var links = new List<FaceSpeakerLink>();
        foreach (FaceTrackScore s in scores
                     .Where(s => s.Correlation >= HintCorrelation && s.Margin >= HintMargin)
                     .OrderByDescending(s => s.IsReliable)
                     .ThenByDescending(s => s.Correlation))
        {
            if (!assignedTracks.TryGetValue(s.SpeakerId, out List<FaceTrack>? own))
            {
                assignedTracks[s.SpeakerId] = own = [];
            }

            if (own.Any(t => OverlapInTime(t, s.Track)))
            {
                continue;
            }

            own.Add(s.Track);

            links.Add(new FaceSpeakerLink(
                TrackId: s.Track.TrackId,
                SpeakerId: s.SpeakerId,
                Correlation: Math.Round(s.Correlation, 4),
                SampleCount: s.SampleCount,
                VisibleSec: s.Track.VisibleSec,
                SecondCorrelation: s.SecondCorrelation.HasValue ? Math.Round(s.SecondCorrelation.Value, 4) : null,
                ChunkWinRate: Math.Round(s.ChunkWinRate, 3),
                ChunkCount: s.ChunkCount,
                TransitionCount: s.TransitionCount,
                AgreeingTransitions: s.AgreeingTransitions,
                IsReliable: s.IsReliable));
        }

        return new FaceSpeakerLinkingResult(tracks.Count, links, tracksById, scores, activityById);
    }

    /// <summary>
    /// Counts how often the speaker starts or stops talking while the face is on screen, and how often the
    /// lips move more on the talking side. Each side ends at the neighbouring transition; transitions
    /// without enough samples on both sides are not counted.
    /// </summary>
    public static (int Transitions, int Agreeing) CountTransitions(
        IReadOnlyList<(double TimeSec, double Activity)> activity,
        IReadOnlyList<SpeakerTurn> sortedSpeakerTurns)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(sortedSpeakerTurns);

        // Join touching or overlapping turns, so only real starts and stops remain.
        var speech = new List<(double Start, double End)>(sortedSpeakerTurns.Count);
        foreach (SpeakerTurn turn in sortedSpeakerTurns)
        {
            if (speech.Count > 0 && turn.StartSec <= speech[^1].End)
            {
                speech[^1] = (speech[^1].Start, Math.Max(speech[^1].End, turn.EndSec));
            }
            else
            {
                speech.Add((turn.StartSec, turn.EndSec));
            }
        }

        double MeanActivity(double from, double to)
        {
            List<double> values = activity.Where(a => a.TimeSec >= from && a.TimeSec < to).Select(a => a.Activity).ToList();
            return values.Count >= MinClassSamples ? values.Average() : double.NaN;
        }

        int transitions = 0;
        int agreeing = 0;
        void Compare(double talking, double quiet)
        {
            if (double.IsFinite(talking) && double.IsFinite(quiet))
            {
                transitions++;
                agreeing += talking > quiet ? 1 : 0;
            }
        }

        for (int i = 0; i < speech.Count; i++)
        {
            (double start, double end) = speech[i];
            double previousEnd = i > 0 ? speech[i - 1].End : double.NegativeInfinity;
            double nextStart = i + 1 < speech.Count ? speech[i + 1].Start : double.PositiveInfinity;
            Compare(
                talking: MeanActivity(start, Math.Min(end, start + TransitionWindowSec)),
                quiet: MeanActivity(Math.Max(previousEnd, start - TransitionWindowSec), start));
            Compare(
                talking: MeanActivity(Math.Max(start, end - TransitionWindowSec), end),
                quiet: MeanActivity(end, Math.Min(nextStart, end + TransitionWindowSec)));
        }

        return (transitions, agreeing);
    }

    private static bool OverlapInTime(FaceTrack a, FaceTrack b)
    {
        (double startA, double endA) = TimeSpanOf(a);
        (double startB, double endB) = TimeSpanOf(b);
        return startA <= endB && startB <= endA;
    }

    private static (double Start, double End) TimeSpanOf(FaceTrack track) => track.DenseSamples is { Count: > 0 } dense
        ? (dense[0].TimeSec, dense[^1].TimeSec)
        : (track.Observations[0].TimeSec, track.Observations[^1].TimeSec);

    /// <summary>
    /// Counts 30 s chunks in which <paramref name="trackId"/> has the highest correlation with
    /// <paramref name="speaker"/> among all visible faces. Only chunks where both the face and the
    /// speaker are present (and the speaker is not talking throughout) carry evidence and are counted.
    /// </summary>
    private static (int Wins, int Chunks) CountChunkWins(
        string trackId,
        string speaker,
        Dictionary<string, List<ActivitySample>> labelled)
    {
        int wins = 0;
        int chunks = 0;
        foreach (IGrouping<int, ActivitySample> chunk in labelled[trackId].GroupBy(s => (int)(s.TimeSec / ChunkSec)))
        {
            (double own, _) = Correlate(chunk.ToList(), speaker, excludeOverlap: true);
            if (!double.IsFinite(own))
            {
                continue;
            }

            chunks++;
            double bestOther = labelled
                .Where(kv => !string.Equals(kv.Key, trackId, StringComparison.Ordinal))
                .Select(kv => Correlate(
                    kv.Value.Where(s => (int)(s.TimeSec / ChunkSec) == chunk.Key).ToList(),
                    speaker,
                    excludeOverlap: true).R)
                .Where(double.IsFinite)
                .DefaultIfEmpty(double.NegativeInfinity)
                .Max();
            if (own > 0.0 && own > bestOther)
            {
                wins++;
            }
        }

        return (wins, chunks);
    }

    /// <summary>Point-biserial (Pearson) correlation of activity with "target speaker is talking".</summary>
    private static (double R, int Count) Correlate(List<ActivitySample> samples, string speaker, bool excludeOverlap)
    {
        List<(double X, double Y)> xy = samples
            .Where(s => !excludeOverlap || s.ActiveSpeakers.Count <= 1)
            .Select(s => (s.Activity, s.ActiveSpeakers.Contains(speaker) ? 1.0 : 0.0))
            .ToList();

        int n = xy.Count;
        int activeCount = xy.Count(p => p.Y > 0.5);
        if (n < MinCorrelationSamples || activeCount < MinClassSamples || n - activeCount < MinClassSamples)
        {
            return (double.NaN, n);
        }

        double meanX = xy.Average(p => p.X);
        double meanY = xy.Average(p => p.Y);
        double cov = xy.Sum(p => (p.X - meanX) * (p.Y - meanY));
        double varX = xy.Sum(p => (p.X - meanX) * (p.X - meanX));
        double varY = xy.Sum(p => (p.Y - meanY) * (p.Y - meanY));
        return varX <= 1e-12 || varY <= 1e-12
            ? (double.NaN, n)
            : (Math.Clamp(cov / Math.Sqrt(varX * varY), -1.0, 1.0), n);
    }

    private static List<(double TimeSec, double Mean, int Count)> MovingMean(
        List<(double TimeSec, double Value)> series,
        double halfWindowSec)
    {
        var result = new List<(double TimeSec, double Mean, int Count)>(series.Count);
        int left = 0;
        int right = 0;
        double sum = 0.0;
        for (int i = 0; i < series.Count; i++)
        {
            double t = series[i].TimeSec;
            while (right < series.Count && series[right].TimeSec <= t + halfWindowSec + 1e-6)
            {
                sum += series[right++].Value;
            }

            while (series[left].TimeSec < t - halfWindowSec - 1e-6)
            {
                sum -= series[left++].Value;
            }

            // Guard against a tiny negative residue from the running sum of squares.
            int count = right - left;
            double mean = sum / count;
            result.Add((t, Math.Abs(mean) < 1e-15 ? 0.0 : mean, count));
        }

        return result;
    }

    private sealed record ActivitySample(double TimeSec, double Activity, List<string> ActiveSpeakers);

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
