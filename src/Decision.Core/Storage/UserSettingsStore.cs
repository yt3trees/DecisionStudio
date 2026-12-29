using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Decision.Core.Storage;

public sealed class UserSettings
{
    public string? ProfilesDir { get; set; }

    /// <summary>Live decision provider used when a request names no explicit model: "copilot" (default), "jev", "openai" or "foundry".</summary>
    public string? DecisionProvider { get; set; }

    /// <summary>
    /// TypeSafe AI (Jev) API key. Encrypted with DPAPI on Windows; stored with owner-only (0600) permissions on Unix.
    /// When unset, the TYPESAFE_API_KEY environment variable is used.
    /// </summary>
    public string? JevApiKey { get; set; }

    /// <summary>Model id passed to Jev when the provider is "jev" and no model is given (default "jev-latest").</summary>
    public string? JevDefaultModel { get; set; }

    /// <summary>OpenAI API key (DPAPI on Windows; 0600 file permissions on Unix). When unset, OPENAI_API_KEY is used.</summary>
    public string? OpenAiApiKey { get; set; }

    /// <summary>OpenAI base URL override for OpenAI-compatible servers (default https://api.openai.com/v1, then OPENAI_BASE_URL).</summary>
    public string? OpenAiBaseUrl { get; set; }

    /// <summary>OpenAI model id (without "openai:") used when the provider is "openai" and no model is given.</summary>
    public string? OpenAiDefaultModel { get; set; }

    /// <summary>Microsoft Foundry / Azure OpenAI API key (DPAPI on Windows; 0600 file permissions on Unix). When unset, AZURE_OPENAI_API_KEY is used.</summary>
    public string? FoundryApiKey { get; set; }

    /// <summary>Microsoft Foundry resource endpoint. When unset, AZURE_OPENAI_ENDPOINT is used.</summary>
    public string? FoundryEndpoint { get; set; }

    /// <summary>Foundry deployment name (without "foundry:") used when the provider is "foundry" and no model is given.</summary>
    public string? FoundryDefaultDeployment { get; set; }

    /// <summary>The AI watch hook. Null until it is first set up.</summary>
    public Decision.Core.Guard.GuardSettings? Guard { get; set; }
}

