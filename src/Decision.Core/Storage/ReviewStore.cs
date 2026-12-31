using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decision.Core.Models;

namespace Decision.Core.Storage;

/// <summary>
/// The inbox of records and steps that wait for a person: one file per run under history/reviews. Kept apart from the
/// run history, which drops old runs. The app, the CLI, scheduled tasks and MCP can all write here at the same time, so
/// every change is made under a lock file shared between processes.
/// </summary>
public sealed class ReviewStore
{
    /// <summary>Closed batches and Mock batches kept. Live batches with something open are never removed.</summary>
    public const int MaxClosedBatches = 300;
    public const int MaxMockBatches = 50;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private const string InboxLockName = ".inbox";

    private readonly Func<string> _root;
    // The sidebar asks for the open count again and again; only files whose bytes changed are deserialized again.
    private readonly ConcurrentDictionary<string, (DateTime Written, long Length, byte[] Hash, List<ReviewEntry> Entries)> _entries = new(StringComparer.OrdinalIgnoreCase);

    public ReviewStore(Func<string> root) => _root = root;

    public string RootDirectory => Path.GetFullPath(_root());

    public ReviewBatch? Get(string runId) => TryPath(runId) is { } path ? Read(path) : null;

    public List<ReviewBatch> ListBatches()
    {
        var root = RootDirectory;
        if (!Directory.Exists(root)) return [];
        return Directory.GetFiles(root, "*.json")
            .Select(Read)
            .OfType<ReviewBatch>()
            .OrderByDescending(b => b.Timestamp)
            .ToList();
    }

