namespace VeritasCue.Core.Settings;

public enum WhisperDevice
{
    Auto,
    Cpu,
    Vulkan,
    Cuda,
}

public sealed class WhisperOptions
{
    public const string SectionName = "Whisper";

    public string? NativeLibraryPath { get; set; }

    public int? Threads { get; set; }

    public WhisperDevice Device { get; set; } = WhisperDevice.Auto;
}
