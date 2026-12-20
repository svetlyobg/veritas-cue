using Microsoft.Extensions.Options;
using SherpaOnnx;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Models;
using VeritasCue.Core.Serialization;

namespace VeritasCue.Diarization;

public sealed class SpeakerDiarizer : ISpeakerDiarizer
{
    private const int ExpectedSampleRate = 16_000;
    private readonly IToolLocator _toolLocator;
    private readonly DiarizationOptions _options;

    public SpeakerDiarizer(IToolLocator toolLocator, IOptions<DiarizationOptions> options)
    {
        _toolLocator = toolLocator ?? throw new ArgumentNullException(nameof(toolLocator));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public Task<DiarizationOutcome> DiarizeAsync(
        string rawWavPath,
        Transcript transcript,
        AnalysisSettings settings,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawWavPath);
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.EnableDiarization)
        {
            progress?.Report(1.0);
            var disabled = new DiarizationResult(
                SchemaVersion: VeritasJson.SchemaVersion,
                Enabled: false,
                NumSpeakers: 0,
                NumSpeakersWasGiven: settings.NumSpeakers.HasValue,
                SubjectSpeaker: string.Empty,
                Speakers: [],
                Turns: [],
                OverlapSec: 0.0,
                Quality: []);
            return Task.FromResult(new DiarizationOutcome(disabled, transcript));
        }

