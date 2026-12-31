using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Decision.Core.Storage;

/// <summary>
/// Stores secret environment variable values per pipeline outside the repository / .pipeline.json files.
/// On Windows, values are encrypted per-user with DPAPI (CryptProtectData, CurrentUser scope) so the same user's
/// Web GUI, CLI, and scheduled tasks can decrypt them without exposing plaintext on disk.
/// On macOS and Linux, values are stored as plaintext with owner-only (0600) file permissions.
/// </summary>
public sealed class PipelineSecretStore
{
    private const string DpapiPrefix = "dpapi:";
    private const string PlainPrefix = "plain:";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class SecretFileData
    {
        [JsonPropertyName("version")]
        public int Version { get; set; } = 1;

        [JsonPropertyName("pipelines")]
        public Dictionary<string, Dictionary<string, string>> Pipelines { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    public string FilePath { get; }

    public PipelineSecretStore(string? filePath = null)
    {
        FilePath = Path.GetFullPath(ResolveFilePath(filePath));
    }

    public static string ResolveFilePath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return explicitPath;
        }

        var envPath = Environment.GetEnvironmentVariable("DECISION_PIPELINE_SECRETS_FILE");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            return envPath;
        }

        var settingsPath = UserSettingsStore.ResolveFilePath();
        var dir = Path.GetDirectoryName(settingsPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            var target = Path.Combine(dir, "pipeline-secrets.json");
            if (OperatingSystem.IsMacOS() && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DECISION_SETTINGS_FILE")))
            {
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                UserSettingsStore.TryMigrateLegacyFile(
                    UserSettingsStore.ResolveLegacyDirectory(localAppData, userProfile),
                    "pipeline-secrets.json",
                    target);
            }

            return target;
        }

        return Path.Combine(AppContext.BaseDirectory, "pipeline-secrets.json");
    }

    public static string NormalizePipelineKey(string pipelineKey)
    {
        var key = (pipelineKey ?? string.Empty).Trim().Replace('\\', '/').Trim('/');
        if (key.EndsWith(PipelineStore.PipelineSuffix, StringComparison.OrdinalIgnoreCase))
        {
            key = key[..^PipelineStore.PipelineSuffix.Length];
        }

        var segments = key.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return string.Join('/', segments);
    }

    /// <summary>Returns the set of secret variable names that currently have a usable (decryptable) saved value for the pipeline.</summary>
    public HashSet<string> GetSecretNames(string pipelineKey) => GetSecretStatus(pipelineKey).Usable;

    /// <summary>Returns secret variable names stored with Windows DPAPI that cannot be decrypted on the current OS.</summary>
    public HashSet<string> GetUnreadableSecretNames(string pipelineKey) => GetSecretStatus(pipelineKey).NeedsReentry;

    /// <summary>Returns both usable (decryptable) and unreadable (needs re-entry) secret variable names for the pipeline.</summary>
    public (HashSet<string> Usable, HashSet<string> NeedsReentry) GetSecretStatus(string pipelineKey)
    {
        var usable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var needsReentry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var key = NormalizePipelineKey(pipelineKey);
        if (string.IsNullOrEmpty(key)) return (usable, needsReentry);

        lock (StoreFileLock.GetInProcessLock(FilePath))
        {
            var data = LoadInternal(throwOnError: false);
            if (!data.Pipelines.TryGetValue(key, out var map) || map.Count == 0)
            {
                return (usable, needsReentry);
            }

            foreach (var (name, encoded) in map)
            {
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(encoded)) continue;
                if (NeedsReentryOnCurrentOs(encoded))
                {
                    needsReentry.Add(name);
                }
                else
                {
                    usable.Add(name);
                }
            }
        }

