using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Decision.Core.Engine;
using Decision.Core.Storage;

namespace Decision.Core.Work;

/// <summary>
/// Keeps the work of one screen beside the run history: history/&lt;area&gt;/&lt;id&gt;/ with one JSON document and the files handed over.
/// The folder may move while the app runs (Settings), so it is asked for each time.
/// </summary>
public sealed partial class WorkFolder(Func<string> directory)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _writing = new();

    public string Directory => directory();

    [GeneratedRegex("^[0-9]{8}-[0-9]{6}-[0-9a-f]{6}$")]
    private static partial Regex IdShape();

    public static string NewId() => $"{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}";

    /// <summary>The folder of one piece of work. An id that did not come from NewId is refused, so it cannot name another place.</summary>
    public string PathOf(string id) =>
        IdShape().IsMatch(id ?? string.Empty) ? Path.Combine(Directory, id!) : throw new ArgumentException($"Unknown id: {id}");

    public IEnumerable<string> Ids() => !System.IO.Directory.Exists(Directory) ? []
        : new DirectoryInfo(Directory).EnumerateDirectories().Select(d => d.Name).Where(n => IdShape().IsMatch(n)).OrderDescending(StringComparer.Ordinal);

    public T? Load<T>(string id, string file = "work.json") where T : class
    {
        var path = Path.Combine(PathOf(id), file);
        lock (_writing)
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
    }

    /// <summary>Written beside the old one and swapped in, so a crash leaves the old document.</summary>
    public void Save<T>(string id, T document, string file = "work.json")
    {
        var folder = PathOf(id);
        lock (_writing)
        {
            System.IO.Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, file);
            StoreFileLock.WriteAllTextAtomic(path, JsonSerializer.Serialize(document, Json));
        }
    }

    /// <summary>Copies files handed over into files/ and returns their paths. Names keep no folder; a repeated name gets a number.</summary>
    public async Task<List<string>> StageAsync(string id, IReadOnlyList<QuickInputFile> files, CancellationToken cancellationToken = default)
    {
        var folder = Path.Combine(PathOf(id), "files");
        System.IO.Directory.CreateDirectory(folder);
        var paths = new List<string>();
        foreach (var file in files)
        {
            var path = PipelineExecutionService.FreePath(folder, PipelineExecutionService.SafeFileName(file.Name));
            await File.WriteAllBytesAsync(path, file.Data ?? [], cancellationToken);
            paths.Add(path);
        }

        return paths;
    }

    public bool Delete(string id)
    {
        var folder = PathOf(id);
        lock (_writing)
        {
            if (!System.IO.Directory.Exists(folder)) return false;
            System.IO.Directory.Delete(folder, recursive: true);
            return true;
        }
    }
}
