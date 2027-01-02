using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decision.Core.Models;

namespace Decision.Core.Storage;

public sealed class PipelineStore
{
    public const string PipelineSuffix = ".pipeline.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Keep Japanese and other non-ASCII text readable in the saved files instead of \uXXXX escapes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string RootDirectory { get; private set; } = string.Empty;

    /// <summary>
    /// Full path of an input folder or file. A relative one starts at the folder that holds pipelines/, so the samples work
    /// wherever the app is installed. When only the current folder has it, that one is used.
    /// </summary>
    public string ResolveInputPath(string path)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(RootDirectory));
        return CrossPlatformPath.ResolvePath(path, parent, fallbackToCurrentIfMissing: true);
    }

    /// <summary>Past versions of the pipelines. Null keeps no history.</summary>
    public DefinitionVersionStore? Versions { get; set; }

    public PipelineStore(string rootDirectory)
    {
        SetRootDirectory(rootDirectory);
    }

    public void SetRootDirectory(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("Root directory must not be empty.", nameof(rootDirectory));
        }

        var full = Path.GetFullPath(rootDirectory.Trim());
        if (File.Exists(full))
        {
            throw new IOException($"Target path is an existing file: {full}");
        }

        Directory.CreateDirectory(full);
        RootDirectory = full;
    }

    public static string DefaultDirectoryFor(string profilesDir)
    {
        var full = Path.GetFullPath(profilesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leaf = Path.GetFileName(full);
        if (string.Equals(leaf, "profiles", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(full) ?? full;
            return Path.Combine(parent, "pipelines");
        }

        return Path.Combine(full, ".pipelines");
    }

    public List<StoredPipelineDocument> ListAllPipelines()
    {
        Directory.CreateDirectory(RootDirectory);
        var results = new List<StoredPipelineDocument>();

        foreach (var file in Directory.EnumerateFiles(RootDirectory, $"*{PipelineSuffix}", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var key = FilePathToPipelineKey(file);
            var doc = LoadDocumentByKey(key);
            if (doc is not null)
            {
                results.Add(doc);
            }
        }

        return results;
    }

    public string? ResolvePipelineKey(string idOrKey)
    {
        if (string.IsNullOrWhiteSpace(idOrKey))
        {
            return null;
        }

        var normalized = NormalizeKey(idOrKey);
        if (TryGetPipelineFilePath(normalized, out var directPath) && File.Exists(directPath))
        {
            return FilePathToPipelineKey(directPath);
        }

        var all = ListAllPipelines();
        var trimmedId = idOrKey.Trim().Normalize(NormalizationForm.FormC);
        var match = all.FirstOrDefault(p =>
            string.Equals(p.Pipeline.Id.Normalize(NormalizationForm.FormC), trimmedId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(p.PipelineKey).Normalize(NormalizationForm.FormC), normalized, StringComparison.OrdinalIgnoreCase));

        return match?.PipelineKey;
    }

    public StoredPipelineDocument? GetPipeline(string idOrKey)
    {
        var key = ResolvePipelineKey(idOrKey);
        return key is null ? null : LoadDocumentByKey(key);
    }

    public StoredPipelineDocument SavePipeline(string pipelineKey, PipelineDefinition pipeline)
    {
        var normalizedKey = ValidateAndNormalizeKey(pipelineKey);
        var filePath = GetSafeAbsolutePath(normalizedKey + PipelineSuffix);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

        var fileNameId = normalizedKey.Split('/').Last();
        if (string.IsNullOrWhiteSpace(pipeline.Id))
        {
            pipeline.Id = fileNameId;
        }

        if (string.IsNullOrWhiteSpace(pipeline.Name))
        {
            pipeline.Name = pipeline.Id;
        }

        pipeline.Input ??= new PipelineInputConfig();
        pipeline.Preprocess ??= new PipelinePreprocessConfig();
        pipeline.PostActions ??= [];
        pipeline.TableConfig ??= new PipelineTableConfig();
        pipeline.Schedule ??= new PipelineScheduleConfig();
        pipeline.Env = PipelineEnvHelper.SanitizeForStorage(pipeline.Env);

        CaptureOnDisk(normalizedKey, filePath);
        WriteJsonAtomic(filePath, pipeline);
        Versions?.Capture(normalizedKey, pipeline, DefinitionVersionStore.SourceSave);
        return LoadDocumentByKey(normalizedKey)!;
    }

    public bool DeletePipeline(string idOrKey) => DeletePipelineCore(idOrKey, deleteVersions: true);

    private bool DeletePipelineCore(string idOrKey, bool deleteVersions)
    {
        var key = ResolvePipelineKey(idOrKey);
        if (key is null)
        {
            return false;
        }

        var filePath = GetSafeAbsolutePath(key + PipelineSuffix);
        if (!File.Exists(filePath))
        {
            return false;
        }

        if (deleteVersions) CaptureOnDisk(key, filePath);
        File.Delete(filePath);
        if (deleteVersions)
        {
            Versions?.DeleteKey(DefinitionVersionStore.PipelineKind, key);
        }
        return true;
    }

    public StoredPipelineDocument DuplicatePipeline(string sourceIdOrKey, string targetKey)
    {
        var source = GetPipeline(sourceIdOrKey)
            ?? throw new FileNotFoundException($"Pipeline not found: {sourceIdOrKey}");

        var normalizedTarget = ValidateAndNormalizeKey(targetKey);
        var targetPath = GetSafeAbsolutePath(normalizedTarget + PipelineSuffix);
        if (File.Exists(targetPath))
        {
            throw new InvalidOperationException($"Target pipeline already exists: {normalizedTarget}");
        }

        var clone = DeepClone(source.Pipeline);
        clone.Id = normalizedTarget.Split('/').Last();
        clone.Name = $"{source.Pipeline.Name} (Copy)";
        return SavePipeline(normalizedTarget, clone);
    }

    public StoredPipelineDocument MovePipeline(string sourceIdOrKey, string targetKey)
    {
        var source = GetPipeline(sourceIdOrKey)
            ?? throw new FileNotFoundException($"Pipeline not found: {sourceIdOrKey}");

        var normalizedTarget = ValidateAndNormalizeKey(targetKey);
        if (string.Equals(source.PipelineKey, normalizedTarget, StringComparison.OrdinalIgnoreCase))
        {
            return source;
        }

        var targetPath = GetSafeAbsolutePath(normalizedTarget + PipelineSuffix);
        if (File.Exists(targetPath))
        {
            throw new InvalidOperationException($"Target pipeline already exists: {normalizedTarget}");
        }

        var targetId = normalizedTarget.Split('/').Last();
        if (string.Equals(source.PipelineKey.Split('/').Last(), targetId, StringComparison.Ordinal))
        {
            // Same file name, different folder: move the file as-is so its content and formatting stay untouched.
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.Move(GetSafeAbsolutePath(source.PipelineKey + PipelineSuffix), targetPath);
            Versions?.MoveKey(DefinitionVersionStore.PipelineKind, source.PipelineKey, normalizedTarget);
            return LoadDocumentByKey(normalizedTarget)!;
        }

        var moved = DeepClone(source.Pipeline);
        moved.Id = targetId;
        var saved = SavePipeline(normalizedTarget, moved);
        Versions?.MoveKey(DefinitionVersionStore.PipelineKind, source.PipelineKey, normalizedTarget);
        DeletePipelineCore(source.PipelineKey, deleteVersions: false);
        return saved;
    }

    /// <summary>All folders under the root (including empty ones), as "a/b" paths sorted by path.</summary>
    public List<string> ListFolders()
    {
        Directory.CreateDirectory(RootDirectory);
        return Directory.EnumerateDirectories(RootDirectory, "*", SearchOption.AllDirectories)
            .Select(d => Path.GetRelativePath(RootDirectory, d).Replace('\\', '/'))
            .Where(rel => !rel.Split('/').Any(seg => seg.StartsWith('.')))
            .OrderBy(rel => rel, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public string CreateFolder(string folderPath)
    {
        var normalized = ValidateAndNormalizeKey(folderPath);
        Directory.CreateDirectory(GetSafeAbsolutePath(normalized));
        return normalized;
    }

    public bool DeleteFolder(string folderPath, bool recursive)
    {
        var normalized = ValidateAndNormalizeKey(folderPath);
        var absPath = GetSafeAbsolutePath(normalized);
        if (!Directory.Exists(absPath))
        {
            return false;
        }

        Directory.Delete(absPath, recursive);
        if (recursive)
        {
            Versions?.DeleteFolder(DefinitionVersionStore.PipelineKind, normalized);
        }
        return true;
    }

    public string RenameFolder(string sourceFolderPath, string targetFolderPath)
    {
        var normalizedSource = ValidateAndNormalizeKey(sourceFolderPath);
        var normalizedTarget = ValidateAndNormalizeKey(targetFolderPath);
        var sourceAbs = GetSafeAbsolutePath(normalizedSource);
        var targetAbs = GetSafeAbsolutePath(normalizedTarget);

        if (!Directory.Exists(sourceAbs))
        {
            throw new DirectoryNotFoundException($"Folder not found: {normalizedSource}");
        }

        if (Directory.Exists(targetAbs))
        {
            throw new InvalidOperationException($"Target folder already exists: {normalizedTarget}");
        }

        if ((targetAbs + Path.DirectorySeparatorChar).StartsWith(sourceAbs + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("A folder cannot be moved into itself.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(targetAbs)!);
        Directory.Move(sourceAbs, targetAbs);
        Versions?.MoveFolder(DefinitionVersionStore.PipelineKind, normalizedSource, normalizedTarget);
        return normalizedTarget;
    }

    /// <summary>Keeps what is on disk before it is overwritten or deleted: it may have been edited outside the app.</summary>
    private void CaptureOnDisk(string key, string path)
    {
        if (Versions is null || !File.Exists(path)) return;
        try
        {
            if (LoadDocumentByKey(key) is { } current)
            {
                Versions.Capture(key, current.Pipeline, DefinitionVersionStore.SourceExternal, File.GetLastWriteTime(path));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable file must not block the save that repairs it.
        }
    }

    private StoredPipelineDocument? LoadDocumentByKey(string normalizedKey)
    {
        if (!TryGetPipelineFilePath(normalizedKey, out var filePath) || !File.Exists(filePath))
        {
            return null;
        }

        PipelineDefinition? pipeline;
        try
        {
            var json = File.ReadAllText(filePath, Encoding.UTF8);
            pipeline = JsonSerializer.Deserialize<PipelineDefinition>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (pipeline is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(pipeline.Id))
        {
            pipeline.Id = normalizedKey.Split('/').Last();
        }

        pipeline.Input ??= new PipelineInputConfig();
        pipeline.Preprocess ??= new PipelinePreprocessConfig();
        pipeline.PostActions ??= [];
        pipeline.TableConfig ??= new PipelineTableConfig();
        pipeline.Schedule ??= new PipelineScheduleConfig();

        var lastSlash = normalizedKey.LastIndexOf('/');
        var folderPath = lastSlash >= 0 ? normalizedKey[..lastSlash] : string.Empty;

        return new StoredPipelineDocument
        {
            PipelineKey = normalizedKey,
            FolderPath = folderPath,
            Pipeline = pipeline
        };
    }

    private string FilePathToPipelineKey(string absoluteFilePath)
    {
        var relative = Path.GetRelativePath(RootDirectory, absoluteFilePath).Replace('\\', '/').Normalize(NormalizationForm.FormC);
        if (relative.EndsWith(PipelineSuffix, StringComparison.OrdinalIgnoreCase))
        {
            relative = relative[..^PipelineSuffix.Length];
        }

        return relative;
    }

    private bool TryGetPipelineFilePath(string normalizedKey, out string fullPath)
    {
        try
        {
            var validated = ValidateAndNormalizeKey(normalizedKey);
            fullPath = GetSafeAbsolutePath(validated + PipelineSuffix);
            if (File.Exists(fullPath))
            {
                fullPath = CrossPlatformPath.ResolveOnDiskCasing(RootDirectory, fullPath);
            }
            else if (Directory.Exists(RootDirectory))
            {
                // On normalization-sensitive or case-sensitive filesystems,
                // locate the actual on-disk path while keeping NFC keys for comparison.
                var found = Directory.EnumerateFiles(RootDirectory, $"*{PipelineSuffix}", SearchOption.AllDirectories)
                    .FirstOrDefault(f => string.Equals(FilePathToPipelineKey(f), validated, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                {
                    fullPath = found;
                }
            }
            return true;
        }
        catch
        {
            fullPath = string.Empty;
            return false;
        }
    }

    private string GetSafeAbsolutePath(string normalizedRelativePath)
    {
        var combined = Path.GetFullPath(Path.Combine(RootDirectory, normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = RootDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? RootDirectory
            : RootDirectory + Path.DirectorySeparatorChar;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(rootWithSep, comparison))
        {
            throw new InvalidOperationException($"Path escapes root directory: {normalizedRelativePath}");
        }

        return combined;
    }

    private static string NormalizeKey(string raw)
    {
        var key = raw.Normalize(NormalizationForm.FormC).Trim().Replace('\\', '/').Trim('/');
        if (key.EndsWith(PipelineSuffix, StringComparison.OrdinalIgnoreCase))
        {
            key = key[..^PipelineSuffix.Length];
        }

        return key;
    }

    public static string ValidateAndNormalizeKey(string raw)
    {
        var key = NormalizeKey(raw);
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Pipeline path must not be empty.", nameof(raw));
        }

        var segments = key.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new ArgumentException("Pipeline path must contain at least one segment.", nameof(raw));
        }

        foreach (var seg in segments)
        {
            if (seg is "." or ".." || seg.Contains("..", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Invalid pipeline path segment: {seg}", nameof(raw));
            }

            if (seg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || seg.Contains(':'))
            {
                throw new ArgumentException($"Pipeline path segment contains invalid characters: {seg}", nameof(raw));
            }

            // Windows drops trailing dots and spaces, so "ops./job" would read and overwrite "ops/job".
            if (seg.EndsWith('.') || seg.EndsWith(' '))
            {
                throw new ArgumentException($"Path segment must not end with a dot or a space: {seg}", nameof(raw));
            }
        }

        return string.Join('/', segments);
    }

    private static void WriteJsonAtomic<T>(string path, T value) =>
        StoreFileLock.WriteAllTextAtomic(path, JsonSerializer.Serialize(value, JsonOptions));

    /// <summary>保存時と同じ書式でパイプライン定義を JSON にする (ポータブル出力など、別の場所へ書き出す用途)。</summary>
    public static string SerializeDefinition(PipelineDefinition pipeline) => JsonSerializer.Serialize(pipeline, JsonOptions);

    /// <summary>パイプライン定義の独立した複製を返す。元のオブジェクトは変更しない。</summary>
    public static PipelineDefinition CloneDefinition(PipelineDefinition pipeline) => DeepClone(pipeline);

    private static T DeepClone<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, JsonOptions);
        return JsonSerializer.Deserialize<T>(json, JsonOptions)!;
    }
}
