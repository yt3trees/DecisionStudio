using System.Globalization;
using System.Text;
using System.Text.Json;
using Decision.Core.Storage;
using Decision.Core.Work;

namespace Decision.Core.Guard;

/// <summary>One JSON line per checked call, a file per day. Several hook processes may write at once.</summary>
public sealed class GuardLog(Func<string> directory)
{
    public const int KeepDays = 30;

    public void Add(GuardLogEntry entry)
    {
        try
        {
            var dir = directory();
            OwnerOnlyStorage.EnsurePrivateDirectory(dir);
            var path = Path.Combine(dir, entry.Time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");
            var isNew = !File.Exists(path);
            var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, WorkFolder.Json) + "\n");
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    // Nobody else may write while we do, or two processes would write over each other.
                    var streamOptions = new FileStreamOptions
                    {
                        Mode = FileMode.OpenOrCreate,
                        Access = FileAccess.Write,
                        Share = FileShare.Read
                    };
                    if (!OperatingSystem.IsWindows()) streamOptions.UnixCreateMode = OwnerOnlyStorage.OwnerFileMode;
                    using var stream = new FileStream(path, streamOptions);
                    stream.Seek(0, SeekOrigin.End);
                    stream.Write(line);
                    break;
                }
                catch (IOException) when (attempt < 200)
                {
                    Thread.Sleep(Random.Shared.Next(2, 15));
                }
            }

            if (isNew)
            {
                OwnerOnlyStorage.SetPrivateFile(path);
                Prune(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The log must never change the answer.
            Console.Error.WriteLine($"guard log: {ex.Message}");
        }
    }

    private static void Prune(string dir)
    {
        var oldest = DateOnly.FromDateTime(DateTime.Now).AddDays(-KeepDays);
        foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl"))
        {
            if (Day(file) is { } day && day < oldest) File.Delete(file);
        }
    }

    private static DateOnly? Day(string file) =>
        DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    public List<DateOnly> Days()
    {
        var dir = directory();
        return !Directory.Exists(dir) ? []
            : Directory.EnumerateFiles(dir, "*.jsonl").Select(Day).OfType<DateOnly>().OrderDescending().ToList();
    }

    /// <summary>The entries of one day, newest first. A line that was cut off is skipped.</summary>
    public List<GuardLogEntry> Read(DateOnly day)
    {
        var path = Path.Combine(directory(), day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");
        if (!File.Exists(path)) return [];
        var entries = new List<GuardLogEntry>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            try
            {
                if (JsonSerializer.Deserialize<GuardLogEntry>(line, WorkFolder.Json) is { } entry) entries.Add(entry);
            }
            catch (JsonException)
            {
            }
        }

        entries.Reverse();
        return entries;
    }
}