    /// <summary>Inbox lines, newest run first. Only open ones unless includeClosed.</summary>
    public List<ReviewEntry> ListEntries(string? mode = null, bool includeClosed = false, string? pipelineKey = null)
    {
        var root = RootDirectory;
        if (!Directory.Exists(root)) return [];
        var files = new DirectoryInfo(root).GetFiles("*.json");
        foreach (var gone in _entries.Keys.Except(files.Select(f => f.FullName), StringComparer.OrdinalIgnoreCase).ToList()) _entries.TryRemove(gone, out _);
        return files
            .Select(EntriesIn)
            .OrderByDescending(list => list.FirstOrDefault()?.Timestamp)
            .SelectMany(list => list)
            .Where(e => includeClosed || ReviewStatus.IsOpen(e.Status))
            .Where(e => string.IsNullOrWhiteSpace(mode) || string.Equals(e.Mode, mode, StringComparison.OrdinalIgnoreCase))
            .Where(e => string.IsNullOrWhiteSpace(pipelineKey) || string.Equals(e.PipelineKey, pipelineKey, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private List<ReviewEntry> EntriesIn(FileInfo file)
    {
        try
        {
            byte[] bytes;
            using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var ms = new MemoryStream())
            {
                stream.CopyTo(ms);
                bytes = ms.ToArray();
            }
            var hash = SHA256.HashData(bytes);
            if (_entries.TryGetValue(file.FullName, out var known)
                && known.Written == file.LastWriteTimeUtc
                && known.Length == bytes.LongLength
                && known.Hash.AsSpan().SequenceEqual(hash))
            {
                return known.Entries;
            }
            if (JsonSerializer.Deserialize<ReviewBatch>(bytes, JsonOptions) is not { } batch) return [];
            var entries = EntriesOf(batch);
            _entries[file.FullName] = (file.LastWriteTimeUtc, bytes.LongLength, hash, entries);
            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or EndOfStreamException)
        {
            return [];
        }
    }

    private static List<ReviewEntry> EntriesOf(ReviewBatch batch)
    {
        var entries = new List<ReviewEntry>();
        ReviewEntry Base(string kind, string id, string status, string title) => new()
        {
            Kind = kind, RunId = batch.RunId, Id = id, Timestamp = batch.Timestamp, PipelineKey = batch.PipelineKey,
            PipelineName = batch.PipelineName, Mode = batch.Mode, Status = status, Title = title
        };

        foreach (var a in batch.Approvals)
        {
            var entry = Base("approval", a.Id, a.Status, string.IsNullOrWhiteSpace(a.Description) ? a.ActionId : a.Description);
            entry.ActionType = a.ActionType;
            entry.RecordCount = a.RecordIndexes.Count;
            entry.Comment = a.Comment;
            entries.Add(entry);
        }
        foreach (var i in batch.Items)
        {
            var record = batch.Records.ElementAtOrDefault(i.RecordIndex);
            var entry = Base("review", i.Id, i.Status, record?.Source ?? i.Id);
            entry.ProfileKey = i.ProfileKey;
            entry.AiRoute = i.AiRoute;
            entry.AiRouteLabel = i.AiRouteLabel;
            entry.FinalRoute = i.FinalRoute;
            entry.Comment = i.Comment;
            entry.Probability = record is null ? null : ExecutionOf(record, i.ParentActionId)?.PrimaryProbability;
            entries.Add(entry);
        }
        return entries;
    }

    public static DecisionExecutionResult? ExecutionOf(PipelineRecordResult record, string? parentActionId) =>
        string.IsNullOrWhiteSpace(parentActionId)
            ? record.Execution
            : record.ChainedResults.LastOrDefault(c => string.Equals(c.ActionId, parentActionId, StringComparison.OrdinalIgnoreCase))?.Execution;

    /// <summary>
    /// Adds a run's batch. An older open question about the same input is closed as superseded, and a question a person
    /// already answered for the same input and profile version is not asked again.
    /// </summary>
    public void Add(ReviewBatch batch)
    {
        if (batch.Items.Count == 0 && batch.Approvals.Count == 0) return;
        // Dedicated lock name (leading dot is rejected by TryPath) so runId "inbox" cannot self-deadlock.
        using (Lock(InboxLockName))
        {
            foreach (var older in ListBatches())
            {
                if (older.RunId == batch.RunId
                    || !string.Equals(older.Mode, batch.Mode, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(older.PipelineKey, batch.PipelineKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var superseded = new HashSet<string>(StringComparer.Ordinal);
                foreach (var previous in older.Items)
                {
                    foreach (var item in batch.Items.Where(i => i.Fingerprint == previous.Fingerprint && i.Status == ReviewStatus.Pending))
                    {
                        if (previous.Status == ReviewStatus.Resolved)
                        {
                            item.Status = ReviewStatus.Duplicate;
                            item.FinalRoute = previous.FinalRoute;
                            item.Comment = previous.Comment;
                            item.ResolvedAt = previous.ResolvedAt;
                        }
                        else if (previous.Status == ReviewStatus.Pending)
                        {
                            superseded.Add(previous.Id);
                        }
                    }
                }
                foreach (var previous in older.Approvals.Where(a => a.Status == ReviewStatus.Pending && !a.FromReview))
                {
                    if (batch.Approvals.Any(a => a.Fingerprint == previous.Fingerprint)) superseded.Add(previous.Id);
                }
                if (superseded.Count == 0) continue;

                Update(older.RunId, current =>
                {
                    foreach (var i in current.Items.Where(i => superseded.Contains(i.Id) && i.Status == ReviewStatus.Pending)) i.Status = ReviewStatus.Superseded;
                    foreach (var a in current.Approvals.Where(a => superseded.Contains(a.Id) && a.Status == ReviewStatus.Pending)) a.Status = ReviewStatus.Superseded;
                    return true;
                });
            }

            using (Lock(batch.RunId)) Write(batch);
            Trim();
        }
    }

    /// <summary>Reads, changes and writes one batch while no other process can. Null when the batch does not exist.</summary>
    public T? Update<T>(string runId, Func<ReviewBatch, T> change)
    {
        var path = TryPath(runId);
        if (path is null || !File.Exists(path)) return default;
        using (Lock(runId))
        {
            var batch = Read(path);
            if (batch is null) return default;
            var result = change(batch);
            Write(batch);
            return result;
        }
    }

    private static bool IsLiveMode(string? mode) => string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase);

    private void Trim()
    {
        var batches = ListBatches();
        var drop = batches.Where(b => !IsLiveMode(b.Mode)).Skip(MaxMockBatches)
            .Concat(batches.Where(b => IsLiveMode(b.Mode) && !b.HasOpen).Skip(MaxClosedBatches));
        foreach (var batch in drop)
        {
            if (TryPath(batch.RunId) is not { } path) continue;
            var deleted = false;
            try
            {
                using (Lock(batch.RunId))
                {
                    if (!File.Exists(path)) continue;
                    // Re-check under the batch lock in case Update changed it before we acquired the lock.
                    if (Read(path) is { } current && IsLiveMode(current.Mode) && current.HasOpen) continue;
                    File.Delete(path);
                    deleted = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next time */ }
            if (deleted)
            {
                TryDeleteLockFile(batch.RunId, path);
            }
        }
    }

    private void TryDeleteLockFile(string runId, string batchPath)
    {
        try
        {
            if (File.Exists(batchPath)) return;
            var lockPath = Path.Combine(RootDirectory, runId + ".lock");
            if (File.Exists(lockPath)) File.Delete(lockPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of stale Unix lock files.
        }
    }

    private void Write(ReviewBatch batch)
    {
        var path = TryPath(batch.RunId) ?? throw new ArgumentException($"Invalid runId: {batch.RunId}");
        StoreFileLock.WriteAllTextAtomic(path, JsonSerializer.Serialize(batch, JsonOptions), moveRetryAttempts: 20);
    }

    private static ReviewBatch? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<ReviewBatch>(stream, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private FileStream Lock(string name)
    {
        Directory.CreateDirectory(RootDirectory);
        var path = Path.Combine(RootDirectory, name + ".lock");
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // Avoid DeleteOnClose on Unix: unlinking lets concurrent processes lock different inodes.
                var options = OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None;
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, options);
                MacBackupExclusion.ExcludeFromBackup(path);
                return stream;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 400)
            {
                Thread.Sleep(25);
            }
        }
    }

    private string? TryPath(string? runId)
    {
        var id = runId?.Trim();
        return string.IsNullOrEmpty(id) || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? null
            : Path.Combine(RootDirectory, id + ".json");
    }
}
