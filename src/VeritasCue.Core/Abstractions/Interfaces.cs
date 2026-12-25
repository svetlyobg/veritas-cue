using VeritasCue.Core.Models;

namespace VeritasCue.Core.Abstractions;

public interface IMediaAcquirer
{
    Task<MediaSource> AcquireAsync(
        string input,
        string jobDirectory,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IMediaProbe
{
    Task<MediaProbe> ProbeAsync(string mediaPath, CancellationToken cancellationToken = default);
}

public sealed record ExtractedAudio(string RawWavPath, string? DenoisedWavPath);

public interface IAudioExtractor
{
    Task<ExtractedAudio> ExtractAsync(
        string mediaPath,
        string jobDirectory,
        double durationSec,
        bool denoise,
        int audioStreamIndex = 0,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface ITranscriber
{
    Task<Transcript> TranscribeAsync(
        string wavPath,
        AnalysisSettings settings,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed record DiarizationOutcome(
    DiarizationResult Diarization,
    Transcript AttributedTranscript);

public interface ISpeakerDiarizer
{
    Task<DiarizationOutcome> DiarizeAsync(
        string rawWavPath,
        Transcript transcript,
        AnalysisSettings settings,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface ISpeakerDissolver
{
    Task<DissolveProposal> ComputeDissolveAsync(
        string rawWavPath,
        DiarizationResult diarization,
        string sourceSpeakerId,
        CancellationToken cancellationToken = default);
}

public interface IAcousticAnalyzer
{
    Task<AcousticAnalysis> AnalyzeAsync(
        string rawWavPath,
        Transcript transcript,
        AnalysisSettings settings,
        DiarizationResult? diarization = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IVisionAnalyzer
{
    Task<VisionAnalysis> AnalyzeAsync(
        string videoPath,
        BaselineStats? acousticBaseline,
        AnalysisSettings settings,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<SpeakerTurn>? speakerTurns = null,
        string? subjectSpeaker = null);
}

public interface ILinguisticAnalyzer
{
    Task<LinguisticAnalysis> AnalyzeAsync(
        Transcript transcript,
        AnalysisSettings settings,
        DiarizationResult? diarization = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface ILlmClient
{
    Task<string> CompleteJsonAsync(
        string systemPrompt,
        string userMessage,
        string jsonSchema,
        CancellationToken cancellationToken = default);
}

public interface IReportExporter
{
    string Format { get; }

    Task ExportAsync(AnalysisReport report, string outputPath, CancellationToken cancellationToken = default);
}

public interface IToolLocator
{
    string FindTool(string executableName);

    string? TryFindTool(string executableName);

    string FindModel(string relativeModelPath);

    string? TryFindModel(string relativeModelPath);
}
