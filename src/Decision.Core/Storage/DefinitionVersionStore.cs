using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decision.Core.Models;

namespace Decision.Core.Storage;

/// <summary>One saved version of a profile or pipeline definition.</summary>
public sealed class DefinitionVersion
{
    [JsonPropertyName("hash")]
    public string Hash { get; set; } = string.Empty;

    [JsonPropertyName("savedAt")]
    public DateTimeOffset SavedAt { get; set; }

    /// <summary>save (saved in the app, MCP or CLI), external (the file was edited outside) or draft (an unsaved draft was run).</summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = DefinitionVersionStore.SourceSave;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>The definition itself. Omitted from lists.</summary>
    [JsonPropertyName("definition")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Definition { get; set; }
}

/// <summary>
/// Keeps past versions of definitions under history/versions, one small file per version, so a run can say which version
/// judged it and an old version can be brought back. Every write is best-effort: a version that cannot be stored never
/// fails the save or the run it belongs to. Secret environment values are removed before anything is hashed or written.
/// </summary>
public sealed class DefinitionVersionStore
{
    public const string ProfileKind = "profile";
    public const string PipelineKind = "pipeline";
    public const string SourceSave = "save";
    public const string SourceExternal = "external";
    public const string SourceDraft = "draft";

    /// <summary>Versions kept per definition; the oldest are removed first.</summary>
    public const int MaxVersions = 100;

    /// <summary>Drafts are counted apart, so running a draft again and again never pushes out a saved version.</summary>
    public const int MaxDrafts = 20;

    private const string DraftMark = "-draft-";
    private const string KeyDirectorySuffix = "@";
    private const string StampFormat = "yyyyMMddHHmmssfff";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly Func<string> _root;
    private readonly object _lock = new();

    /// <param name="root">Evaluated on every use, so the store follows a changed storage folder.</param>
    public DefinitionVersionStore(Func<string> root) => _root = root;

    public string RootDirectory => Path.GetFullPath(_root());

