using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decision.Core.Models;

namespace Decision.Core.Storage;

public sealed class DecisionProfileStore
{
    public const string ProfileSuffix = ".decision.json";
    public const string TestSuffix = ".tests.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Keep Japanese and other non-ASCII text readable in the saved files instead of \uXXXX escapes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string RootDirectory { get; private set; } = string.Empty;

    /// <summary>Past versions of the profiles. Null keeps no history.</summary>
    public DefinitionVersionStore? Versions { get; set; }

    public DecisionProfileStore(string rootDirectory)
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

    public List<ProfileTreeNode> GetTree()
    {
        Directory.CreateDirectory(RootDirectory);
        return BuildNodes(RootDirectory, string.Empty);
    }

    public List<StoredProfileDocument> ListAllProfiles()
    {
        Directory.CreateDirectory(RootDirectory);
        var results = new List<StoredProfileDocument>();

        foreach (var file in Directory.EnumerateFiles(RootDirectory, $"*{ProfileSuffix}", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var key = FilePathToProfileKey(file);
            var doc = LoadDocumentByKey(key);
            if (doc is not null)
            {
                results.Add(doc);
            }
        }

        return results;
    }

    public string? ResolveProfileKey(string idOrKey)
    {
        if (string.IsNullOrWhiteSpace(idOrKey))
        {
            return null;
        }

        var normalized = NormalizeKey(idOrKey);
        if (TryGetProfileFilePath(normalized, out var directPath) && File.Exists(directPath))
        {
            return FilePathToProfileKey(directPath);
        }

        var all = ListAllProfiles();
        var trimmedId = idOrKey.Trim().Normalize(NormalizationForm.FormC);
        var exactIdMatch = all.FirstOrDefault(p =>
            string.Equals(p.Profile.Id.Normalize(NormalizationForm.FormC), trimmedId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(p.ProfileKey).Normalize(NormalizationForm.FormC), normalized, StringComparison.OrdinalIgnoreCase));

        return exactIdMatch?.ProfileKey;
    }

    public StoredProfileDocument? GetProfile(string idOrKey)
    {
        var key = ResolveProfileKey(idOrKey);
        return key is null ? null : LoadDocumentByKey(key);
    }

    public StoredProfileDocument SaveProfile(string profileKey, DecisionProfile profile, DecisionTestSuite? testSuite = null)
    {
        var normalizedKey = ValidateAndNormalizeKey(profileKey);
        var profilePath = GetSafeAbsolutePath(normalizedKey + ProfileSuffix);
        var parentDir = Path.GetDirectoryName(profilePath)!;
        Directory.CreateDirectory(parentDir);

        var fileNameId = normalizedKey.Split('/').Last();
        if (string.IsNullOrWhiteSpace(profile.Id))
        {
            profile.Id = fileNameId;
        }

        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            profile.Name = profile.Id;
        }

        CaptureOnDisk(normalizedKey, profilePath);
        WriteJsonAtomic(profilePath, profile);
        Versions?.Capture(normalizedKey, profile, DefinitionVersionStore.SourceSave);

        var testPath = GetSafeAbsolutePath(normalizedKey + TestSuffix);
        if (testSuite is not null)
        {
            testSuite.ProfileId = profile.Id;
            WriteJsonAtomic(testPath, testSuite);
        }
        else if (!File.Exists(testPath))
        {
            WriteJsonAtomic(testPath, new DecisionTestSuite { ProfileId = profile.Id, Cases = [] });
        }

        return LoadDocumentByKey(normalizedKey) ?? new StoredProfileDocument
        {
            ProfileKey = normalizedKey,
            FolderPath = normalizedKey.LastIndexOf('/') is var slash and >= 0 ? normalizedKey[..slash] : string.Empty,
            Profile = profile,
            TestSuite = testSuite ?? new DecisionTestSuite { ProfileId = profile.Id }
        };
    }

    public DecisionTestSuite SaveTestSuite(string idOrKey, DecisionTestSuite suite)
    {
        var key = ResolveProfileKey(idOrKey) ?? ValidateAndNormalizeKey(idOrKey);
        var profile = LoadDocumentByKey(key)?.Profile;
        if (profile is not null && string.IsNullOrWhiteSpace(suite.ProfileId))
        {
            suite.ProfileId = profile.Id;
        }

        var testPath = GetSafeAbsolutePath(key + TestSuffix);
        Directory.CreateDirectory(Path.GetDirectoryName(testPath)!);
        WriteJsonAtomic(testPath, suite);
        return suite;
    }

