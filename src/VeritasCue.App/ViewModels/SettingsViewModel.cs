using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VeritasCue.App.Services;
using VeritasCue.Core.Common;
using VeritasCue.Core.Models;
using VeritasCue.Core.Settings;
using VeritasCue.Llm;

namespace VeritasCue.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsStore _settingsStore;

    public ObservableCollection<string> AvailableWhisperModels { get; } = [];
    public IReadOnlyList<WhisperDevice> WhisperDevices { get; } = Enum.GetValues<WhisperDevice>();
    public IReadOnlyList<LanguageMode> LanguageModes { get; } = Enum.GetValues<LanguageMode>();
    public IReadOnlyList<string> Providers { get; } = ["ollama", "openai", "anthropic"];

    [ObservableProperty] private LanguageMode _languageMode;
    [ObservableProperty] private string _whisperModel = "ggml-large-v3-turbo-q5_0.bin";
    [ObservableProperty] private WhisperDevice _whisperDevice = WhisperDevice.Auto;
    [ObservableProperty] private string _whisperMaxThreadsText = string.Empty;
    [ObservableProperty] private bool _denoise;

    public int DetectedPhysicalCores { get; } = PhysicalCoreDetector.DetectPhysicalCoreCount();

    public string WhisperThreadsHint => FormattableString.Invariant(
        $"Leave empty to use all detected physical cores ({DetectedPhysicalCores}). Set a lower cap (e.g. {Math.Max(1, DetectedPhysicalCores - 2)}) to keep the PC responsive during transcription.");
    [ObservableProperty] private bool _enableDiarization = true;
    [ObservableProperty] private string _numSpeakersText = string.Empty;
    [ObservableProperty] private double _diarizationThreshold = 0.7;
    [ObservableProperty] private bool _enableVision;
    [ObservableProperty] private bool _enableLlm = true;
    [ObservableProperty] private double _baselineSec = 30.0;

    [ObservableProperty] private string _llmProvider = "ollama";
    [ObservableProperty] private string _llmEndpoint = "http://localhost:11434";
    [ObservableProperty] private string _llmModel = "qwen3.5:4b";
    [ObservableProperty] private string _apiKeyPlain = string.Empty;
    [ObservableProperty] private int _llmNumCtx = 8192;
    [ObservableProperty] private bool _llmThink;

    [ObservableProperty] private double _pitchRobustZ = 3.0;
    [ObservableProperty] private double _energyRobustZ = 3.0;
    [ObservableProperty] private double _rateRobustZ = 2.5;
    [ObservableProperty] private double _minPauseSec = 0.7;
    [ObservableProperty] private double _pauseVsBaselineFactor = 1.5;
    [ObservableProperty] private double _llmMinConfidence = 0.6;

    [ObservableProperty] private string _connectionStatus = string.Empty;
    [ObservableProperty] private bool _isTestingConnection;

    public SettingsViewModel(SettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
        DiscoverWhisperModels();
        LoadFrom(_settingsStore.Load());
    }

    public void LoadFrom(AppSettings s)
    {
        LanguageMode = s.LanguageMode;
        WhisperModel = s.WhisperModel;
        WhisperDevice = s.WhisperDevice;
        WhisperMaxThreadsText = s.WhisperMaxThreads?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        Denoise = s.Denoise;
        EnableDiarization = s.EnableDiarization;
        NumSpeakersText = s.NumSpeakers?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        DiarizationThreshold = s.DiarizationThreshold;
        EnableVision = s.EnableVision;
        EnableLlm = s.EnableLlm;
        BaselineSec = s.BaselineSec;
        LlmProvider = s.LlmProvider;
        LlmEndpoint = s.LlmEndpoint;
        LlmModel = s.LlmModel;
        LlmNumCtx = s.LlmNumCtx;
        LlmThink = s.LlmThink;
        ApiKeyPlain = SettingsStore.UnprotectApiKey(s.EncryptedApiKeyBase64) ?? string.Empty;

        PitchRobustZ = s.PitchRobustZ;
        EnergyRobustZ = s.EnergyRobustZ;
        RateRobustZ = s.RateRobustZ;
        MinPauseSec = s.MinPauseSec;
        PauseVsBaselineFactor = s.PauseVsBaselineFactor;
        LlmMinConfidence = s.LlmMinConfidence;

        if (!string.IsNullOrWhiteSpace(WhisperModel) && !AvailableWhisperModels.Contains(WhisperModel))
        {
            AvailableWhisperModels.Add(WhisperModel);
        }
    }

    public AppSettings BuildSettings()
    {
        int? numSpk = int.TryParse(NumSpeakersText.Trim(), out int n) && n > 0 ? n : null;
        int? whisperCap = int.TryParse(WhisperMaxThreadsText.Trim(), out int wt) && wt > 0 ? wt : null;
        return new AppSettings
        {
            LanguageMode = LanguageMode,
            WhisperModel = WhisperModel,
            WhisperDevice = WhisperDevice,
            WhisperMaxThreads = whisperCap,
            Denoise = Denoise,
            EnableDiarization = EnableDiarization,
            NumSpeakers = numSpk,
            DiarizationThreshold = Math.Clamp(DiarizationThreshold, 0.1, 1.5),
            EnableVision = EnableVision,
            EnableLlm = EnableLlm,
            BaselineSec = Math.Clamp(BaselineSec, 5.0, 300.0),
            LlmProvider = LlmProvider,
            LlmEndpoint = LlmEndpoint.Trim(),
            LlmModel = LlmModel.Trim(),
            LlmNumCtx = Math.Clamp(LlmNumCtx, 1024, 131072),
            LlmThink = LlmThink,
            EncryptedApiKeyBase64 = SettingsStore.ProtectApiKey(ApiKeyPlain),
            PitchRobustZ = PitchRobustZ,
            EnergyRobustZ = EnergyRobustZ,
            RateRobustZ = RateRobustZ,
            MinPauseSec = MinPauseSec,
            PauseVsBaselineFactor = PauseVsBaselineFactor,
            LlmMinConfidence = LlmMinConfidence,
        };
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        IsTestingConnection = true;
        ConnectionStatus = "Testing connection...";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            if (string.Equals(LlmProvider, "ollama", StringComparison.OrdinalIgnoreCase))
            {
                var client = new OllamaClient(http, new LlmOptions
                {
                    Provider = "ollama",
                    Endpoint = LlmEndpoint.Trim(),
                    Model = LlmModel.Trim(),
                    Think = LlmThink,
                    NumCtx = LlmNumCtx,
                });
                OllamaHealthStatus status = await client.CheckHealthAsync().ConfigureAwait(true);
                ConnectionStatus = status.Message;
            }
            else
            {
                using HttpResponseMessage resp = await http.GetAsync(LlmEndpoint.Trim()).ConfigureAwait(true);
                ConnectionStatus = FormattableString.Invariant($"Endpoint reachable (HTTP {(int)resp.StatusCode}).");
            }
        }
        catch (Exception ex)
        {
            ConnectionStatus = $"Connection failed: {ex.Message}";
        }
        finally
        {
            IsTestingConnection = false;
        }
    }

    private void DiscoverWhisperModels()
    {
        AvailableWhisperModels.Clear();
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "models", "whisper"),
            Path.Combine(Directory.GetCurrentDirectory(), "models", "whisper"),
        };

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            candidates.Add(Path.Combine(dir.FullName, "models", "whisper"));
            dir = dir.Parent;
        }

        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(path))
            {
                continue;
            }

            foreach (string file in Directory.GetFiles(path, "*.bin"))
            {
                found.Add(Path.GetFileName(file));
            }
        }

        if (found.Count == 0)
        {
            found.Add("ggml-large-v3-turbo-q5_0.bin");
        }

        foreach (string model in found.OrderBy(m => m, StringComparer.OrdinalIgnoreCase))
        {
            AvailableWhisperModels.Add(model);
        }
    }
}
