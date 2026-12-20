using System.Text;
using VeritasCue.Core.Pipeline;

namespace VeritasCue.Llm;

/// <summary>
/// Loads LLM prompt and JSON schema files from <c>prompts/</c> (output directory or repo root)
/// and provides the Pass B / Pass C task prompts per SPEC §5.1–5.4.
/// </summary>
public sealed class PromptLibrary
{
    public const string PassASystemFile = "linguistic-system.md";
    public const string PassASchemaFile = "linguistic-window.schema.json";
    public const string PassBSchemaFile = "claims-extract.schema.json";
    public const string PassCSchemaFile = "contradiction.schema.json";

    private const string SharedOutputRules =
        """
        OUTPUT RULES
        - Return ONLY JSON matching the provided schema. No prose outside JSON.
        - Copy transcript quotes verbatim in their original language (Cyrillic stays Cyrillic).
        - Keep explanations neutral and in English, max 2 sentences. Never use the words "lie", "lying", "deceptive", "dishonest", "guilty".
        - An empty list is a common and correct answer.
        """;

    private const string PassBTaskPrompt =
        """
        Extract atomic factual claims the SUBJECT speaker makes (ignore other speakers' lines) about events, times, places, people,
        quantities and their own actions. One claim = one checkable statement.
        Skip opinions, feelings, rhetorical questions and claims about the future.
        Keep "text" in the original language. Normalize times ("в 8 вечерта" -> timeReference "20:00")
        when unambiguous; otherwise copy the phrase. Return JSON per schema.
        """;

    private const string PassCTaskPrompt =
        """
        Below is a numbered list of claims made by ONE speaker in one recording, with
        timestamps. Find pairs of claims that cannot both be true. Ignore:
        - corrections the speaker explicitly makes ("не, всъщност...", "sorry, I mean...")
        - different levels of precision ("вечерта" vs "около 8") — not a contradiction
        - claims that may refer to different events, people or times
        - likely speech-recognition errors (numbers that sound alike: "петнадесет"/"петдесет",
          "fifteen"/"fifty") — if this is the only difference, skip it
        Return JSON per schema. An empty list is common and correct.
        """;

    private readonly string _promptsDirectory;

    public PromptLibrary(string? promptsDirectory = null)
    {
        _promptsDirectory = ResolvePromptsDirectory(promptsDirectory);
    }

    public string PromptsDirectory => _promptsDirectory;

    public string GetPassASystemPrompt() => ReadPromptFile(PassASystemFile);

    public string GetPassASchema() => ReadPromptFile(PassASchemaFile);

    public string GetPassBSystemPrompt() => $"{PassBTaskPrompt}\n\n{SharedOutputRules}";

    public string GetPassBSchema() => ReadPromptFile(PassBSchemaFile);

    public string GetPassCSystemPrompt() => $"{PassCTaskPrompt}\n\n{SharedOutputRules}";

    public string GetPassCSchema() => ReadPromptFile(PassCSchemaFile);

    public string ComputePromptsHash()
    {
        string combined = string.Join('\n',
            GetPassASystemPrompt(),
            GetPassASchema(),
            GetPassBSchema(),
            GetPassCSchema());
        return JobStore.ComputeSha256Hex(combined);
    }

    private string ReadPromptFile(string fileName)
    {
        string path = Path.Combine(_promptsDirectory, fileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Prompt file '{fileName}' not found in '{_promptsDirectory}'.", path);
        }

        return File.ReadAllText(path, Encoding.UTF8);
    }

    private static string ResolvePromptsDirectory(string? explicitDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir) && Directory.Exists(explicitDir))
        {
            return Path.GetFullPath(explicitDir);
        }

        string appDirCandidate = Path.Combine(AppContext.BaseDirectory, "prompts");
        if (Directory.Exists(appDirCandidate))
        {
            return appDirCandidate;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "prompts");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, PassASystemFile)))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        string cwdCandidate = Path.Combine(Directory.GetCurrentDirectory(), "prompts");
        if (Directory.Exists(cwdCandidate))
        {
            return cwdCandidate;
        }

        return appDirCandidate;
    }
}
