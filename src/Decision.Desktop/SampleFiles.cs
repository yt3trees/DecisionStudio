using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Decision.Desktop;

/// <summary>
/// Brings the bundled samples (profiles, pipelines, samples) up to date after an update. The updater never touches those
/// folders because users keep their own work there, so the samples travel inside the exe and are written from here.
/// </summary>
internal static class SampleFiles
{
    internal const string KnownEntry = "known.json";

    /// <param name="Files">Every version of each sample ever committed, as git blob ids.</param>
    /// <param name="Shipped">Samples that every install able to update itself started with. A missing one was deleted by the user.</param>
    internal sealed record Known(Dictionary<string, string[]> Files, string[] Shipped);

    internal sealed record Result(int Changed, IReadOnlyList<string> Errors);

    internal static string StatePath(string root) => Path.Combine(root, "history", "samples.json");

    public static Result Refresh(string root)
    {
        using var pack = typeof(SampleFiles).Assembly.GetManifestResourceStream("Decision.Desktop.Samples.zip");
        return pack is null ? new(0, []) : Refresh(pack, root);
    }

    internal static Result Refresh(Stream pack, string root)
    {
        using var zip = new ZipArchive(pack, ZipArchiveMode.Read, leaveOpen: true);
        Known known;
        using (var stream = zip.GetEntry(KnownEntry)!.Open())
            known = JsonSerializer.Deserialize<Known>(stream, JsonSerializerOptions.Web)!;
        var entries = zip.Entries.Where(e => e.FullName != KnownEntry && !e.FullName.EndsWith('/')).ToList();

        // Samples this install has already been given: one that is missing now was deleted, so it stays deleted.
        var given = ReadState(root) ?? new HashSet<string>(
            Directory.Exists(Path.Combine(root, "pipelines", "Sample")) ? known.Shipped : entries.Select(e => e.FullName),
            StringComparer.OrdinalIgnoreCase);
        var linked = new[] { "profiles", "pipelines", "samples" }.Where(name => IsLink(Path.Combine(root, name))).ToHashSet();
        var existingSamples = entries.Select(e => SampleFolder(e.FullName)).OfType<string>().Distinct()
            .Where(folder => Directory.Exists(Path.Combine(root, folder))).ToHashSet();

        int changed = 0;
        var errors = new List<string>();
        foreach (var entry in entries)
        {
            var name = entry.FullName;
            if (linked.Contains(name.Split('/')[0])) continue; // The folder really lives somewhere else, such as a repository.
            var target = Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (File.Exists(target))
                {
                    var current = BlobIds(File.ReadAllBytes(target));
                    var latest = BlobIds(Read(entry));
                    if (!current.Overlaps(latest) && known.Files.TryGetValue(name, out var versions) && current.Overlaps(versions))
                    {
                        Write(entry, target);
                        changed++;
                    }
                }
                // An inbox that is already there may hold the user's real files; do not mix sample data into it.
                else if (!given.Contains(name) &&
                         !(SampleFolder(name) is { } folder && existingSamples.Contains(folder) && name.StartsWith(folder + "/inbox/", StringComparison.Ordinal)))
                {
                    Write(entry, target);
                    changed++;
                }
                given.Add(name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{name}: {ex.Message}"); // Not recorded as given, so the next start tries again.
            }
        }

        var state = StatePath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        File.WriteAllText(state, JsonSerializer.Serialize(given.Order(StringComparer.Ordinal)));
        return new(changed, errors);
    }

    private static HashSet<string>? ReadState(string root)
    {
        try
        {
            return File.Exists(StatePath(root))
                ? new(JsonSerializer.Deserialize<string[]>(File.ReadAllText(StatePath(root))) ?? [], StringComparer.OrdinalIgnoreCase)
                : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool IsLink(string path) =>
        Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    /// <summary>"samples/invoice-risk" for a file below it, otherwise null.</summary>
    private static string? SampleFolder(string name) =>
        name.Split('/') is ["samples", var folder, _, ..] ? "samples/" + folder : null;

    private static byte[] Read(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static void Write(ZipArchiveEntry entry, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".update-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, Read(entry));
            File.Move(temp, target, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>The git blob ids of the content as it is and with LF line ends: a checkout on Windows may have written CRLF.</summary>
    internal static HashSet<string> BlobIds(byte[] content)
    {
        var lf = new List<byte>(content.Length);
        for (int i = 0; i < content.Length; i++)
            if (content[i] != '\r' || i + 1 == content.Length || content[i + 1] != '\n') lf.Add(content[i]);
        return [BlobId(content), BlobId([.. lf])];
    }

    private static string BlobId(byte[] content) =>
        Convert.ToHexStringLower(SHA1.HashData([.. Encoding.ASCII.GetBytes($"blob {content.Length}\0"), .. content]));
}
