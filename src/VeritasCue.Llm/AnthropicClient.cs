using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Exceptions;

namespace VeritasCue.Llm;

/// <summary>
/// Anthropic Messages API client (<c>/v1/messages</c>) with structured JSON enforced via tool-use schema (SPEC §3.3).
/// </summary>
public sealed class AnthropicClient : ILlmClient
{
    private const string ToolName = "emit_structured_response";
    private const string AnthropicVersion = "2023-06-01";

    private readonly HttpClient _httpClient;
    private readonly LlmOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task>? _delayAsync;

    public AnthropicClient(
        HttpClient httpClient,
        LlmOptions options,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _delayAsync = delayAsync;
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
        string url = baseUrl.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/v1/messages";

        JsonNode? schemaNode = JsonNode.Parse(jsonSchema);
        var payload = new JsonObject
        {
            ["model"] = _options.Model,
            ["max_tokens"] = 2048,
            ["temperature"] = _options.Temperature,
            ["system"] = systemPrompt,
            ["tools"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = ToolName,
                    ["description"] = "Return the structured JSON analysis matching the schema.",
                    ["input_schema"] = schemaNode,
                },
            },
            ["tool_choice"] = new JsonObject
            {
                ["type"] = "tool",
                ["name"] = ToolName,
            },
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = userMessage },
            },
        };

        string jsonBody = payload.ToJsonString();

        using HttpResponseMessage response = await HttpRetryHelper.SendWithRetryAsync(
            async ct =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(jsonBody, Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
                };
                if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                {
                    req.Headers.Add("x-api-key", _options.ApiKey);
                }

                req.Headers.Add("anthropic-version", AnthropicVersion);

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
                FormattableString.Invariant($"Anthropic endpoint returned HTTP {(int)response.StatusCode}."),
                responseText.Length <= 500 ? responseText : responseText[..500]);
        }

        using JsonDocument doc = JsonDocument.Parse(responseText);
        if (doc.RootElement.TryGetProperty("content", out JsonElement content) &&
            content.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement block in content.EnumerateArray())
            {
                if (block.TryGetProperty("type", out JsonElement typeEl) &&
                    string.Equals(typeEl.GetString(), "tool_use", StringComparison.Ordinal) &&
                    block.TryGetProperty("input", out JsonElement inputEl))
                {
                    return inputEl.GetRawText();
                }
            }
        }

        throw new LlmUnavailableException("Anthropic endpoint returned no tool_use JSON block.");
    }
}
