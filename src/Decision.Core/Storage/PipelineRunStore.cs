using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decision.Core.Models;

namespace Decision.Core.Storage;

public sealed class PipelineRunStore
{
    public const int MaxRuns = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _lock = new();

    public string RootDirectory { get; private set; } = string.Empty;

    public PipelineRunStore(string rootDirectory)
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
        lock (_lock)
        {
            RootDirectory = full;
        }
    }

    public static string DefaultDirectoryFor(string profilesDir)
    {
        var full = Path.GetFullPath(profilesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leaf = Path.GetFileName(full);
        if (string.Equals(leaf, "profiles", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(full) ?? full;
            return Path.Combine(parent, "history", "pipeline-runs");
        }

        return Path.Combine(full, ".pipeline-runs");
    }

    public void SaveRun(PipelineRunResult run)
    {
        if (string.IsNullOrWhiteSpace(run.RunId))
        {
            run.RunId = $"{DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}";
        }

        var safeId = ValidateRunId(run.RunId);
        var json = JsonSerializer.Serialize(run, JsonOptions);

        lock (_lock)
        {
            OwnerOnlyStorage.EnsurePrivateDirectory(RootDirectory);
            var path = GetSafeFilePath(safeId);
            StoreFileLock.WriteAllTextAtomic(path, json, ownerOnly: true);
            TrimUnlocked();
        }
    }

    public PipelineRunResult? GetRun(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            return null;
        }

        string path;
        try
        {
            path = GetSafeFilePath(ValidateRunId(runId));
        }
        catch
        {
            return null;
        }

        lock (_lock)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                return JsonSerializer.Deserialize<PipelineRunResult>(json, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    public List<PipelineRunSummary> ListSummaries(string? pipelineKey = null, int limit = 50)
    {
        var clamped = Math.Clamp(limit <= 0 ? 50 : limit, 1, MaxRuns);
        var list = new List<PipelineRunSummary>();

        string[] files;
        lock (_lock)
        {
            if (!Directory.Exists(RootDirectory))
            {
                return list;
            }

            files = Directory.GetFiles(RootDirectory, "*.json");
        }

        foreach (var file in files)
        {
            try
            {
                var json = File.ReadAllText(file, Encoding.UTF8);
                var run = JsonSerializer.Deserialize<PipelineRunResult>(json, JsonOptions);
                if (run is null)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(pipelineKey) &&
                    !string.Equals(run.PipelineKey, pipelineKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                list.Add(new PipelineRunSummary
                {
                    RunId = run.RunId,
                    Timestamp = run.Timestamp,
                    PipelineKey = run.PipelineKey,
                    PipelineName = run.PipelineName,
                    ProfileKey = run.ProfileKey,
                    ProfileName = run.ProfileName,
                    Mode = run.Mode,
                    TotalRecords = run.TotalRecords,
                    ProcessedCount = run.ProcessedCount,
                    ErrorCount = run.ErrorCount,
                    RouteCounts = run.RouteCounts,
                    DurationMs = run.DurationMs,
                    OneOff = run.OneOff,
                    NewOnly = run.NewOnly,
                    HasBranches = run.HasBranches,
                    BranchCount = run.BranchSummaries?.Count ?? 0,
                    Branches = run.BranchSummaries?.Select(b => new PipelineBranchRunSummary
                    {
                        BranchId = b.BranchId,
                        Label = b.Label,
                        Color = b.Color,
                        ProfileKey = b.ProfileKey,
                        ProfileName = b.ProfileName,
                        SkippedAi = b.SkippedAi,
                        RecordCount = b.RecordCount,
                        ProcessedCount = b.ProcessedCount,
                        ErrorCount = b.ErrorCount,
                        RouteCounts = b.RouteCounts
                    }).ToList()
                });
            }
            catch
            {
                // Ignore corrupted snapshot files.
            }
        }

        return list
            .OrderByDescending(s => s.Timestamp)
            .Take(clamped)
            .ToList();
    }

    public bool DeleteRun(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            return false;
        }

        try
        {
            var path = GetSafeFilePath(ValidateRunId(runId));
            lock (_lock)
            {
                if (!File.Exists(path))
                {
                    return false;
                }

                File.Delete(path);
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            if (!Directory.Exists(RootDirectory))
            {
                return;
            }

            foreach (var file in Directory.GetFiles(RootDirectory, "*.json"))
            {
                File.Delete(file);
            }
        }
    }

    private void TrimUnlocked()
    {
        var files = new DirectoryInfo(RootDirectory)
            .GetFiles("*.json")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();

        if (files.Count <= MaxRuns)
        {
            return;
        }

        foreach (var old in files.Skip(MaxRuns))
        {
            try { old.Delete(); } catch { /* ignore */ }
        }
    }

    private static readonly char[] ExtraInvalidRunIdChars = ['<', '>', ':', '"', '|', '?', '*'];

    private static string ValidateRunId(string runId)
    {
        var trimmed = runId.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            trimmed.IndexOfAny(ExtraInvalidRunIdChars) >= 0 ||
            trimmed.Any(char.IsControl) ||
            trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            throw new ArgumentException($"Invalid runId: {runId}", nameof(runId));
        }

        return trimmed;
    }

    private string GetSafeFilePath(string safeId)
    {
        var path = Path.GetFullPath(Path.Combine(RootDirectory, safeId + ".json"));
        var rootWithSep = RootDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? RootDirectory
            : RootDirectory + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!path.StartsWith(rootWithSep, comparison))
        {
            throw new InvalidOperationException("Run path escapes root directory.");
        }

        return path;
    }
}