    public bool DeleteProfile(string idOrKey) => DeleteProfileCore(idOrKey, deleteVersions: true);

    private bool DeleteProfileCore(string idOrKey, bool deleteVersions)
    {
        var key = ResolveProfileKey(idOrKey);
        if (key is null)
        {
            return false;
        }

        var profilePath = GetSafeAbsolutePath(key + ProfileSuffix);
        var testPath = GetSafeAbsolutePath(key + TestSuffix);

        var deleted = false;
        if (File.Exists(profilePath))
        {
            if (deleteVersions) CaptureOnDisk(key, profilePath);
            File.Delete(profilePath);
            deleted = true;
        }

        if (File.Exists(testPath))
        {
            File.Delete(testPath);
        }

        if (deleted && deleteVersions)
        {
            Versions?.DeleteKey(DefinitionVersionStore.ProfileKind, key);
        }

        return deleted;
    }

    public StoredProfileDocument DuplicateProfile(string sourceIdOrKey, string targetKey)
    {
        var source = GetProfile(sourceIdOrKey)
            ?? throw new FileNotFoundException($"Profile not found: {sourceIdOrKey}");

        var normalizedTarget = ValidateAndNormalizeKey(targetKey);
        var targetPath = GetSafeAbsolutePath(normalizedTarget + ProfileSuffix);
        if (File.Exists(targetPath))
        {
            throw new InvalidOperationException($"Target profile already exists: {normalizedTarget}");
        }

        var clonedProfile = DeepClone(source.Profile);
        clonedProfile.Id = normalizedTarget.Split('/').Last();
        clonedProfile.Name = $"{source.Profile.Name} (Copy)";

        var clonedTests = DeepClone(source.TestSuite);
        clonedTests.ProfileId = clonedProfile.Id;

        return SaveProfile(normalizedTarget, clonedProfile, clonedTests);
    }

    public StoredProfileDocument MoveProfile(string sourceIdOrKey, string targetKey)
    {
        var source = GetProfile(sourceIdOrKey)
            ?? throw new FileNotFoundException($"Profile not found: {sourceIdOrKey}");

        var normalizedTarget = ValidateAndNormalizeKey(targetKey);
        if (string.Equals(source.ProfileKey, normalizedTarget, StringComparison.OrdinalIgnoreCase))
        {
            return source;
        }

        var targetPath = GetSafeAbsolutePath(normalizedTarget + ProfileSuffix);
        if (File.Exists(targetPath))
        {
            throw new InvalidOperationException($"Target profile already exists: {normalizedTarget}");
        }

        var movedProfile = DeepClone(source.Profile);
        movedProfile.Id = normalizedTarget.Split('/').Last();
        var movedTests = DeepClone(source.TestSuite);
        movedTests.ProfileId = movedProfile.Id;

        var saved = SaveProfile(normalizedTarget, movedProfile, movedTests);
        Versions?.MoveKey(DefinitionVersionStore.ProfileKind, source.ProfileKey, normalizedTarget);
        DeleteProfileCore(source.ProfileKey, deleteVersions: false);
        return saved;
    }

