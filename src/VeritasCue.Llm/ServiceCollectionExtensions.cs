using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using VeritasCue.Core.Abstractions;

namespace VeritasCue.Llm;

public static class ServiceCollectionExtensions
{
    public const string HttpClientName = "VeritasCue.Llm";

    public static IServiceCollection AddVeritasLlm(this IServiceCollection services)
    {
        services.AddHttpClient(HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        services.AddSingleton(_ => new PromptLibrary());
        services.AddSingleton<ILlmClient>(sp =>
        {
            IHttpClientFactory factory = sp.GetRequiredService<IHttpClientFactory>();
            HttpClient httpClient = factory.CreateClient(HttpClientName);
            LlmOptions options = sp.GetRequiredService<IOptions<LlmOptions>>().Value;

            return options.Provider.Trim().ToLowerInvariant() switch
            {
                "ollama" => new OllamaClient(httpClient, options),
                "openai" or "openai-compatible" => new OpenAiCompatibleClient(httpClient, options),
                "anthropic" => new AnthropicClient(httpClient, options),
                _ => new OllamaClient(httpClient, options),
            };
        });
        services.AddSingleton<ILinguisticAnalyzer, LinguisticAnalyzer>();
        return services;
    }
}
