using System.Diagnostics;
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
    private readonly Dictionary<(string Path, bool UseGpu), WhisperFactory> _factories = new();

    public event Action<string, string?>? RuntimeLoaded;

    public RuntimeLibrary? LoadedLibrary => RuntimeOptions.LoadedLibrary;

    public string LoadedRuntimeLabel { get; private set; } = "Uninitialized";

    public string? LastFallbackNote { get; private set; }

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

        WhisperDevice requested = _options.Device;
        EnsureRuntimeConfigured(requested);

        bool wantGpu = requested != WhisperDevice.Cpu;
        var cacheKey = (fullPath.ToUpperInvariant(), wantGpu);

        lock (_factoryLock)
        {
            if (_factories.TryGetValue(cacheKey, out WhisperFactory? existing))
            {
                return existing;
            }

            WhisperFactory created;
            string? initError = null;
            bool actualUseGpu = wantGpu;

            try
            {
                created = WhisperFactory.FromPath(fullPath, new WhisperFactoryOptions { UseGpu = wantGpu });
            }
            catch (Exception ex) when (wantGpu)
            {
                initError = ex.Message;
                actualUseGpu = false;
                Trace.TraceWarning(
                    FormattableString.Invariant($"Whisper GPU ({requested}) initialization failed; falling back to CPU: {ex.Message}"));

                created = WhisperFactory.FromPath(fullPath, new WhisperFactoryOptions { UseGpu = false });
                cacheKey = (fullPath.ToUpperInvariant(), false);
            }

            RuntimeLibrary? loaded = RuntimeOptions.LoadedLibrary;
            bool effectiveGpu = actualUseGpu && IsGpuLibrary(loaded);
            (string label, string? fallbackNote) = EvaluateRuntimeOutcome(requested, loaded, effectiveGpu, initError);

            LoadedRuntimeLabel = label;
            LastFallbackNote = fallbackNote;

            string logMsg = FormattableString.Invariant(
                $"Whisper runtime loaded: {label} (requested: {requested}, library: {loaded?.ToString() ?? "unknown"})");
            if (!string.IsNullOrWhiteSpace(fallbackNote))
            {
                Trace.TraceWarning($"{logMsg}. Note: {fallbackNote}");
            }
            else
            {
                Trace.TraceInformation(logMsg);
            }

            RuntimeLoaded?.Invoke(logMsg, fallbackNote);

            _factories[cacheKey] = created;
            return created;
        }
    }

    public void Invalidate(string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            return;
        }

        string upperPath = Path.GetFullPath(modelPath).ToUpperInvariant();
        var removed = new List<WhisperFactory>();
        lock (_factoryLock)
        {
            List<(string Path, bool UseGpu)> keys = _factories.Keys
                .Where(k => string.Equals(k.Path, upperPath, StringComparison.Ordinal))
                .ToList();

            foreach ((string Path, bool UseGpu) key in keys)
            {
                removed.Add(_factories[key]);
                _factories.Remove(key);
            }
        }

        foreach (WhisperFactory factory in removed)
        {
            factory.Dispose();
        }
    }

    internal static List<RuntimeLibrary> BuildRuntimeOrder(WhisperDevice device) => device switch
    {
        WhisperDevice.Cpu => [RuntimeLibrary.Cpu],
        WhisperDevice.Vulkan => [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu],
        WhisperDevice.Cuda => [RuntimeLibrary.Cuda12, RuntimeLibrary.Cuda, RuntimeLibrary.Cpu],
        _ => [RuntimeLibrary.Cuda12, RuntimeLibrary.Cuda, RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu],
    };

    internal static bool IsGpuLibrary(RuntimeLibrary? library) => library is
        RuntimeLibrary.Cuda12 or
        RuntimeLibrary.Cuda or
        RuntimeLibrary.Vulkan or
        RuntimeLibrary.CoreML or
        RuntimeLibrary.OpenVino;

    internal static (string Label, string? FallbackNote) EvaluateRuntimeOutcome(
        WhisperDevice requested,
        RuntimeLibrary? loaded,
        bool effectiveGpu,
        string? initError)
    {
        if (!string.IsNullOrWhiteSpace(initError))
        {
            return (
                "CPU (fallback)",
                $"Whisper GPU ({requested}) failed to initialize ({initError}); fell back to CPU.");
        }

        if (requested == WhisperDevice.Cpu)
        {
            return ("CPU", null);
        }

        if (requested == WhisperDevice.Cuda)
        {
            if (effectiveGpu && loaded is RuntimeLibrary.Cuda12 or RuntimeLibrary.Cuda)
            {
                return (FormatLibraryLabel(loaded, effectiveGpu), null);
            }

            return (
                "CPU (fallback)",
                "Whisper CUDA runtime unavailable; fell back to CPU.");
        }

        if (requested == WhisperDevice.Vulkan)
        {
            if (effectiveGpu && loaded == RuntimeLibrary.Vulkan)
            {
                return ("Vulkan", null);
            }

            return (
                "CPU (fallback)",
                "Whisper Vulkan runtime unavailable; fell back to CPU.");
        }

        // Auto mode
        return (FormatLibraryLabel(loaded, effectiveGpu), null);
    }

    private static string FormatLibraryLabel(RuntimeLibrary? loaded, bool effectiveGpu)
    {
        if (!effectiveGpu)
        {
            return "CPU";
        }

        return loaded switch
        {
            RuntimeLibrary.Cuda12 => "CUDA (Cuda12)",
            RuntimeLibrary.Cuda => "CUDA",
            RuntimeLibrary.Vulkan => "Vulkan",
            RuntimeLibrary.CoreML => "CoreML",
            RuntimeLibrary.OpenVino => "OpenVINO",
            _ => "CPU",
        };
    }

    private void EnsureRuntimeConfigured(WhisperDevice device)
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
            else if (RuntimeOptions.LoadedLibrary is null)
            {
                RuntimeOptions.RuntimeLibraryOrder = BuildRuntimeOrder(device);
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
