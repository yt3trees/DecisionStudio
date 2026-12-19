using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Decision.Core.Storage;

public sealed class UserSettings
{
    public string? ProfilesDir { get; set; }

    /// <summary>Live decision provider used when a request names no explicit model: "copilot" (default) or "jev".</summary>
    public string? DecisionProvider { get; set; }

    /// <summary>
    /// TypeSafe AI (Jev) API key. NOTE: stored in plain text in the settings file.
    /// When unset, the TYPESAFE_API_KEY environment variable is used.
    /// </summary>
    public string? JevApiKey { get; set; }

    /// <summary>Model id passed to Jev when the provider is "jev" and no model is given (default "jev-latest").</summary>
    public string? JevDefaultModel { get; set; }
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

    private readonly object _lock = new();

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
        lock (_lock)
        {
            try
            {
                if (!File.Exists(FilePath))
                {
                    return new UserSettings();
                }

                var json = File.ReadAllText(FilePath, Encoding.UTF8);
                return JsonSerializer.Deserialize<UserSettings>(json, JsonOptions) ?? new UserSettings();
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return new UserSettings();
            }
        }
    }

    public void Save(UserSettings settings)
    {
        lock (_lock)
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tempPath = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, FilePath, overwrite: true);
        }
    }

    public string? GetProfilesDir()
    {
        var value = Load().ProfilesDir;
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public void SetProfilesDir(string? profilesDir)
    {
        var settings = Load();
        settings.ProfilesDir = string.IsNullOrWhiteSpace(profilesDir) ? null : Path.GetFullPath(profilesDir.Trim());
        Save(settings);
    }

    public const string ProviderCopilot = "copilot";
    public const string ProviderJev = "jev";
    public const string DefaultJevModel = "jev-latest";

    public static string NormalizeProvider(string? provider) =>
        string.Equals(provider?.Trim(), ProviderJev, StringComparison.OrdinalIgnoreCase) ? ProviderJev : ProviderCopilot;

    public string GetDecisionProvider() => NormalizeProvider(Load().DecisionProvider);

    public void SetDecisionProvider(string? provider)
    {
        var settings = Load();
        settings.DecisionProvider = NormalizeProvider(provider);
        Save(settings);
    }

    /// <summary>Returns the API key saved in the settings file (plain text), or null.</summary>
    public string? GetJevApiKey()
    {
        var value = Load().JevApiKey;
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public void SetJevApiKey(string? apiKey)
    {
        var settings = Load();
        settings.JevApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        Save(settings);
    }

    public string GetJevDefaultModel()
    {
        var value = Load().JevDefaultModel;
        return string.IsNullOrWhiteSpace(value) ? DefaultJevModel : value.Trim();
    }

    public void SetJevDefaultModel(string? model)
    {
        var settings = Load();
        settings.JevDefaultModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        Save(settings);
    }
}