        return Task.Run(() => RunDiarization(rawWavPath, transcript, settings, progress, cancellationToken), cancellationToken);
    }

    private DiarizationOutcome RunDiarization(
        string rawWavPath,
        Transcript transcript,
        AnalysisSettings settings,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        string? segModelPath = ResolveModelPath(_options.SegmentationModelPath);
        string? embModelPath = ResolveModelPath(_options.EmbeddingModelPath);

        if (segModelPath is null || embModelPath is null)
        {
            progress?.Report(1.0);
            var unavailable = new DiarizationResult(
                SchemaVersion: VeritasJson.SchemaVersion,
                Enabled: false,
                NumSpeakers: 0,
                NumSpeakersWasGiven: settings.NumSpeakers.HasValue,
                SubjectSpeaker: string.Empty,
                Speakers: [],
                Turns: [],
                OverlapSec: 0.0,
                Quality: [QualityFlag.DiarizationUnavailable]);
            return new DiarizationOutcome(unavailable, transcript);
        }

        progress?.Report(0.02);
        float[] samples = ReadWav16kMono(rawWavPath);
        cancellationToken.ThrowIfCancellationRequested();

        if (samples.Length == 0)
        {
            progress?.Report(1.0);
            var empty = new DiarizationResult(
                SchemaVersion: VeritasJson.SchemaVersion,
                Enabled: true,
                NumSpeakers: 0,
                NumSpeakersWasGiven: settings.NumSpeakers.HasValue,
                SubjectSpeaker: string.Empty,
                Speakers: [],
                Turns: [],
                OverlapSec: 0.0,
                Quality: [QualityFlag.NoSpeech]);
            return new DiarizationOutcome(empty, transcript);
        }

        int? numSpeakers = settings.NumSpeakers ?? _options.NumSpeakers;
        float threshold = (float)(settings.DiarizationThreshold > 0 ? settings.DiarizationThreshold : _options.Threshold);
        int threads = Math.Max(1, _options.NumThreads);

        var config = new OfflineSpeakerDiarizationConfig();
        config.Segmentation.Pyannote.Model = segModelPath;
        config.Segmentation.Pyannote.WindowShiftRatio = (float)_options.WindowShiftRatio;
        config.Segmentation.NumThreads = threads;
        config.Segmentation.Provider = "cpu";
        config.Segmentation.Debug = 0;

        config.Embedding.Model = embModelPath;
        config.Embedding.NumThreads = threads;
        config.Embedding.Provider = "cpu";
        config.Embedding.Debug = 0;

        config.Clustering.NumClusters = numSpeakers ?? -1;
        config.Clustering.Threshold = threshold;
        config.MinDurationOn = (float)_options.MinDurationOnSec;
        config.MinDurationOff = (float)_options.MinDurationOffSec;

        OfflineSpeakerDiarizationSegment[] rawSegments;
        // Per SPEC §3.3: model instance created per job and disposed (not thread-safe).
        using (var diarizer = new OfflineSpeakerDiarization(config))
        {
            rawSegments = diarizer.ProcessWithCallback(
                samples,
                (processed, total, _) =>
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return 1;
                    }

                    if (total > 0)
                    {
                        double frac = 0.05 + 0.85 * Math.Clamp(processed / (double)total, 0.0, 1.0);
                        progress?.Report(frac);
                    }
                    return 0;
                },
                IntPtr.Zero);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Map raw speaker IDs to S1..Sn ordered by first appearance (SPEC §3.3).
        List<OfflineSpeakerDiarizationSegment> orderedRaw = rawSegments
            .OrderBy(s => s.Start)
            .ThenBy(s => s.End)
            .ToList();

        var speakerIdMap = new Dictionary<int, string>();
        var turns = new List<SpeakerTurn>(orderedRaw.Count);
        foreach (OfflineSpeakerDiarizationSegment seg in orderedRaw)
        {
            double start = Math.Max(0.0, seg.Start);
            double end = Math.Max(start, seg.End);
            if (end <= start)
            {
                continue;
            }

            if (!speakerIdMap.TryGetValue(seg.Speaker, out string? label))
            {
                label = FormattableString.Invariant($"S{speakerIdMap.Count + 1}");
                speakerIdMap[seg.Speaker] = label;
            }

            turns.Add(new SpeakerTurn(label, Math.Round(start, 3), Math.Round(end, 3)));
        }

        IReadOnlyList<SpeakerInfo> speakers = SpeakerStats.Compute(turns, samples, ExpectedSampleRate);
        SubjectSelector.SelectionResult subjectSelection = SubjectSelector.Select(speakers, turns, settings.SubjectSpeaker);
        Transcript attributedTranscript = SpeakerAssigner.Assign(transcript, turns);
        double overlapSec = Math.Round(SpeakerAssigner.ComputeTotalOverlapSec(turns), 3);

        var quality = new List<QualityFlag>();
        double totalSpeechSec = speakers.Sum(s => s.TotalSpeechSec);
        if (speakers.Count == 0)
        {
            quality.Add(QualityFlag.NoSpeech);
        }
        else
        {
            if (overlapSec >= 2.0 || (totalSpeechSec > 0 && overlapSec / totalSpeechSec > 0.05))
            {
                quality.Add(QualityFlag.OverlappingSpeech);
            }

            if (subjectSelection.IsUncertain)
            {
                quality.Add(QualityFlag.SubjectUncertain);
            }

            if (quality.Count == 0)
            {
                quality.Add(QualityFlag.Ok);
            }
        }

        var result = new DiarizationResult(
            SchemaVersion: VeritasJson.SchemaVersion,
            Enabled: true,
            NumSpeakers: speakers.Count,
            NumSpeakersWasGiven: numSpeakers.HasValue,
            SubjectSpeaker: subjectSelection.SubjectSpeaker,
            Speakers: speakers,
            Turns: turns,
            OverlapSec: overlapSec,
            Quality: quality);

        progress?.Report(1.0);
        return new DiarizationOutcome(result, attributedTranscript);
    }

    private string? ResolveModelPath(string configuredPath)
    {
        if (Path.IsPathRooted(configuredPath) && File.Exists(configuredPath))
        {
            return configuredPath;
        }

        return _toolLocator.TryFindModel(configuredPath);
    }

    internal static float[] ReadWav16kMono(string wavPath)
    {
        using FileStream fs = File.OpenRead(wavPath);
        using var br = new BinaryReader(fs);

        if (fs.Length < 44)
        {
            throw new InvalidDataException($"WAV file too short: '{wavPath}'.");
        }

        string riff = new(br.ReadChars(4));
        _ = br.ReadInt32();
        string wave = new(br.ReadChars(4));
        if (riff != "RIFF" || wave != "WAVE")
        {
            throw new InvalidDataException($"Invalid WAV header in '{wavPath}'.");
        }

        ushort audioFormat = 1;
        ushort channels = 1;
        int sampleRate = ExpectedSampleRate;
        ushort bitsPerSample = 16;

        while (fs.Position + 8 <= fs.Length)
        {
            string chunkId = new(br.ReadChars(4));
            int chunkSize = br.ReadInt32();
            if (chunkSize < 0 || fs.Position + chunkSize > fs.Length)
            {
                break;
            }

            if (chunkId == "fmt ")
            {
                long chunkStart = fs.Position;
                audioFormat = br.ReadUInt16();
                channels = br.ReadUInt16();
                sampleRate = br.ReadInt32();
                _ = br.ReadInt32(); // byteRate
                _ = br.ReadUInt16(); // blockAlign
                bitsPerSample = br.ReadUInt16();
                fs.Position = chunkStart + chunkSize;
            }
            else if (chunkId == "data")
            {
                if (sampleRate != ExpectedSampleRate || channels != 1)
                {
                    throw new InvalidDataException(
                        $"Expected 16 kHz mono WAV for diarization, got {sampleRate} Hz, {channels} ch.");
                }

                byte[] bytes = br.ReadBytes(chunkSize);
                if (audioFormat == 1 && bitsPerSample == 16)
                {
                    int count = bytes.Length / 2;
                    var samples = new float[count];
                    for (int i = 0; i < count; i++)
                    {
                        samples[i] = BitConverter.ToInt16(bytes, i * 2) / 32768f;
                    }
                    return samples;
                }
                if (audioFormat == 3 && bitsPerSample == 32)
                {
                    int count = bytes.Length / 4;
                    var samples = new float[count];
                    Buffer.BlockCopy(bytes, 0, samples, 0, count * 4);
                    return samples;
                }

                throw new InvalidDataException($"Unsupported WAV format {audioFormat}/{bitsPerSample}-bit in '{wavPath}'.");
            }
            else
            {
                fs.Position += chunkSize;
            }

            if ((chunkSize & 1) == 1 && fs.Position < fs.Length)
            {
                fs.Position++;
            }
        }

        throw new InvalidDataException($"No 'data' chunk found in WAV '{wavPath}'.");
    }
}
