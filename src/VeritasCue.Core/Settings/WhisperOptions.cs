namespace VeritasCue.Core.Settings;

public sealed class WhisperOptions
{
    public const string SectionName = "Whisper";

    public string? NativeLibraryPath { get; set; }

    public int? Threads { get; set; }
}
