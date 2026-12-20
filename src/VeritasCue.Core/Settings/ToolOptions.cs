namespace VeritasCue.Core.Settings;

public sealed class ToolOptions
{
    public const string SectionName = "Tools";

    public string? ToolsDirectory { get; set; }

    public string? ModelsDirectory { get; set; }

    public Dictionary<string, string> ToolOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
