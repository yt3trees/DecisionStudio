using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decision.Core.Models;

namespace Decision.Core.Storage;

public sealed class ExecutionHistoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public string Source { get; set; } = "playground";
    public string? SourceName { get; set; }
    public string ProfileKey { get; set; } = string.Empty;
    public string? ProfileName { get; set; }
    public string Mode { get; set; } = "live";
    public string? Model { get; set; }
    public string ContextKind { get; set; } = "text";
    public string ContextText { get; set; } = string.Empty;
    public bool ContextTruncated { get; set; }
    public string Route { get; set; } = string.Empty;
    public string RouteLabel { get; set; } = string.Empty;
    public string RouteColor { get; set; } = "info";
    public string? PrimaryQuestion { get; set; }
    public double? PrimaryProbability { get; set; }
    public double Threshold { get; set; }
    public long LatencyMs { get; set; }
    public string? ErrorKind { get; set; }
    public string? ErrorMessage { get; set; }
    public List<DecisionAnswerDto> Answers { get; set; } = [];
}

public sealed class ExecutionHistoryQuery
{
    public string? ProfileKey { get; set; }
    public string? Mode { get; set; }
    public string? Source { get; set; }
    public string? Keyword { get; set; }
    public int Limit { get; set; } = 500;
}

/// <summary>
/// Append-only JSON Lines store of decision executions, shared across all profiles.
/// </summary>
public sealed class ExecutionHistoryStore
{
    public const int MaxContextChars = 4000;
    public const int MaxEntries = 10000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly object _lock = new();
    private int _appendsSinceTrim;

    public ExecutionHistoryStore(string filePath)
    {
        SetFilePath(filePath);
    }

    public string FilePath { get; private set; } = string.Empty;

    public void SetFilePath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("History file path must not be empty.", nameof(filePath));
        }

        var full = Path.GetFullPath(filePath.Trim());
        lock (_lock)
        {
            FilePath = full;
            _appendsSinceTrim = 0;
        }
    }

    public static string DefaultPathFor(string profilesDir)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(profilesDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            ?? profilesDir;
        return Path.Combine(parent, "history", "execution-history.jsonl");
    }

    public ExecutionHistoryEntry Record(
        DecisionExecutionResult result,
        string contextKind,
        string contextText,
        string source,
        string? sourceName = null,
        string? profileName = null)
    {
        var text = contextText ?? string.Empty;
        var truncated = text.Length > MaxContextChars;
        var entry = new ExecutionHistoryEntry
        {
            Source = string.IsNullOrWhiteSpace(source) ? "playground" : source,
            SourceName = sourceName,
            ProfileKey = result.ProfileKey,
            ProfileName = profileName,
            Mode = result.Mode,
            Model = result.Model,
            ContextKind = contextKind,
            ContextText = truncated ? text[..CutPoint(text, MaxContextChars)] : text,
            ContextTruncated = truncated,
            Route = result.Route,
            RouteLabel = result.RouteLabel,
            RouteColor = result.RouteColor,
            PrimaryQuestion = result.PrimaryQuestion,
            PrimaryProbability = result.PrimaryProbability,
            Threshold = result.Threshold,
            LatencyMs = result.LatencyMs,
            ErrorKind = result.ErrorKind,
            ErrorMessage = result.ErrorMessage,
            Answers = result.Answers
        };
        Append(entry);
        return entry;
    }

    // Never cut between the two halves of a surrogate pair (emoji etc.): a lone half is stored as a broken character.
    private static int CutPoint(string text, int max) => char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;

    public void Append(ExecutionHistoryEntry entry)
    {
        var line = JsonSerializer.Serialize(entry, JsonOptions);
        lock (_lock)
        {
            var filePath = FilePath;
            StoreFileLock.WithWriteLock(filePath, () =>
            {
                OwnerOnlyStorage.EnsurePrivateDirectory(Path.GetDirectoryName(filePath)!);
                OwnerOnlyStorage.AppendAllTextPrivate(filePath, line + Environment.NewLine, new UTF8Encoding(false));
                if (++_appendsSinceTrim >= 200)
                {
                    _appendsSinceTrim = 0;
                    TrimUnlocked();
                }
            });
        }
    }

    public IReadOnlyList<ExecutionHistoryEntry> Query(ExecutionHistoryQuery? query = null)
    {
        query ??= new ExecutionHistoryQuery();
        var limit = Math.Clamp(query.Limit <= 0 ? 500 : query.Limit, 1, MaxEntries);
        var results = new List<ExecutionHistoryEntry>();

        foreach (var entry in ReadAllEntries().AsEnumerable().Reverse())
        {
            if (!Matches(entry, query))
            {
                continue;
            }

            results.Add(entry);
            if (results.Count >= limit)
            {
                break;
            }
        }

        return results;
    }

    public int Count() => ReadAllEntries().Count;

    public void Clear()
    {
        lock (_lock)
        {
            var filePath = FilePath;
            StoreFileLock.WithWriteLock(filePath, () =>
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            });
        }
    }

    private static bool Matches(ExecutionHistoryEntry entry, ExecutionHistoryQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.ProfileKey)
            && !string.Equals(entry.ProfileKey, query.ProfileKey, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.Mode)
            && !string.Equals(entry.Mode, query.Mode, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.Source)
            && !string.Equals(entry.Source, query.Source, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            var k = query.Keyword;
            return entry.ContextText.Contains(k, StringComparison.OrdinalIgnoreCase)
                || entry.RouteLabel.Contains(k, StringComparison.OrdinalIgnoreCase)
                || entry.Route.Contains(k, StringComparison.OrdinalIgnoreCase)
                || entry.ProfileKey.Contains(k, StringComparison.OrdinalIgnoreCase)
                || (entry.SourceName?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false);
        }

        return true;
    }

    private List<ExecutionHistoryEntry> ReadAllEntries()
    {
        string[] lines;
        lock (_lock)
        {
            if (!File.Exists(FilePath))
            {
                return [];
            }

            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var list = new List<string>();
            while (reader.ReadLine() is { } l) list.Add(l);
            lines = [.. list];
        }

        var entries = new List<ExecutionHistoryEntry>(lines.Length);
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                var entry = JsonSerializer.Deserialize<ExecutionHistoryEntry>(line, JsonOptions);
                if (entry is not null)
                {
                    entries.Add(entry);
                }
            }
            catch (JsonException)
            {
                // Skip corrupted lines (e.g. partial writes) rather than failing the whole history.
            }
        }

        return entries;
    }

    private void TrimUnlocked()
    {
        if (!File.Exists(FilePath))
        {
            return;
        }

        var lines = File.ReadAllLines(FilePath, Encoding.UTF8);
        if (lines.Length <= MaxEntries)
        {
            return;
        }

        StoreFileLock.WriteAllTextAtomic(FilePath, string.Join(Environment.NewLine, lines[^MaxEntries..]) + Environment.NewLine, ownerOnly: true);
    }
}
