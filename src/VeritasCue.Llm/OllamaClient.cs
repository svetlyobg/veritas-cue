using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Exceptions;

namespace VeritasCue.Llm;

public sealed record OllamaHealthStatus(bool IsReachable, bool ModelAvailable, string Message);

/// <summary>
/// Ollama LLM client using <c>POST /api/chat</c> (default, with <c>"think": false</c> per SPEC §5.6)
/// or <c>POST /api/generate</c> fallback, structured JSON-schema output, and retry on transient errors.
/// </summary>
public sealed class OllamaClient : ILlmClient
{
    private readonly HttpClient _httpClient;
    private readonly LlmOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task>? _delayAsync;

    public OllamaClient(
        HttpClient httpClient,
        LlmOptions options,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _delayAsync = delayAsync;
    }

    public async Task<OllamaHealthStatus> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        string baseUrl = _options.Endpoint.TrimEnd('/');
        string tagsUrl = $"{baseUrl}/api/tags";

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Min(10, _options.TimeoutSec)));

            using HttpResponseMessage response = await _httpClient.GetAsync(tagsUrl, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new OllamaHealthStatus(
                    IsReachable: false,
                    ModelAvailable: false,
                    Message: FormattableString.Invariant($"Ollama returned HTTP {(int)response.StatusCode} at {LlmOptions.SanitizeEndpoint(_options.Endpoint)}."));
            }

            string body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            bool hasModel = ContainsModel(body, _options.Model);
            return hasModel
                ? new OllamaHealthStatus(true, true, $"Ollama reachable and model '{_options.Model}' is available.")
                : new OllamaHealthStatus(true, false, $"Model '{_options.Model}' is not pulled. Run: ollama pull {_options.Model}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new OllamaHealthStatus(
                IsReachable: false,
                ModelAvailable: false,
                Message: $"Ollama not reachable at {LlmOptions.SanitizeEndpoint(_options.Endpoint)}: {ex.Message}");
        }
    }

    public async Task<string> CompleteJsonAsync(
        string systemPrompt,
        string userMessage,
        string jsonSchema,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPrompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(userMessage);
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonSchema);

        string baseUrl = _options.Endpoint.TrimEnd('/');
        string url = _options.UseGenerateFallback ? $"{baseUrl}/api/generate" : $"{baseUrl}/api/chat";
        JsonNode? schemaNode = JsonNode.Parse(jsonSchema);

        JsonObject payload = _options.UseGenerateFallback
            ? BuildGeneratePayload(systemPrompt, userMessage, schemaNode)
            : BuildChatPayload(systemPrompt, userMessage, schemaNode);

        string jsonBody = payload.ToJsonString();

        using HttpResponseMessage response = await HttpRetryHelper.SendWithRetryAsync(
            async ct =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(jsonBody, Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
                };
                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                callCts.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSec));
                return await _httpClient.SendAsync(req, callCts.Token).ConfigureAwait(false);
            },
            _options.MaxRetries,
            _delayAsync,
            cancellationToken).ConfigureAwait(false);

        string responseText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new LlmUnavailableException(
                FormattableString.Invariant($"Ollama request failed with HTTP {(int)response.StatusCode}."),
                Truncate(responseText, 500));
        }

        using JsonDocument doc = JsonDocument.Parse(responseText);
        if (_options.UseGenerateFallback)
        {
            if (doc.RootElement.TryGetProperty("response", out JsonElement respEl) &&
                respEl.ValueKind == JsonValueKind.String)
            {
                return respEl.GetString() ?? string.Empty;
            }
        }
        else
        {
            if (doc.RootElement.TryGetProperty("message", out JsonElement msgEl) &&
                msgEl.TryGetProperty("content", out JsonElement contentEl) &&
                contentEl.ValueKind == JsonValueKind.String)
            {
                return contentEl.GetString() ?? string.Empty;
            }
        }

        throw new LlmUnavailableException(
            "Ollama returned an unexpected response payload.",
            Truncate(responseText, 500));
    }

    private JsonObject BuildChatPayload(string systemPrompt, string userMessage, JsonNode? schemaNode)
    {
        return new JsonObject
        {
            ["model"] = _options.Model,
            ["stream"] = false,
            ["think"] = _options.Think,
            ["format"] = schemaNode,
            ["keep_alive"] = _options.KeepAlive,
            ["options"] = new JsonObject
            {
                ["temperature"] = _options.Temperature,
                ["num_ctx"] = _options.NumCtx,
            },
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = userMessage },
            },
        };
    }

    private JsonObject BuildGeneratePayload(string systemPrompt, string userMessage, JsonNode? schemaNode)
    {
        return new JsonObject
        {
            ["model"] = _options.Model,
            ["stream"] = false,
            ["think"] = _options.Think,
            ["format"] = schemaNode,
            ["keep_alive"] = _options.KeepAlive,
            ["system"] = systemPrompt,
            ["prompt"] = userMessage,
            ["options"] = new JsonObject
            {
                ["temperature"] = _options.Temperature,
                ["num_ctx"] = _options.NumCtx,
            },
        };
    }

    private static bool ContainsModel(string tagsJson, string requestedModel)
    {
        if (string.IsNullOrWhiteSpace(requestedModel))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(tagsJson);
            if (!doc.RootElement.TryGetProperty("models", out JsonElement models) ||
                models.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            string target = requestedModel.Trim();
            string targetWithLatest = target.Contains(':', StringComparison.Ordinal) ? target : $"{target}:latest";

            foreach (JsonElement item in models.EnumerateArray())
            {
                if (item.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
                {
                    string name = nameEl.GetString() ?? string.Empty;
                    if (string.Equals(name, target, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(name, targetWithLatest, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];
}
