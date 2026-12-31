using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Decision.Core.Storage;

public sealed class NewOnlyItem
{
    [JsonPropertyName("contentHash")]
    public string ContentHash { get; set; } = string.Empty;

    [JsonPropertyName("at")]
    public DateTimeOffset At { get; set; }

    [JsonPropertyName("runId")]
    public string RunId { get; set; } = string.Empty;

    [JsonPropertyName("route")]
    public string? Route { get; set; }
}

/// <summary>What one pipeline has judged already.</summary>
public sealed class NewOnlyMemory
{
    [JsonPropertyName("pipelineKey")]
    public string PipelineKey { get; set; } = string.Empty;

    /// <summary>Fingerprint of the way of judging the remembered records were last accepted with.</summary>
    [JsonPropertyName("rules")]
    public string? Rules { get; set; }

    [JsonPropertyName("lastRunAt")]
    public DateTimeOffset? LastRunAt { get; set; }

    [JsonPropertyName("items")]
    public Dictionary<string, NewOnlyItem> Items { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>history/new-only/: one file per pipeline. The folder may move while the app runs, so it is asked for each time.</summary>
public sealed class NewOnlyStore(Func<string> directory)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _lock = new();

    private string FileOf(string pipelineKey)
    {
        var lower = pipelineKey.Normalize(NormalizationForm.FormC).Replace('\\', '/').Trim('/').ToLowerInvariant();
        var readable = new string(lower.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').Take(60).ToArray());
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lower)))[..12].ToLowerInvariant();
        return Path.Combine(directory(), $"{readable}-{hash}.json");
    }

    public NewOnlyMemory Load(string pipelineKey)
    {
        lock (_lock) return Read(pipelineKey);
    }

    /// <summary>Reads, changes and writes back in one step, so two runs of a pipeline do not drop each other's records.</summary>
    public void Update(string pipelineKey, Action<NewOnlyMemory> change)
    {
        var path = FileOf(pipelineKey);
        lock (_lock)
        {
            StoreFileLock.WithWriteLock(path, () =>
            {
                var memory = Read(pipelineKey);
                change(memory);
                Write(pipelineKey, memory);
            });
        }
    }

    public void Delete(string pipelineKey)
    {
        var path = FileOf(pipelineKey);
        lock (_lock)
        {
            StoreFileLock.WithWriteLock(path, () =>
            {
                if (File.Exists(path)) File.Delete(path);
            });
        }
    }

    public void Move(string sourceKey, string targetKey)
    {
        lock (_lock)
        {
            var source = FileOf(sourceKey);
            var target = FileOf(targetKey);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(source, target, comparison)) return;
            var (first, second) = string.Compare(source, target, comparison) <= 0 ? (source, target) : (target, source);
            StoreFileLock.WithWriteLock(first, () =>
                StoreFileLock.WithWriteLock(second, () =>
                {
                    if (!File.Exists(source))
                    {
                        // A pipeline without memory takes the key: nothing left there may count for it.
                        if (File.Exists(target)) File.Delete(target);
                        return;
                    }

                    Write(targetKey, Read(sourceKey));
                    File.Delete(source);
                }));
        }
    }

    private NewOnlyMemory Read(string pipelineKey)
    {
        var path = FileOf(pipelineKey);
        if (!File.Exists(path)) return new NewOnlyMemory { PipelineKey = pipelineKey };
        try
        {
            var memory = JsonSerializer.Deserialize<NewOnlyMemory>(File.ReadAllText(path, Encoding.UTF8), Json)
                ?? new NewOnlyMemory { PipelineKey = pipelineKey };
            if (memory.Items.Keys.Any(k => !k.IsNormalized(NormalizationForm.FormC)))
            {
                var normalized = new Dictionary<string, NewOnlyItem>(memory.Items.Count, StringComparer.Ordinal);
                foreach (var (k, v) in memory.Items)
                {
                    var nk = k.Normalize(NormalizationForm.FormC);
                    if (!normalized.TryGetValue(nk, out var existing) || v.At >= existing.At)
                    {
                        normalized[nk] = v;
                    }
                }
                memory.Items = normalized;
            }
            return memory;
        }
        catch (JsonException ex)
        {
            // Starting over would judge everything again without anyone asking for it.
            throw new InvalidDataException($"The record of judged items is broken. Delete it (\"Forget what was judged\") or the file {path}.", ex);
        }
    }

    private void Write(string pipelineKey, NewOnlyMemory memory)
    {
        memory.PipelineKey = pipelineKey;
        var path = FileOf(pipelineKey);
        StoreFileLock.WriteAllTextAtomic(path, JsonSerializer.Serialize(memory, Json));
    }
}
