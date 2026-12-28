using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly string? _directory;

    public OcrCacheStore(string? directory) =>
        _directory = string.IsNullOrWhiteSpace(directory) ? null : directory;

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
            var path = Path.Combine(_directory, key + ".json");
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(entry, Json));
            File.Move(temporary, path, overwrite: true);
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