        return (usable, needsReentry);
    }

    /// <summary>Decrypts and returns all saved secret values for the pipeline. Internal execution use only.</summary>
    public Dictionary<string, string> GetSecrets(string pipelineKey)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var key = NormalizePipelineKey(pipelineKey);
        if (string.IsNullOrEmpty(key)) return result;

        lock (StoreFileLock.GetInProcessLock(FilePath))
        {
            var data = LoadInternal(throwOnError: false);
            if (!data.Pipelines.TryGetValue(key, out var map) || map.Count == 0)
            {
                return result;
            }

            foreach (var (name, encoded) in map)
            {
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(encoded)) continue;
                var plain = Unprotect(encoded);
                if (plain is not null)
                {
                    result[name] = plain;
                }
            }
        }

        return result;
    }

    public void SetSecret(string pipelineKey, string varName, string value)
    {
        var key = NormalizePipelineKey(pipelineKey);
        var name = (varName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(name)) return;
        if (!Decision.Core.Models.PipelineEnvHelper.IsValidName(name) || Decision.Core.Models.PipelineEnvHelper.IsReservedName(name))
        {
            throw new ArgumentException($"Invalid or reserved environment variable name: {name}", nameof(varName));
        }

        StoreFileLock.WithWriteLock(FilePath, () =>
        {
            var data = LoadInternal(throwOnError: true);
            if (!data.Pipelines.TryGetValue(key, out var map))
            {
                map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                data.Pipelines[key] = map;
            }

            map[name] = Protect(value ?? string.Empty);
            SaveInternal(data);
        });
    }

    public bool RemoveSecret(string pipelineKey, string varName)
    {
        var key = NormalizePipelineKey(pipelineKey);
        var name = (varName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(name)) return false;

        return StoreFileLock.WithWriteLock(FilePath, () =>
        {
            var data = LoadInternal(throwOnError: true);
            if (!data.Pipelines.TryGetValue(key, out var map)) return false;
            var removed = map.Remove(name);
            if (removed)
            {
                if (map.Count == 0) data.Pipelines.Remove(key);
                SaveInternal(data);
            }
            return removed;
        });
    }

    /// <summary>
    /// Applies a batch of secret updates for one pipeline:
    /// non-empty value = encrypt and store, empty/null value = remove.
    /// When <paramref name="keepSecretNames"/> is provided, any stored secret not in that set is also removed.
    /// </summary>
    public void ApplyUpdates(
        string pipelineKey,
        IDictionary<string, string?>? updates,
        IEnumerable<string>? keepSecretNames = null)
    {
        var key = NormalizePipelineKey(pipelineKey);
        if (string.IsNullOrEmpty(key)) return;

        StoreFileLock.WithWriteLock(FilePath, () =>
        {
            var data = LoadInternal(throwOnError: true);
            var hasExisting = data.Pipelines.TryGetValue(key, out var map);
            map ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var changed = false;

            if (updates is not null)
            {
                foreach (var (rawName, val) in updates)
                {
                    var name = (rawName ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(name)) continue;
                    if (string.IsNullOrEmpty(val))
                    {
                        if (map.Remove(name)) changed = true;
                    }
                    else
                    {
                        if (!Decision.Core.Models.PipelineEnvHelper.IsValidName(name) || Decision.Core.Models.PipelineEnvHelper.IsReservedName(name))
                        {
                            throw new ArgumentException($"Invalid or reserved environment variable name: {name}", nameof(updates));
                        }
                        map[name] = Protect(val);
                        changed = true;
                    }
                }
            }

            if (keepSecretNames is not null)
            {
                var keep = new HashSet<string>(
                    keepSecretNames.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var existing in map.Keys.ToList())
                {
                    if (!keep.Contains(existing))
                    {
                        map.Remove(existing);
                        changed = true;
                    }
                }
            }

            if (map.Count == 0)
            {
                if (hasExisting)
                {
                    data.Pipelines.Remove(key);
                    changed = true;
                }
            }
            else if (!hasExisting && changed)
            {
                data.Pipelines[key] = map;
            }

            if (changed)
            {
                SaveInternal(data);
            }
        });
    }

    public void DeletePipeline(string pipelineKey)
    {
        var key = NormalizePipelineKey(pipelineKey);
        if (string.IsNullOrEmpty(key)) return;

        StoreFileLock.WithWriteLock(FilePath, () =>
        {
            var data = LoadInternal(throwOnError: true);
            if (data.Pipelines.Remove(key))
            {
                SaveInternal(data);
            }
        });
    }

    public void MovePipeline(string sourceKey, string targetKey)
    {
        var src = NormalizePipelineKey(sourceKey);
        var dst = NormalizePipelineKey(targetKey);
        if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst) ||
            string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        StoreFileLock.WithWriteLock(FilePath, () =>
        {
            var data = LoadInternal(throwOnError: true);
            if (!data.Pipelines.TryGetValue(src, out var map)) return;
            data.Pipelines.Remove(src);
            data.Pipelines[dst] = map;
            SaveInternal(data);
        });
    }

    public void MoveFolder(string sourceFolder, string targetFolder)
    {
        var srcPrefix = NormalizePipelineKey(sourceFolder) + "/";
        var dstPrefix = NormalizePipelineKey(targetFolder) + "/";
        if (srcPrefix == "/" || dstPrefix == "/" ||
            string.Equals(srcPrefix, dstPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        StoreFileLock.WithWriteLock(FilePath, () =>
        {
            var data = LoadInternal(throwOnError: true);
            var matches = data.Pipelines.Keys
                .Where(k => k.StartsWith(srcPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 0) return;

            foreach (var oldKey in matches)
            {
                var map = data.Pipelines[oldKey];
                data.Pipelines.Remove(oldKey);
                var newKey = dstPrefix + oldKey[srcPrefix.Length..];
                data.Pipelines[newKey] = map;
            }

            SaveInternal(data);
        });
    }

    public void DeleteFolder(string folderPath)
    {
        var prefix = NormalizePipelineKey(folderPath) + "/";
        if (prefix == "/") return;

        StoreFileLock.WithWriteLock(FilePath, () =>
        {
            var data = LoadInternal(throwOnError: true);
            var matches = data.Pipelines.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 0) return;

            foreach (var k in matches)
            {
                data.Pipelines.Remove(k);
            }

            SaveInternal(data);
        });
    }

    private SecretFileData LoadInternal(bool throwOnError)
    {
        try
        {
            if (!File.Exists(FilePath)) return new SecretFileData();
            var json = StoreFileLock.ReadAllTextWithRetry(FilePath);
            var parsed = JsonSerializer.Deserialize<SecretFileData>(json, JsonOptions);
            if (parsed is null)
            {
                if (throwOnError)
                {
                    throw new InvalidDataException($"Secrets file '{FilePath}' is empty or invalid JSON.");
                }

                return new SecretFileData();
            }

            var normalized = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            if (parsed.Pipelines is not null)
            {
                foreach (var (k, v) in parsed.Pipelines)
                {
                    if (v is null) continue;
                    var inner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (varName, secretVal) in v)
                    {
                        if (!string.IsNullOrWhiteSpace(varName) && !string.IsNullOrEmpty(secretVal))
                        {
                            inner[varName] = secretVal;
                        }
                    }
                    if (inner.Count > 0)
                    {
                        var normKey = NormalizePipelineKey(k);
                        if (string.IsNullOrEmpty(normKey)) continue;
                        if (normalized.TryGetValue(normKey, out var existing))
                        {
                            foreach (var (varName, secretVal) in inner)
                            {
                                existing[varName] = secretVal;
                            }
                        }
                        else
                        {
                            normalized[normKey] = inner;
                        }
                    }
                }
            }

            parsed.Pipelines = normalized;
            return parsed;
        }
        catch (Exception ex) when (!throwOnError && ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new SecretFileData();
        }
    }

    private void SaveInternal(SecretFileData data)
    {
        var json = JsonSerializer.Serialize(data, JsonOptions);
        StoreFileLock.WriteAllTextAtomic(FilePath, json, ownerOnly: true);
    }

    internal static bool IsDpapiProtected(string? stored) =>
        !string.IsNullOrEmpty(stored) && stored.StartsWith(DpapiPrefix, StringComparison.Ordinal);

    internal static bool NeedsReentryOnCurrentOs(string? stored) =>
        !OperatingSystem.IsWindows() && IsDpapiProtected(stored);

    internal static string? ProtectForSettings(string? plainText) =>
        string.IsNullOrEmpty(plainText) || !OperatingSystem.IsWindows() ? plainText : Protect(plainText);

    internal static string? UnprotectForSettings(string? stored) =>
        IsDpapiProtected(stored)
            ? Unprotect(stored!)
            : stored;

    private static string Protect(string plainText)
    {
        if (OperatingSystem.IsWindows())
        {
            var bytes = Encoding.UTF8.GetBytes(plainText);
            var encrypted = DpapiProtect(bytes);
            return DpapiPrefix + Convert.ToBase64String(encrypted);
        }

        return PlainPrefix + plainText;
    }

    private static string? Unprotect(string stored)
    {
        if (stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows()) return null;
            try
            {
                var encrypted = Convert.FromBase64String(stored[DpapiPrefix.Length..]);
                var decrypted = DpapiUnprotect(encrypted);
                return Encoding.UTF8.GetString(decrypted);
            }
            catch
            {
                return null;
            }
        }

        if (stored.StartsWith(PlainPrefix, StringComparison.Ordinal))
        {
            return stored[PlainPrefix.Length..];
        }

        return stored;
    }

    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] DpapiProtect(byte[] plain)
    {
        var inputBlob = new DataBlob();
        var outputBlob = new DataBlob();
        try
        {
            inputBlob.cbData = plain.Length;
            inputBlob.pbData = Marshal.AllocHGlobal(Math.Max(1, plain.Length));
            if (plain.Length > 0) Marshal.Copy(plain, 0, inputBlob.pbData, plain.Length);

            if (!CryptProtectData(ref inputBlob, "DecisionStudioPipelineSecret", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob))
            {
                throw new InvalidOperationException($"CryptProtectData failed with error {Marshal.GetLastWin32Error()}.");
            }

            var result = new byte[outputBlob.cbData];
            if (outputBlob.cbData > 0) Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            if (inputBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inputBlob.pbData);
            if (outputBlob.pbData != IntPtr.Zero) LocalFree(outputBlob.pbData);
        }
    }

    private static byte[] DpapiUnprotect(byte[] encrypted)
    {
        var inputBlob = new DataBlob();
        var outputBlob = new DataBlob();
        try
        {
            inputBlob.cbData = encrypted.Length;
            inputBlob.pbData = Marshal.AllocHGlobal(Math.Max(1, encrypted.Length));
            if (encrypted.Length > 0) Marshal.Copy(encrypted, 0, inputBlob.pbData, encrypted.Length);

            if (!CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob))
            {
                throw new InvalidOperationException($"CryptUnprotectData failed with error {Marshal.GetLastWin32Error()}.");
            }

            var result = new byte[outputBlob.cbData];
            if (outputBlob.cbData > 0) Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            if (inputBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inputBlob.pbData);
            if (outputBlob.pbData != IntPtr.Zero) LocalFree(outputBlob.pbData);
        }
    }
}
