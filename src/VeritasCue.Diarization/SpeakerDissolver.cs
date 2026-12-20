using Microsoft.Extensions.Options;
using SherpaOnnx;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Models;

namespace VeritasCue.Diarization;

/// <summary>
/// Dissolves a spurious speaker by reassigning each of its turns to the nearest remaining speaker
/// using cosine similarity of speaker embeddings extracted via sherpa-onnx
/// <see cref="SpeakerEmbeddingExtractor"/> (SPEC M7.1 item 6).
/// </summary>
public sealed class SpeakerDissolver : ISpeakerDissolver
{
    public const int ExpectedSampleRate = 16_000;
    public const double MinCentroidTurnSec = 1.5;
    public const double MinCandidateTurnSec = 1.0;
    public const double MinCosineSimilarity = 0.5;
    public const double MinSimilarityMargin = 0.05;

    private readonly IToolLocator _toolLocator;
    private readonly DiarizationOptions _options;

    public SpeakerDissolver(IToolLocator toolLocator, IOptions<DiarizationOptions> options)
    {
        _toolLocator = toolLocator ?? throw new ArgumentNullException(nameof(toolLocator));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public Task<DissolveProposal> ComputeDissolveAsync(
        string rawWavPath,
        DiarizationResult diarization,
        string sourceSpeakerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawWavPath);
        ArgumentNullException.ThrowIfNull(diarization);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceSpeakerId);