    /// <summary>A folder beside the pipeline runs (history/&lt;name&gt;), or one next to a custom runs folder.</summary>
    public static string SiblingOfRuns(string runsDirectory, string name)
    {
        var full = Path.GetFullPath(runsDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(Path.GetFileName(full), "pipeline-runs", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(Path.GetDirectoryName(full)!, name)
            : full + "-" + name;
    }

    /// <summary>Gives both definition stores one shared version store, unless they already have one.</summary>
    public static DefinitionVersionStore Attach(DecisionProfileStore profiles, PipelineStore pipelines, PipelineRunStore runs)
    {
        var store = profiles.Versions ?? pipelines.Versions
            ?? new DefinitionVersionStore(() => SiblingOfRuns(runs.RootDirectory, "versions"));
        profiles.Versions ??= store;
        pipelines.Versions ??= store;
        return store;
    }

    public static string HashOf(DecisionProfile profile) => HashText(Serialize(profile));

    public static string HashOf(PipelineDefinition pipeline) => HashText(Serialize(pipeline));

    public string Capture(string key, DecisionProfile profile, string source, DateTimeOffset? savedAt = null) =>
        CaptureCore(ProfileKind, key, profile.Name, Serialize(profile), source, savedAt);

    public string Capture(string key, PipelineDefinition pipeline, string source, DateTimeOffset? savedAt = null) =>
        CaptureCore(PipelineKind, key, pipeline.Name, Serialize(pipeline), source, savedAt);

    /// <summary>Newest first, without the definitions.</summary>
    public List<DefinitionVersion> List(string kind, string key)
    {
        lock (_lock)
        {
            var result = new List<DefinitionVersion>();
            foreach (var file in Files(kind, key))
            {
                if (Read(file) is { } version)
                {
                    version.Definition = null;
                    result.Add(version);
                }
            }
            return result;
        }
    }

    /// <summary>The newest version with this hash, including its definition.</summary>
    public DefinitionVersion? Get(string kind, string key, string hash)
    {
        if (string.IsNullOrWhiteSpace(hash) || !hash.All(char.IsAsciiHexDigit)) return null;
        lock (_lock)
        {
            var file = Files(kind, key).FirstOrDefault(f => HashFromFile(f).Equals(hash, StringComparison.OrdinalIgnoreCase));
            return file is null ? null : Read(file);
        }
    }

    /// <summary>Carries the history along when a definition is renamed or moved.</summary>
    public void MoveKey(string kind, string sourceKey, string targetKey)
    {
        lock (_lock) MoveDirectory(KeyDirectory(kind, sourceKey), KeyDirectory(kind, targetKey));
    }

    public void MoveFolder(string kind, string sourceFolder, string targetFolder)
    {
        lock (_lock) MoveDirectory(FolderDirectory(kind, sourceFolder), FolderDirectory(kind, targetFolder));
    }

    /// <summary>Removes stored versions for a deleted definition. Best-effort.</summary>
    public void DeleteKey(string kind, string key)
    {
        lock (_lock) DeleteDirectory(KeyDirectory(kind, key));
    }

    /// <summary>Removes stored versions under a deleted folder. Best-effort.</summary>
    public void DeleteFolder(string kind, string folder)
    {
        lock (_lock) DeleteDirectory(FolderDirectory(kind, folder));
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (System.IO.Directory.Exists(path)) System.IO.Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Best-effort.
        }
    }

    private string CaptureCore(string kind, string key, string? name, string json, string source, DateTimeOffset? savedAt)
    {
        var hash = HashText(json);
        try
        {
            lock (_lock)
            {
                var files = Files(kind, key);
                var at = savedAt ?? DateTimeOffset.Now;
                // Unchanged since the last stored version, whatever drafts were run in between.
                if (files.FirstOrDefault(f => !IsDraft(f)) is { } stored && HashFromFile(stored) == hash) return hash;
                var sameDrafts = files.Where(f => IsDraft(f) && HashFromFile(f) == hash).ToList();
                if (source == SourceDraft && sameDrafts.Count > 0) return hash;
                if (files.Count > 0 && StampOf(files[0]) is { } newest && at.UtcDateTime <= newest)
                {
                    at = new DateTimeOffset(newest.AddMilliseconds(1), TimeSpan.Zero).ToLocalTime();
                }

                var directory = KeyDirectory(kind, key);
                Directory.CreateDirectory(directory);
                var version = new DefinitionVersion
                {
                    Hash = hash,
                    SavedAt = at,
                    Source = source,
                    Name = name ?? string.Empty,
                    Definition = JsonDocument.Parse(json).RootElement
                };
                var path = Path.Combine(directory, at.UtcDateTime.ToString(StampFormat, CultureInfo.InvariantCulture) + (source == SourceDraft ? DraftMark : "-") + hash + ".json");
                StoreFileLock.WriteAllTextAtomic(path, JsonSerializer.Serialize(version, JsonOptions));

                // Saving a draft that was already run turns that draft entry into the saved one.
                foreach (var draft in sameDrafts) File.Delete(draft);
                files = Files(kind, key);
                foreach (var old in files.Where(f => !IsDraft(f)).Skip(MaxVersions).Concat(files.Where(IsDraft).Skip(MaxDrafts))) File.Delete(old);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Best-effort: the definition itself is what matters.
        }
        return hash;
    }

    private List<string> Files(string kind, string key)
    {
        try
        {
            var directory = KeyDirectory(kind, key);
            return Directory.Exists(directory)
                ? Directory.GetFiles(directory, "*.json").OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    private static DefinitionVersion? Read(string file)
    {
        try { return JsonSerializer.Deserialize<DefinitionVersion>(File.ReadAllText(file, Encoding.UTF8), JsonOptions); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void MoveDirectory(string source, string target)
    {
        try
        {
            if (!Directory.Exists(source) || string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) return;
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Directory.Move(source, target);
                return;
            }

            // The target already has history (an earlier definition with that name, or the save that is part of a rename).
            foreach (var file in Directory.EnumerateFiles(source, "*.json", SearchOption.AllDirectories).ToList())
            {
                var destination = Path.Combine(target, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(file, destination, overwrite: true);
            }
            Directory.Delete(source, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort.
        }
    }

    private string KeyDirectory(string kind, string key) => FolderDirectory(kind, key) + KeyDirectorySuffix;

    private string FolderDirectory(string kind, string key)
    {
        if (kind is not (ProfileKind or PipelineKind)) throw new ArgumentException($"Unknown definition kind: {kind}", nameof(kind));
        var normalized = kind == ProfileKind
            ? DecisionProfileStore.ValidateAndNormalizeKey(key)
            : PipelineStore.ValidateAndNormalizeKey(key);
        return Path.Combine(RootDirectory, kind, normalized.Replace('/', Path.DirectorySeparatorChar));
    }

    private static bool IsDraft(string file) => Path.GetFileName(file).Contains(DraftMark, StringComparison.Ordinal);

    private static string HashFromFile(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        return name[(name.LastIndexOf('-') + 1)..];
    }

    private static DateTime? StampOf(string file) =>
        DateTime.TryParseExact(Path.GetFileName(file).Split('-')[0], StampFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stamp) ? stamp : null;

    private static string Serialize(DecisionProfile profile) => JsonSerializer.Serialize(profile, JsonOptions);

    private static string Serialize(PipelineDefinition pipeline)
    {
        var clone = PipelineStore.CloneDefinition(pipeline);
        clone.Env = PipelineEnvHelper.SanitizeForStorage(clone.Env);
        return JsonSerializer.Serialize(clone, JsonOptions);
    }

    private static string HashText(string json) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..12];
}
