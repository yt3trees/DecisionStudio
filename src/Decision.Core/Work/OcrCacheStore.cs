using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Decision.Core.Storage;

namespace Decision.Core.Work;

/// <summary>One cached OCR result. Only successful reads are stored.</summary>
public sealed class OcrCacheEntry
{
    public string Text { get; init; } = string.Empty;
    public string? Problem { get; init; }
    public string? WarningCode { get; init; }
    public string? EngineUsed { get; init; }
    public int OcrPages { get; init; }
    public int? Pages { get; init; }
    public bool Truncated { get; init; }
}

/// <summary>
/// Keeps OCR results next to the history, keyed by the SHA-256 of the file and the read mode, so running the same
/// batch again costs no time and no tokens. A cache directory that is empty turns the cache off.
/// </summary>
public sealed class OcrCacheStore
{
    public const int DefaultMaxEntries = 500;
    public const long DefaultMaxTotalBytes = 200L * 1024 * 1024;
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(90);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly string? _directory;
    private readonly int _maxEntries;
    private readonly long _maxTotalBytes;
    private readonly TimeSpan _maxAge;

    public OcrCacheStore(
        string? directory,
        int maxEntries = DefaultMaxEntries,
        long maxTotalBytes = DefaultMaxTotalBytes,
        TimeSpan? maxAge = null)
    {
        _directory = string.IsNullOrWhiteSpace(directory) ? null : directory;
        _maxEntries = Math.Max(0, maxEntries);
        _maxTotalBytes = Math.Max(0, maxTotalBytes);
        _maxAge = maxAge ?? DefaultMaxAge;
    }

    public string? Directory => _directory;
    public bool Enabled => _directory is not null;

    public static string ModeSignature(DocumentReadOptions options) => DocumentReadOptions.ModeSignature(options);

    /// <summary>SHA-256 of the file bytes plus a readable, filesystem-safe form of the mode signature.</summary>
    public static string ComputeKey(byte[] fileBytes, string modeSignature, string? variant = null)
    {
        var fileHash = Convert.ToHexString(SHA256.HashData(fileBytes)).ToLowerInvariant();
        var signature = string.IsNullOrEmpty(variant) ? modeSignature : modeSignature + "|" + variant;
        var slug = Slug(signature);
        var signatureHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature))).ToLowerInvariant()[..8];
        return $"{fileHash}-{slug}-{signatureHash}";
    }

    /// <summary>Null when caching is off or images are left unread.</summary>
    public string? KeyFor(byte[] fileBytes, DocumentReadOptions options, string? variant = null)
    {
        if (!Enabled || options.ImageMode == ImageReadMode.Off) return null;
        return ComputeKey(fileBytes, DocumentReadOptions.ModeSignature(options), variant);
    }

    public bool TryRead(string? key, out OcrCacheEntry entry)
    {
        entry = new OcrCacheEntry();
        if (_directory is null || string.IsNullOrEmpty(key)) return false;
        try
        {
            var path = Path.Combine(_directory, key + ".json");
            if (!File.Exists(path)) return false;
            var cached = JsonSerializer.Deserialize<OcrCacheEntry>(File.ReadAllBytes(path), Json);
            if (cached is null) return false;
            entry = cached;
            return true;
        }
        // A damaged cache file is a miss, never an error for the caller.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public bool Write(string? key, OcrCacheEntry entry)
    {
        if (_directory is null || string.IsNullOrEmpty(key)) return false;
        string? temporary = null;
        try
        {
            System.IO.Directory.CreateDirectory(_directory);
            MacBackupExclusion.ExcludeFromBackup(_directory);
            var path = Path.Combine(_directory, key + ".json");
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(entry, Json));
            File.Move(temporary, path, overwrite: true);
            Prune(excludeFileName: key + ".json");
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (temporary is not null)
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            }

            return false;
        }
    }

    public (int Entries, long TotalBytes) GetUsage()
    {
        if (_directory is null || !System.IO.Directory.Exists(_directory)) return (0, 0);
        try
        {
            var files = new DirectoryInfo(_directory).EnumerateFiles("*.json").ToList();
            return (files.Count, files.Sum(f => f.Length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// Removes stale temp files and expired or excess cache entries (oldest first).
    /// Best-effort: never throws on I/O failures.
    /// </summary>
    public (int Removed, long BytesFreed) Prune(
        TimeSpan? maxAge = null,
        int? maxEntries = null,
        long? maxTotalBytes = null,
        string? excludeFileName = null)
    {
        if (_directory is null || !System.IO.Directory.Exists(_directory)) return (0, 0);
        var ageLimit = maxAge ?? _maxAge;
        var entryLimit = Math.Max(0, maxEntries ?? _maxEntries);
        var byteLimit = Math.Max(0, maxTotalBytes ?? _maxTotalBytes);
        var now = DateTime.UtcNow;
        var removed = 0;
        long bytesFreed = 0;

        try
        {
            var dirInfo = new DirectoryInfo(_directory);
            foreach (var tmp in dirInfo.EnumerateFiles("*.tmp"))
            {
                if (now - tmp.LastWriteTimeUtc > TimeSpan.FromHours(1))
                {
                    try
                    {
                        var len = tmp.Length;
                        tmp.Delete();
                        bytesFreed += len;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }

            var files = dirInfo.EnumerateFiles("*.json")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .ToList();

            var keptCount = 0;
            long keptBytes = 0;
            foreach (var file in files)
            {
                var isExcluded = excludeFileName is not null
                    && string.Equals(file.Name, excludeFileName, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                var len = file.Length;
                var expired = ageLimit > TimeSpan.Zero && now - file.LastWriteTimeUtc > ageLimit;
                var overCount = entryLimit >= 0 && keptCount >= entryLimit;
                var overBytes = byteLimit >= 0 && keptBytes + len > byteLimit;

                if (!isExcluded && (expired || overCount || overBytes))
                {
                    try
                    {
                        file.Delete();
                        removed++;
                        bytesFreed += len;
                        continue;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }

                keptCount++;
                keptBytes += len;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cache pruning.
        }

        return (removed, bytesFreed);
    }

    private static string Slug(string signature)
    {
        var slug = new StringBuilder();
        foreach (var c in signature.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.') slug.Append(c);
            else if (slug.Length == 0 || slug[^1] != '-') slug.Append('-');
        }

        var text = slug.ToString().Trim('-');
        if (text.Length == 0) text = "v1";
        return text.Length > 64 ? text[..64] : text;
    }
}
