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
    private readonly object _factoryLock = new();
    private readonly Dictionary<string, WhisperFactory> _factories = new(StringComparer.OrdinalIgnoreCase);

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

        lock (_factoryLock)
        {
            if (_factories.TryGetValue(fullPath, out WhisperFactory? existing))
            {
                return existing;
            }

            WhisperFactory created = WhisperFactory.FromPath(fullPath);
            _factories[fullPath] = created;
            return created;
        }
    }

    public void Invalidate(string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            return;
        }

        string fullPath = Path.GetFullPath(modelPath);
        WhisperFactory? removed = null;
        lock (_factoryLock)
        {
            if (_factories.TryGetValue(fullPath, out WhisperFactory? existing))
            {
                removed = existing;
                _factories.Remove(fullPath);
            }
        }

        removed?.Dispose();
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
        List<WhisperFactory> toDispose;
        lock (_factoryLock)
        {
            toDispose = [.. _factories.Values];
            _factories.Clear();
        }

        foreach (WhisperFactory factory in toDispose)
        {
            factory.Dispose();
        }
    }
}
