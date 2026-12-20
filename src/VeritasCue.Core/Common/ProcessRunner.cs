using System.Diagnostics;
using System.Text;
using VeritasCue.Core.Serialization;

namespace VeritasCue.Core.Common;

public sealed record ProcessRunRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    TimeSpan? Timeout = null,
    Action<string>? OnStdoutLine = null,
    Action<string>? OnStderrLine = null,
    bool CaptureStdout = true);

public sealed record ProcessRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardErrorTail);

public static class ProcessRunner
{
    public const int DefaultStderrTailBytes = 8 * 1024;

    public static async Task<ProcessRunResult> RunAsync(
        ProcessRunRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FileName);

        var startInfo = new ProcessStartInfo
        {
            FileName = request.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            StandardOutputEncoding = VeritasJson.Utf8NoBom,
            StandardErrorEncoding = VeritasJson.Utf8NoBom,
        };

        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            startInfo.WorkingDirectory = request.WorkingDirectory;
        }

        foreach (string arg in request.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (request.Environment is not null)
        {
            foreach (KeyValuePair<string, string> kv in request.Environment)
            {
                startInfo.Environment[kv.Key] = kv.Value;
            }
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start process '{request.FileName}'.");
        }

        using var timeoutCts = request.Timeout.HasValue
            ? new CancellationTokenSource(request.Timeout.Value)
            : null;
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        using CancellationTokenRegistration killRegistration = linkedCts.Token.Register(() => TryKillTree(process));

        var stdoutBuffer = request.CaptureStdout ? new StringBuilder() : null;
        var stderrTail = new RollingTailBuffer(DefaultStderrTailBytes);

        Task stdoutTask = ReadLinesAsync(
            process.StandardOutput,
            line =>
            {
                if (stdoutBuffer is not null)
                {
                    if (stdoutBuffer.Length > 0)
                    {
                        stdoutBuffer.Append('\n');
                    }
                    stdoutBuffer.Append(line);
                }
                request.OnStdoutLine?.Invoke(line);
            },
            linkedCts.Token);

        Task stderrTask = ReadLinesAsync(
            process.StandardError,
            line =>
            {
                stderrTail.AppendLine(line);
                request.OnStderrLine?.Invoke(line);
            },
            linkedCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(process);
            if (timeoutCts is not null && timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Process '{request.FileName}' timed out after {request.Timeout!.Value.TotalSeconds:0.#}s.");
            }
            throw;
        }

        return new ProcessRunResult(
            process.ExitCode,
            stdoutBuffer?.ToString() ?? string.Empty,
            stderrTail.ToString());
    }

    private static async Task ReadLinesAsync(
        StreamReader reader,
        Action<string> onLine,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }
                onLine(line);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when process is cancelled and killed.
        }
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore races where the process exits between check and kill.
        }
    }

    private sealed class RollingTailBuffer
    {
        private readonly int _maxBytes;
        private readonly Queue<(string Line, int ByteCount)> _lines = new();
        private int _currentBytes;

        public RollingTailBuffer(int maxBytes)
        {
            _maxBytes = maxBytes;
        }

        public void AppendLine(string line)
        {
            int byteCount = Encoding.UTF8.GetByteCount(line) + 1;
            if (byteCount > _maxBytes)
            {
                _lines.Clear();
                _currentBytes = 0;
                string truncated = TruncateTailUtf8(line, _maxBytes);
                int truncatedBytes = Encoding.UTF8.GetByteCount(truncated) + 1;
                _lines.Enqueue((truncated, truncatedBytes));
                _currentBytes = truncatedBytes;
                return;
            }

            _lines.Enqueue((line, byteCount));
            _currentBytes += byteCount;

            while (_currentBytes > _maxBytes && _lines.Count > 1)
            {
                (_, int removed) = _lines.Dequeue();
                _currentBytes -= removed;
            }
        }

        public override string ToString()
        {
            return string.Join('\n', _lines.Select(item => item.Line));
        }

        private static string TruncateTailUtf8(string value, int maxBytes)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length <= maxBytes)
            {
                return value;
            }

            int start = bytes.Length - maxBytes;
            // Advance past UTF-8 continuation bytes (10xxxxxx) so we never split a multi-byte character.
            while (start < bytes.Length && (bytes[start] & 0b1100_0000) == 0b1000_0000)
            {
                start++;
            }

            return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        }
    }
}
