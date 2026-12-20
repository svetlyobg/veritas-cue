using System.Net;

namespace VeritasCue.Llm;

/// <summary>
/// Polly-free HTTP retry helper per SPEC §6.7: 2 retries with 2 s / 8 s backoff
/// on transient errors (5xx, 408, connection refused / <see cref="HttpRequestException"/>).
/// </summary>
internal static class HttpRetryHelper
{
    private static readonly TimeSpan[] BackoffDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(8),
    ];

    public static async Task<HttpResponseMessage> SendWithRetryAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> sendAsync,
        int maxRetries,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        CancellationToken cancellationToken = default)
    {
        int retries = Math.Max(0, maxRetries);
        Func<TimeSpan, CancellationToken, Task> delay = delayAsync ?? Task.Delay;

        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                HttpResponseMessage response = await sendAsync(cancellationToken).ConfigureAwait(false);
                if (!IsTransientStatusCode(response.StatusCode) || attempt >= retries)
                {
                    return response;
                }

                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < retries)
            {
                // Transient network/connection error: retry with backoff.
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < retries)
            {
                // Request timeout (not caller cancellation): retry with backoff.
            }

            TimeSpan wait = attempt < BackoffDelays.Length ? BackoffDelays[attempt] : BackoffDelays[^1];
            await delay(wait, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode)
    {
        int code = (int)statusCode;
        return code == 408 || code == 429 || (code >= 500 && code <= 599);
    }
}
