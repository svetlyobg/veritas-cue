using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VeritasCue.Core.Abstractions;
using VeritasCue.Core.Exceptions;

namespace VeritasCue.Llm;

/// <summary>
/// OpenAI-compatible chat completions client (<c>/v1/chat/completions</c>) with structured
/// <c>response_format: { type: "json_schema" }</c> enforcement (SPEC §3.3).
/// </summary>
public sealed class OpenAiCompatibleClient : ILlmClient
{
    private readonly HttpClient _httpClient;
    private readonly LlmOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task>? _delayAsync;

    public OpenAiCompatibleClient(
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
        string url = baseUrl.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? $"{baseUrl}/chat/completions"
                : $"{baseUrl}/v1/chat/completions";

        JsonNode? schemaNode = JsonNode.Parse(jsonSchema);
        var payload = new JsonObject
        {
            ["model"] = _options.Model,
            ["temperature"] = _options.Temperature,
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject
                {
                    ["name"] = "veritas_cue_response",
                    ["strict"] = false,
                    ["schema"] = schemaNode,
                },
            },
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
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
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
                }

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
                FormattableString.Invariant($"OpenAI-compatible endpoint returned HTTP {(int)response.StatusCode}."),
                responseText.Length <= 500 ? responseText : responseText[..500]);
        }

        using JsonDocument doc = JsonDocument.Parse(responseText);
        if (doc.RootElement.TryGetProperty("choices", out JsonElement choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            JsonElement first = choices[0];
            if (first.TryGetProperty("message", out JsonElement msg) &&
                msg.TryGetProperty("content", out JsonElement content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString() ?? string.Empty;
            }
        }

        throw new LlmUnavailableException("OpenAI-compatible endpoint returned an unexpected response payload.");
    }
}
