using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VeritasCue.Core.Models;
using VeritasCue.Core.Pipeline;
using VeritasCue.Core.Serialization;
using VeritasCue.Core.Settings;

namespace VeritasCue.App.Services;

public sealed class AppSettings
{
    public LanguageMode LanguageMode { get; set; } = LanguageMode.AutoCodeSwitch;
    public string WhisperModel { get; set; } = "ggml-large-v3-turbo-q5_0.bin";
    public int? WhisperMaxThreads { get; set; }
    public WhisperDevice WhisperDevice { get; set; } = WhisperDevice.Auto;
    public bool Denoise { get; set; }
    public bool EnableDiarization { get; set; } = true;
    public int? NumSpeakers { get; set; }
    public double DiarizationThreshold { get; set; } = 0.7;
    public bool EnableVision { get; set; }
    public bool EnableLlm { get; set; } = true;
    public double BaselineSec { get; set; } = 30.0;

    public string LlmProvider { get; set; } = "ollama";
    public string LlmEndpoint { get; set; } = "http://localhost:11434";
    public string LlmModel { get; set; } = "qwen3.5:4b";
    public double LlmTemperature { get; set; } = 0.0;
    public int LlmNumCtx { get; set; } = 8192;
    public bool LlmThink { get; set; } = false;
    public string? EncryptedApiKeyBase64 { get; set; }

    public double PitchRobustZ { get; set; } = 3.0;
    public double EnergyRobustZ { get; set; } = 3.0;
    public double RateRobustZ { get; set; } = 2.5;
    public double MinPauseSec { get; set; } = 0.7;
    public double PauseVsBaselineFactor { get; set; } = 1.5;
    public double BlinkRateRobustZ { get; set; } = 2.5;
    public double GazeShiftDeg { get; set; } = 15.0;
    public double HeadMotionRobustZ { get; set; } = 3.0;
    public double LlmMinConfidence { get; set; } = 0.6;
    public int LlmMaxCuesPerWindow { get; set; } = 4;

    public AnalysisSettings ToAnalysisSettings(string? subjectSpeaker = null)
    {
        var thresholds = new Thresholds(
            PitchRobustZ: PitchRobustZ,
            EnergyRobustZ: EnergyRobustZ,
            RateRobustZ: RateRobustZ,
            MinPauseSec: MinPauseSec,
            PauseVsBaselineFactor: PauseVsBaselineFactor,
            BlinkRateRobustZ: BlinkRateRobustZ,
            GazeShiftDeg: GazeShiftDeg,
            HeadMotionRobustZ: HeadMotionRobustZ,
            LlmMinConfidence: LlmMinConfidence,
            LlmMaxCuesPerWindow: LlmMaxCuesPerWindow);

        LlmSettingsSnapshot? llmSnap = EnableLlm
            ? new LlmSettingsSnapshot(
                LlmProvider.Trim().ToLowerInvariant(),
                VeritasCue.Llm.LlmOptions.SanitizeEndpoint(LlmEndpoint),
                LlmModel.Trim(),
                LlmTemperature,
                LlmNumCtx)
            : null;

        return new AnalysisSettings(
            LanguageMode: LanguageMode,
            WhisperModel: WhisperModel,
            Denoise: Denoise,
            EnableVision: EnableVision,
            EnableLlm: EnableLlm,
            BaselineSec: BaselineSec,
            SubjectRanges: null,
            Llm: llmSnap,
            Thresholds: thresholds,
            EnableDiarization: EnableDiarization,
            NumSpeakers: NumSpeakers,
            DiarizationThreshold: DiarizationThreshold,
            SubjectSpeaker: subjectSpeaker);
    }
}

/// <summary>
/// Persists user settings in <c>%APPDATA%\VeritasCue\settings.json</c> with DPAPI CurrentUser
/// encryption for cloud API keys (SPEC §3.3 &amp; §6.7).
/// </summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly string _settingsPath;

    public SettingsStore(string? settingsPath = null)
    {
        _settingsPath = string.IsNullOrWhiteSpace(settingsPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VeritasCue",
                "settings.json")
            : settingsPath;
    }

    public string SettingsPath => _settingsPath;

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath, Encoding.UTF8);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults if settings file is corrupted.
        }

        return new AppSettings();
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string json = JsonSerializer.Serialize(settings, JsonOpts);
        await JobStore.WriteTextAtomicAsync(_settingsPath, json, cancellationToken).ConfigureAwait(false);
    }

    public static string? ProtectApiKey(string? plainKey)
    {
        if (string.IsNullOrWhiteSpace(plainKey))
        {
            return null;
        }

        byte[] plainBytes = Encoding.UTF8.GetBytes(plainKey.Trim());
        byte[] cipher = ProtectedData.Protect(plainBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(cipher);
    }

    public static string? UnprotectApiKey(string? encryptedBase64)
    {
        if (string.IsNullOrWhiteSpace(encryptedBase64))
        {
            return null;
        }

        try
        {
            byte[] cipher = Convert.FromBase64String(encryptedBase64);
            byte[] plainBytes = ProtectedData.Unprotect(cipher, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch
        {
            return null;
        }
    }
}
