using System.ComponentModel.DataAnnotations;
using VeritasCue.Core.Models;

namespace VeritasCue.Llm;

public sealed class LlmOptions
{
    public const string SectionName = "Llm";

    [Required]
    public string Provider { get; set; } = "ollama";

    [Required]
    public string Endpoint { get; set; } = "http://localhost:11434";

    [Required]
    public string Model { get; set; } = "qwen3.5:4b";

    /// <summary>
    /// Optional API key for cloud providers. Never logged or written to reports (SPEC §6.7).
    /// </summary>
    public string? ApiKey { get; set; }

    [Range(0.0, 2.0)]
    public double Temperature { get; set; } = 0.0;

    [Range(1024, 131072)]
    public int NumCtx { get; set; } = 8192;

    /// <summary>
    /// Hybrid-thinking toggle for Ollama Qwen3/3.5 models (SPEC §5.6). MUST default to false.
    /// </summary>
    public bool Think { get; set; } = false;

    public string KeepAlive { get; set; } = "10m";

    public bool UseGenerateFallback { get; set; } = false;

    [Range(5, 600)]
    public int TimeoutSec { get; set; } = 120;

    [Range(0, 5)]
    public int MaxRetries { get; set; } = 2;

    public bool IsLocalProvider()
    {
        if (string.Equals(Provider, "ollama", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Uri.TryCreate(Endpoint, UriKind.Absolute, out Uri? uri))
        {
            return uri.IsLoopback ||
                   string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal);
        }

        return false;
    }

    public LlmSettingsSnapshot ToSnapshot()
    {
        return new LlmSettingsSnapshot(
            Provider: Provider.Trim().ToLowerInvariant(),
            Endpoint: SanitizeEndpoint(Endpoint),
            Model: Model.Trim(),
            Temperature: Temperature,
            NumCtx: NumCtx);
    }

    public static string SanitizeEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri))
        {
            return endpoint;
        }

        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
        };
        return builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}