    public string CreateFolder(string folderPath)
    {
        var normalized = ValidateAndNormalizeKey(folderPath);
        var absPath = GetSafeAbsolutePath(normalized);
        Directory.CreateDirectory(absPath);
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
            Versions?.DeleteFolder(DefinitionVersionStore.ProfileKind, normalized);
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

        Directory.CreateDirectory(Path.GetDirectoryName(targetAbs)!);
        Directory.Move(sourceAbs, targetAbs);
        Versions?.MoveFolder(DefinitionVersionStore.ProfileKind, normalizedSource, normalizedTarget);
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
                Versions.Capture(key, current.Profile, DefinitionVersionStore.SourceExternal, File.GetLastWriteTime(path));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable file must not block the save that repairs it.
        }
    }

    private List<ProfileTreeNode> BuildNodes(string currentDir, string relativePrefix)
    {
        var nodes = new List<ProfileTreeNode>();

        foreach (var dir in Directory.EnumerateDirectories(currentDir)
                     .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
        {
            var dirName = Path.GetFileName(dir);
            if (dirName.StartsWith('.'))
            {
                continue;
            }

            var relPath = string.IsNullOrEmpty(relativePrefix) ? dirName : $"{relativePrefix}/{dirName}";
            nodes.Add(new ProfileTreeNode
            {
                Kind = "folder",
                Name = dirName,
                Path = relPath,
                Children = BuildNodes(dir, relPath)
            });
        }

        foreach (var file in Directory.EnumerateFiles(currentDir, $"*{ProfileSuffix}")
                     .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
        {
            var key = FilePathToProfileKey(file);
            var doc = LoadDocumentByKey(key);
            if (doc is null)
            {
                continue;
            }

            nodes.Add(new ProfileTreeNode
            {
                Kind = "profile",
                Name = string.IsNullOrWhiteSpace(doc.Profile.Name) ? doc.Profile.Id : doc.Profile.Name,
                Path = doc.ProfileKey,
                ProfileId = doc.Profile.Id,
                Description = doc.Profile.Description,
                QuestionCount = doc.Profile.Questions.Count,
                TestCaseCount = doc.TestSuite.Cases.Count
            });
        }

        return nodes;
    }

    private StoredProfileDocument? LoadDocumentByKey(string normalizedKey)
    {
        if (!TryGetProfileFilePath(normalizedKey, out var profilePath) || !File.Exists(profilePath))
        {
            return null;
        }

        DecisionProfile? profile;
        try
        {
            var profileJson = File.ReadAllText(profilePath);
            profile = JsonSerializer.Deserialize<DecisionProfile>(profileJson, JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (profile is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(profile.Id))
        {
            profile.Id = normalizedKey.Split('/').Last();
        }

        var testPath = GetSafeAbsolutePath(normalizedKey + TestSuffix);
        if (!File.Exists(testPath) && profilePath.EndsWith(ProfileSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var siblingTestPath = profilePath[..^ProfileSuffix.Length] + TestSuffix;
            if (File.Exists(siblingTestPath))
            {
                testPath = siblingTestPath;
            }
        }
        DecisionTestSuite testSuite;
        if (File.Exists(testPath))
        {
            try
            {
                var testJson = File.ReadAllText(testPath);
                testSuite = JsonSerializer.Deserialize<DecisionTestSuite>(testJson, JsonOptions)
                    ?? new DecisionTestSuite { ProfileId = profile.Id };
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        else
        {
            testSuite = new DecisionTestSuite { ProfileId = profile.Id };
        }

        var lastSlash = normalizedKey.LastIndexOf('/');
        var folderPath = lastSlash >= 0 ? normalizedKey[..lastSlash] : string.Empty;

        return new StoredProfileDocument
        {
            ProfileKey = normalizedKey,
            FolderPath = folderPath,
            Profile = profile,
            TestSuite = testSuite
        };
    }

    private string FilePathToProfileKey(string absoluteFilePath)
    {
        var relative = Path.GetRelativePath(RootDirectory, absoluteFilePath)
            .Replace('\\', '/')
            .Normalize(NormalizationForm.FormC);

        if (relative.EndsWith(ProfileSuffix, StringComparison.OrdinalIgnoreCase))
        {
            relative = relative[..^ProfileSuffix.Length];
        }

        return relative;
    }

    private bool TryGetProfileFilePath(string normalizedKey, out string fullPath)
    {
        try
        {
            var validated = ValidateAndNormalizeKey(normalizedKey);
            fullPath = GetSafeAbsolutePath(validated + ProfileSuffix);
            if (File.Exists(fullPath))
            {
                fullPath = CrossPlatformPath.ResolveOnDiskCasing(RootDirectory, fullPath);
            }
            else if (Directory.Exists(RootDirectory))
            {
                // On normalization-sensitive or case-sensitive filesystems,
                // locate the actual on-disk path while keeping NFC keys for comparison.
                var found = Directory.EnumerateFiles(RootDirectory, $"*{ProfileSuffix}", SearchOption.AllDirectories)
                    .FirstOrDefault(f => string.Equals(FilePathToProfileKey(f), validated, StringComparison.OrdinalIgnoreCase));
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
        if (key.EndsWith(ProfileSuffix, StringComparison.OrdinalIgnoreCase))
        {
            key = key[..^ProfileSuffix.Length];
        }

        return key;
    }

    public static string ValidateAndNormalizeKey(string raw)
    {
        var key = NormalizeKey(raw);
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Path must not be empty.", nameof(raw));
        }

        var segments = key.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new ArgumentException("Path must contain at least one segment.", nameof(raw));
        }

        foreach (var seg in segments)
        {
            if (seg is "." or ".." || seg.Contains("..", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Invalid path segment: {seg}", nameof(raw));
            }

            if (seg.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || seg.Contains(':'))
            {
                throw new ArgumentException($"Path segment contains invalid characters: {seg}", nameof(raw));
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

    private static T DeepClone<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, JsonOptions);
        return JsonSerializer.Deserialize<T>(json, JsonOptions)!;
    }
}