public sealed class UserSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string FilePath { get; }

    public UserSettingsStore(string? filePath = null)
    {
        FilePath = Path.GetFullPath(ResolveFilePath(filePath));
    }

    public static string ResolveFilePath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return explicitPath;
        }

        var envPath = Environment.GetEnvironmentVariable("DECISION_SETTINGS_FILE");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            return envPath;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "DecisionStudio", "settings.json");
        }

        return Path.Combine(AppContext.BaseDirectory, "settings.json");
    }

    public UserSettings Load()
    {
        lock (StoreFileLock.GetInProcessLock(FilePath))
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return new UserSettings();
                }

                var json = StoreFileLock.ReadAllTextWithRetry(FilePath);
                var settings = JsonSerializer.Deserialize<UserSettings>(json, JsonOptions) ?? new UserSettings();
                return UnprotectKeys(settings);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return new UserSettings();
            }
        }
    }

    private UserSettings LoadForWrite()
    {
        if (!File.Exists(FilePath))
        {
            return new UserSettings();
        }

        var json = StoreFileLock.ReadAllTextWithRetry(FilePath);
        var settings = JsonSerializer.Deserialize<UserSettings>(json, JsonOptions)
            ?? throw new InvalidDataException($"Settings file '{FilePath}' is empty or invalid JSON.");
        return UnprotectKeys(settings);
    }

    public void Save(UserSettings settings)
    {
        StoreFileLock.WithWriteLock(FilePath, () => SaveUnlocked(settings));
    }

    private void SaveUnlocked(UserSettings settings)
    {
        var copy = new UserSettings
        {
            ProfilesDir = settings.ProfilesDir,
            DecisionProvider = settings.DecisionProvider,
            JevApiKey = PipelineSecretStore.ProtectForSettings(settings.JevApiKey),
            JevDefaultModel = settings.JevDefaultModel,
            OpenAiApiKey = PipelineSecretStore.ProtectForSettings(settings.OpenAiApiKey),
            OpenAiBaseUrl = settings.OpenAiBaseUrl,
            OpenAiDefaultModel = settings.OpenAiDefaultModel,
            FoundryApiKey = PipelineSecretStore.ProtectForSettings(settings.FoundryApiKey),
            FoundryEndpoint = settings.FoundryEndpoint,
            FoundryDefaultDeployment = settings.FoundryDefaultDeployment,
            Guard = settings.Guard
        };
        var json = JsonSerializer.Serialize(copy, JsonOptions);
        StoreFileLock.WriteAllTextAtomic(FilePath, json, ownerOnly: true);
    }

    private static UserSettings UnprotectKeys(UserSettings settings)
    {
        settings.JevApiKey = PipelineSecretStore.UnprotectForSettings(settings.JevApiKey);
        settings.OpenAiApiKey = PipelineSecretStore.UnprotectForSettings(settings.OpenAiApiKey);
        settings.FoundryApiKey = PipelineSecretStore.UnprotectForSettings(settings.FoundryApiKey);
        return settings;
    }

    public string? GetProfilesDir()
    {
        var value = Load().ProfilesDir;
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public void SetProfilesDir(string? profilesDir)
    {
        var normalized = string.IsNullOrWhiteSpace(profilesDir) ? null : Path.GetFullPath(profilesDir.Trim());
        Update(settings => settings.ProfilesDir = normalized);
    }

    public const string ProviderCopilot = "copilot";
    public const string ProviderJev = "jev";
    public const string ProviderOpenAi = "openai";
    public const string ProviderFoundry = "foundry";
    public const string DefaultJevModel = "jev-latest";

    public static readonly string[] Providers = [ProviderCopilot, ProviderJev, ProviderOpenAi, ProviderFoundry];

    public static bool IsKnownProvider(string? provider) =>
        Providers.Contains(provider?.Trim().ToLowerInvariant());

    public static string NormalizeProvider(string? provider)
    {
        var p = provider?.Trim().ToLowerInvariant();
        return p is not null && Providers.Contains(p) ? p : ProviderCopilot;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Reads, changes and saves the settings under the cross-process store lock without overwriting unreadable files.</summary>
    public void Update(Action<UserSettings> change)
    {
        StoreFileLock.WithWriteLock(FilePath, () =>
        {
            var settings = LoadForWrite();
            change(settings);
            SaveUnlocked(settings);
        });
    }

    public string? GetOpenAiApiKey() => Clean(Load().OpenAiApiKey);
    public string? GetOpenAiBaseUrl() => Clean(Load().OpenAiBaseUrl);
    public string? GetOpenAiDefaultModel() => Clean(Load().OpenAiDefaultModel);
    public string? GetFoundryApiKey() => Clean(Load().FoundryApiKey);
    public string? GetFoundryEndpoint() => Clean(Load().FoundryEndpoint);
    public string? GetFoundryDefaultDeployment() => Clean(Load().FoundryDefaultDeployment);

    public string GetDecisionProvider() => NormalizeProvider(Load().DecisionProvider);

    public void SetDecisionProvider(string? provider)
    {
        var normalized = NormalizeProvider(provider);
        Update(settings => settings.DecisionProvider = normalized);
    }

    /// <summary>Returns the API key saved in the settings file (decrypted on Windows), or null.</summary>
    public string? GetJevApiKey()
    {
        var value = Load().JevApiKey;
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public void SetJevApiKey(string? apiKey)
    {
        var cleaned = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        Update(settings => settings.JevApiKey = cleaned);
    }

    public string GetJevDefaultModel()
    {
        var value = Load().JevDefaultModel;
        return string.IsNullOrWhiteSpace(value) ? DefaultJevModel : value.Trim();
    }

    public void SetJevDefaultModel(string? model)
    {
        var cleaned = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        Update(settings => settings.JevDefaultModel = cleaned);
    }
}