        return Task.Run(
            () => RunDissolve(rawWavPath, diarization, sourceSpeakerId, cancellationToken),
            cancellationToken);
    }

    private DissolveProposal RunDissolve(
        string rawWavPath,
        DiarizationResult diarization,
        string sourceSpeakerId,
        CancellationToken cancellationToken)
    {
        string? embModelPath = ResolveModelPath(_options.EmbeddingModelPath);
        if (embModelPath is null)
        {
            throw new ModelNotFoundException(
                Path.GetFileName(_options.EmbeddingModelPath),
                _options.EmbeddingModelPath);
        }

        float[] samples = SpeakerDiarizer.ReadWav16kMono(rawWavPath);
        cancellationToken.ThrowIfCancellationRequested();

        List<SpeakerTurn> sourceTurns = diarization.Turns
            .Where(t => string.Equals(t.Speaker, sourceSpeakerId, StringComparison.Ordinal))
            .OrderBy(t => t.StartSec)
            .ToList();

        List<string> remainingSpeakers = diarization.Speakers
            .Select(s => s.Id)
            .Where(id => !string.Equals(id, sourceSpeakerId, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (sourceTurns.Count == 0 || remainingSpeakers.Count == 0)
        {
            return new DissolveProposal(sourceSpeakerId, [], []);
        }

        var config = new SpeakerEmbeddingExtractorConfig
        {
            Model = embModelPath,
            NumThreads = Math.Max(1, _options.NumThreads),
            Provider = "cpu",
            Debug = 0,
        };

        using var extractor = new SpeakerEmbeddingExtractor(config);

        // Build centroid per remaining speaker = mean embedding of its turns >= 1.5 s (M7.1 item 6)
        var centroids = new Dictionary<string, float[]>(StringComparer.Ordinal);
        foreach (string spk in remainingSpeakers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<float[]> turnEmbeddings = [];
            foreach (SpeakerTurn turn in diarization.Turns)
            {
                if (!string.Equals(turn.Speaker, spk, StringComparison.Ordinal))
                {
                    continue;
                }

                if ((turn.EndSec - turn.StartSec) + 1e-6 < MinCentroidTurnSec)
                {
                    continue;
                }

                float[]? emb = ExtractTurnEmbedding(extractor, samples, turn.StartSec, turn.EndSec);
                if (emb is not null)
                {
                    turnEmbeddings.Add(emb);
                }
            }

            if (turnEmbeddings.Count > 0)
            {
                centroids[spk] = ComputeNormalizedMean(turnEmbeddings);
            }
        }

        // Score each turn of the dissolved speaker
        var turnEmbeddingsForSource = new List<(SpeakerTurn Turn, float[]? Embedding)>(sourceTurns.Count);
        foreach (SpeakerTurn turn in sourceTurns)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double dur = turn.EndSec - turn.StartSec;
            float[]? emb = dur + 1e-6 >= MinCandidateTurnSec
                ? ExtractTurnEmbedding(extractor, samples, turn.StartSec, turn.EndSec)
                : null;
            turnEmbeddingsForSource.Add((turn, emb));
        }

        return DecideReassignments(sourceSpeakerId, turnEmbeddingsForSource, centroids);
    }

    /// <summary>
    /// Pure decision logic for dissolve turn reassignment (exposed for deterministic unit tests).
    /// </summary>
    public static DissolveProposal DecideReassignments(
        string sourceSpeakerId,
        IReadOnlyList<(SpeakerTurn Turn, float[]? Embedding)> sourceTurns,
        IReadOnlyDictionary<string, float[]> centroids)
    {
        var reassignments = new List<TurnReassignment>(sourceTurns.Count);
        var unassigned = new List<UnassignedTurnInfo>();

        foreach ((SpeakerTurn turn, float[]? embedding) in sourceTurns)
        {
            double dur = turn.EndSec - turn.StartSec;
            if (dur + 1e-6 < MinCandidateTurnSec)
            {
                reassignments.Add(new TurnReassignment(turn.StartSec, turn.EndSec, null));
                unassigned.Add(new UnassignedTurnInfo(
                    turn.StartSec,
                    turn.EndSec,
                    FormattableString.Invariant($"Turn shorter than {MinCandidateTurnSec:0.0} s ({dur:0.00} s)")));
                continue;
            }

            if (embedding is null || centroids.Count == 0)
            {
                reassignments.Add(new TurnReassignment(turn.StartSec, turn.EndSec, null));
                unassigned.Add(new UnassignedTurnInfo(
                    turn.StartSec,
                    turn.EndSec,
                    centroids.Count == 0
                        ? "No remaining speaker had turns >= 1.5 s for centroid computation"
                        : "Could not compute embedding for turn"));
                continue;
            }

            List<(string Speaker, double Similarity)> scored = centroids
                .Select(kv => (kv.Key, CosineSimilarity(embedding, kv.Value)))
                .OrderByDescending(x => x.Item2)
                .ThenBy(x => x.Key, StringComparer.Ordinal)
                .ToList();

            (string bestSpeaker, double bestSim) = scored[0];
            double secondSim = scored.Count >= 2 ? scored[1].Similarity : double.NegativeInfinity;
            double margin = scored.Count >= 2 ? bestSim - secondSim : double.PositiveInfinity;

            if (bestSim < MinCosineSimilarity)
            {
                reassignments.Add(new TurnReassignment(turn.StartSec, turn.EndSec, null));
                unassigned.Add(new UnassignedTurnInfo(
                    turn.StartSec,
                    turn.EndSec,
                    FormattableString.Invariant($"Best cosine similarity {bestSim:0.00} < {MinCosineSimilarity:0.00}"),
                    Math.Round(bestSim, 3),
                    bestSpeaker));
                continue;
            }

            if (scored.Count >= 2 && margin < MinSimilarityMargin)
            {
                reassignments.Add(new TurnReassignment(turn.StartSec, turn.EndSec, null));
                unassigned.Add(new UnassignedTurnInfo(
                    turn.StartSec,
                    turn.EndSec,
                    FormattableString.Invariant($"Margin to second-best {margin:0.00} < {MinSimilarityMargin:0.00} ({bestSpeaker} {bestSim:0.00} vs {scored[1].Speaker} {secondSim:0.00})"),
                    Math.Round(bestSim, 3),
                    bestSpeaker));
                continue;
            }

            reassignments.Add(new TurnReassignment(turn.StartSec, turn.EndSec, bestSpeaker));
        }

        return new DissolveProposal(sourceSpeakerId, reassignments, unassigned);
    }

    public static float[] ComputeNormalizedMean(IReadOnlyList<float[]> embeddings)
    {
        int dim = embeddings[0].Length;
        var sum = new double[dim];
        foreach (float[] emb in embeddings)
        {
            float[] norm = NormalizeL2(emb);
            for (int i = 0; i < dim; i++)
            {
                sum[i] += norm[i];
            }
        }

        var mean = new float[dim];
        for (int i = 0; i < dim; i++)
        {
            mean[i] = (float)(sum[i] / embeddings.Count);
        }

        return NormalizeL2(mean);
    }

    public static double CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length == 0 || a.Length != b.Length)
        {
            return 0.0;
        }

        double dot = 0.0;
        double normA = 0.0;
        double normB = 0.0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }

        double denom = Math.Sqrt(normA) * Math.Sqrt(normB);
        return denom > 1e-12 ? dot / denom : 0.0;
    }

    private static float[] NormalizeL2(float[] v)
    {
        double sumSq = 0.0;
        for (int i = 0; i < v.Length; i++)
        {
            sumSq += v[i] * v[i];
        }

        double norm = Math.Sqrt(sumSq);
        if (norm <= 1e-12)
        {
            return (float[])v.Clone();
        }

        var result = new float[v.Length];
        for (int i = 0; i < v.Length; i++)
        {
            result[i] = (float)(v[i] / norm);
        }

        return result;
    }

    private static float[]? ExtractTurnEmbedding(
        SpeakerEmbeddingExtractor extractor,
        float[] samples,
        double startSec,
        double endSec)
    {
        int startIdx = Math.Clamp((int)(startSec * ExpectedSampleRate), 0, samples.Length);
        int endIdx = Math.Clamp((int)(endSec * ExpectedSampleRate), startIdx, samples.Length);
        int len = endIdx - startIdx;
        if (len < ExpectedSampleRate / 4) // < 0.25 s cannot yield a valid embedding
        {
            return null;
        }

        var slice = new float[len];
        Array.Copy(samples, startIdx, slice, 0, len);

        using OnlineStream stream = extractor.CreateStream();
        stream.AcceptWaveform(ExpectedSampleRate, slice);
        stream.InputFinished();

        if (!extractor.IsReady(stream))
        {
            return null;
        }

        float[] raw = extractor.Compute(stream);
        return raw.Length > 0 ? NormalizeL2(raw) : null;
    }

    private string? ResolveModelPath(string configuredPath)
    {
        if (Path.IsPathRooted(configuredPath) && File.Exists(configuredPath))
        {
            return configuredPath;
        }

        return _toolLocator.TryFindModel(configuredPath);
    }
}
