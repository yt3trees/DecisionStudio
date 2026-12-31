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
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dir = ResolveDefaultDirectory(OperatingSystem.IsMacOS(), localAppData, userProfile, AppContext.BaseDirectory);
        var target = Path.Combine(dir, "settings.json");

        if (OperatingSystem.IsMacOS())
        {
            TryMigrateLegacyFile(ResolveLegacyDirectory(localAppData, userProfile), "settings.json", target);
        }

        return target;
    }

    internal static string ResolveDefaultDirectory(bool isMacOs, string? localAppData, string? userProfile, string baseDirectory)
    {
        if (isMacOs && !string.IsNullOrWhiteSpace(userProfile))
        {
            return Path.Combine(userProfile, "Library", "Application Support", "DecisionStudio");
        }

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "DecisionStudio");
        }

        return baseDirectory;
    }

    internal static string ResolveLegacyDirectory(string? localAppData, string? userProfile)
    {
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "DecisionStudio");
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            return Path.Combine(userProfile, ".local", "share", "DecisionStudio");
        }

        return string.Empty;
    }

    internal static void TryMigrateLegacyFile(string legacyDir, string fileName, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(legacyDir))
        {
            return;
        }

        try
        {
            MigrateLegacyFileIfNeeded(Path.Combine(legacyDir, fileName), targetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep startup working even if the legacy folder cannot be read.
        }
    }

    /// <summary>Copies a legacy Unix file to the target path with 0600 permissions when the target does not exist yet.</summary>
    internal static bool MigrateLegacyFileIfNeeded(string legacyPath, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(legacyPath) || string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        var fullLegacy = Path.GetFullPath(legacyPath);
        var fullTarget = Path.GetFullPath(targetPath);
        if (string.Equals(fullLegacy, fullTarget, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (File.Exists(fullTarget) || !File.Exists(fullLegacy))
        {
            return false;
        }

        return StoreFileLock.WithWriteLock(fullTarget, () =>
        {
            if (File.Exists(fullTarget) || !File.Exists(fullLegacy))
            {
                return false;
            }

            var content = StoreFileLock.ReadAllTextWithRetry(fullLegacy);
            StoreFileLock.WriteAllTextAtomic(fullTarget, content, ownerOnly: true);
            return true;
        });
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

    private UserSettings? LoadRawInternal(bool throwOnError)
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new UserSettings();
            }

            var json = StoreFileLock.ReadAllTextWithRetry(FilePath);
            var settings = JsonSerializer.Deserialize<UserSettings>(json, JsonOptions);
            if (settings is null)
            {
                if (throwOnError)
                {
                    throw new InvalidDataException($"Settings file '{FilePath}' is empty or invalid JSON.");
                }

                return null;
            }

            return settings;
        }
        catch (Exception ex) when (!throwOnError && ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Returns provider key names ("jev", "openai", "foundry") stored with Windows DPAPI that cannot be decrypted on this OS.</summary>
    public HashSet<string> GetKeysNeedingReentry()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (StoreFileLock.GetInProcessLock(FilePath))
        {
            var raw = LoadRawInternal(throwOnError: false);
            if (raw is null) return result;
            if (PipelineSecretStore.NeedsReentryOnCurrentOs(raw.JevApiKey)) result.Add(ProviderJev);
            if (PipelineSecretStore.NeedsReentryOnCurrentOs(raw.OpenAiApiKey)) result.Add(ProviderOpenAi);
            if (PipelineSecretStore.NeedsReentryOnCurrentOs(raw.FoundryApiKey)) result.Add(ProviderFoundry);
        }

        return result;
    }

    private static UserSettings Clone(UserSettings s) => new()
    {
        ProfilesDir = s.ProfilesDir,
        DecisionProvider = s.DecisionProvider,
        JevApiKey = s.JevApiKey,
        JevDefaultModel = s.JevDefaultModel,
        OpenAiApiKey = s.OpenAiApiKey,
        OpenAiBaseUrl = s.OpenAiBaseUrl,
        OpenAiDefaultModel = s.OpenAiDefaultModel,
        FoundryApiKey = s.FoundryApiKey,
        FoundryEndpoint = s.FoundryEndpoint,
        FoundryDefaultDeployment = s.FoundryDefaultDeployment,
        Guard = s.Guard
    };

    public void Save(UserSettings settings)
    {
        StoreFileLock.WithWriteLock(FilePath, () => SaveUnlocked(settings, null, clearJev: false, clearOpenAi: false, clearFoundry: false));
    }

    private void SaveUnlocked(UserSettings settings, UserSettings? rawOriginal, bool clearJev, bool clearOpenAi, bool clearFoundry)
    {
        static string? ProtectOrPreserve(string? next, string? original, bool clear) =>
            next is null && !clear && PipelineSecretStore.NeedsReentryOnCurrentOs(original)
                ? original
                : PipelineSecretStore.ProtectForSettings(next);

        var copy = new UserSettings
        {
            ProfilesDir = settings.ProfilesDir,
            DecisionProvider = settings.DecisionProvider,
            JevApiKey = ProtectOrPreserve(settings.JevApiKey, rawOriginal?.JevApiKey, clearJev),
            JevDefaultModel = settings.JevDefaultModel,
            OpenAiApiKey = ProtectOrPreserve(settings.OpenAiApiKey, rawOriginal?.OpenAiApiKey, clearOpenAi),
            OpenAiBaseUrl = settings.OpenAiBaseUrl,
            OpenAiDefaultModel = settings.OpenAiDefaultModel,
            FoundryApiKey = ProtectOrPreserve(settings.FoundryApiKey, rawOriginal?.FoundryApiKey, clearFoundry),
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
    public void Update(Action<UserSettings> change) =>
        Update(change, clearJev: false, clearOpenAi: false, clearFoundry: false);

    /// <summary>
    /// Reads, changes and saves settings while preserving undecryptable Windows DPAPI entries on non-Windows
    /// unless the caller explicitly sets the corresponding clear flag or provides a replacement key.
    /// </summary>
    public void Update(Action<UserSettings> change, bool clearJev, bool clearOpenAi, bool clearFoundry)
    {
        StoreFileLock.WithWriteLock(FilePath, () =>
        {
            var raw = LoadRawInternal(throwOnError: true) ?? new UserSettings();
            var settings = UnprotectKeys(Clone(raw));
            change(settings);
            SaveUnlocked(settings, raw, clearJev, clearOpenAi, clearFoundry);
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
        Update(settings => settings.JevApiKey = cleaned, clearJev: cleaned is null, clearOpenAi: false, clearFoundry: false);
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
