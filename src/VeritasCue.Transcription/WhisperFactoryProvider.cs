using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using VeritasCue.Core.Exceptions;
using VeritasCue.Core.Settings;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace VeritasCue.Transcription;

public sealed class WhisperFactoryProvider : IDisposable
{
    private static readonly object RuntimeInitLock = new();
    private static bool _runtimeConfigured;

    private readonly WhisperOptions _options;
    private readonly ConcurrentDictionary<string, Lazy<WhisperFactory>> _factories = new(StringComparer.OrdinalIgnoreCase);

    public WhisperFactoryProvider(IOptions<WhisperOptions>? options = null)
    {
        _options = options?.Value ?? new WhisperOptions();
    }

    public WhisperFactory GetFactory(string modelPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        string fullPath = Path.GetFullPath(modelPath);
        if (!File.Exists(fullPath))
        {
            throw new ModelNotFoundException(Path.GetFileName(fullPath), fullPath);
        }

        EnsureRuntimeConfigured();

        Lazy<WhisperFactory> lazy = _factories.GetOrAdd(
            fullPath,
            path => new Lazy<WhisperFactory>(() => WhisperFactory.FromPath(path), LazyThreadSafetyMode.ExecutionAndPublication));

        return lazy.Value;
    }

    private void EnsureRuntimeConfigured()
    {
        if (_runtimeConfigured)
        {
            return;
        }

        lock (RuntimeInitLock)
        {
            if (_runtimeConfigured)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(_options.NativeLibraryPath))
            {
                RuntimeOptions.LibraryPath = _options.NativeLibraryPath;
            }
            else
            {
                RuntimeOptions.RuntimeLibraryOrder =
                [
                    RuntimeLibrary.Cuda,
                    RuntimeLibrary.Vulkan,
                    RuntimeLibrary.Cpu,
                ];
            }

            _runtimeConfigured = true;
        }
    }

    public void Dispose()
    {
        foreach (Lazy<WhisperFactory> lazy in _factories.Values)
        {
            if (lazy.IsValueCreated)
            {
                lazy.Value.Dispose();
            }
        }
        _factories.Clear();
    }
}
