using VeritasCue.Core.Models;

namespace VeritasCue.Core.Exceptions;

public class VeritasCueException : Exception
{
    public VeritasCueException(string userMessage, string? technicalDetail = null, Exception? innerException = null)
        : base(userMessage, innerException)
    {
        UserMessage = userMessage;
        TechnicalDetail = technicalDetail;
    }

    public string UserMessage { get; }

    public string? TechnicalDetail { get; }
}

public sealed class ToolNotFoundException : VeritasCueException
{
    public ToolNotFoundException(string toolName, IReadOnlyList<string> searchedLocations)
        : base(
            $"Required tool '{toolName}' was not found. Run ./setup.ps1 to install external tools.",
            $"Searched: {string.Join("; ", searchedLocations)}")
    {
        ToolName = toolName;
        SearchedLocations = searchedLocations;
    }

    public string ToolName { get; }

    public IReadOnlyList<string> SearchedLocations { get; }
}

public sealed class ToolFailedException : VeritasCueException
{
    public ToolFailedException(string toolName, int exitCode, string stderrTail)
        : base(
            $"External tool '{toolName}' failed with exit code {exitCode}.",
            stderrTail)
    {
        ToolName = toolName;
        ExitCode = exitCode;
        StderrTail = stderrTail;
    }

    public string ToolName { get; }

    public int ExitCode { get; }

    public string StderrTail { get; }
}

public sealed class MediaInvalidException : VeritasCueException
{
    public MediaInvalidException(string userMessage, string? technicalDetail = null, Exception? innerException = null)
        : base(userMessage, technicalDetail, innerException)
    {
    }
}

public sealed class NoAudioStreamException : VeritasCueException
{
    public NoAudioStreamException(string path)
        : base("No audio track found in the input media.", $"File: {path}")
    {
    }
}

public sealed class ModelNotFoundException : VeritasCueException
{
    public ModelNotFoundException(string modelName, string? expectedPath = null)
        : base(
            $"Required model '{modelName}' was not found. Run ./setup.ps1 to download models.",
            expectedPath is null ? null : $"Expected path: {expectedPath}")
    {
        ModelName = modelName;
        ExpectedPath = expectedPath;
    }

    public string ModelName { get; }

    public string? ExpectedPath { get; }
}

public sealed class LlmUnavailableException : VeritasCueException
{
    public LlmUnavailableException(string userMessage, string? technicalDetail = null, Exception? innerException = null)
        : base(userMessage, technicalDetail, innerException)
    {
    }
}

public sealed class StageFailedException : VeritasCueException
{
    public StageFailedException(PipelineStage stage, Exception inner)
        : base(
            inner is VeritasCueException vce ? vce.UserMessage : $"Pipeline stage '{stage}' failed: {inner.Message}",
            inner is VeritasCueException vce2 ? vce2.TechnicalDetail ?? inner.ToString() : inner.ToString(),
            inner)
    {
        Stage = stage;
    }

    public PipelineStage Stage { get; }
}
