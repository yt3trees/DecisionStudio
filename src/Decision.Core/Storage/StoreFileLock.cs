using System.Collections.Concurrent;
using System.Text;

namespace Decision.Core.Storage;

/// <summary>
/// Serializes store mutations across both threads (including separate store instances targeting the same path)
/// and processes using an adjacent <c>.lock</c> file, with short retry on transient I/O conflicts.
/// </summary>
internal static class StoreFileLock
{
    private static readonly ConcurrentDictionary<string, object> InProcessLocks =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private const int LockTimeoutMs = 3000;
    private const int ReadRetryAttempts = 5;
    private const int MoveRetryAttempts = 5;

    public static object GetInProcessLock(string filePath) =>
        InProcessLocks.GetOrAdd(Path.GetFullPath(filePath), static _ => new object());

    public static T WithWriteLock<T>(string filePath, Func<T> action)
    {
        var fullPath = Path.GetFullPath(filePath);
        lock (GetInProcessLock(fullPath))
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var fileLock = AcquireCrossProcessLock(fullPath + ".lock");
            return action();
        }
    }

    public static void WithWriteLock(string filePath, Action action) =>
        WithWriteLock(filePath, () =>
        {
            action();
            return true;
        });

    public static string ReadAllTextWithRetry(string filePath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllText(filePath, Encoding.UTF8);
            }
            catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException && attempt < ReadRetryAttempts - 1)
            {
                Thread.Sleep(20 * (attempt + 1));
            }
        }
    }

    public static void WriteAllTextAtomic(string filePath, string content, bool ownerOnly = false)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        try
        {
            if (ownerOnly && !OperatingSystem.IsWindows())
            {
                const UnixFileMode ownerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var streamOptions = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = ownerReadWrite
                };
                using (var writer = new StreamWriter(tempPath, utf8NoBom, streamOptions))
                {
                    writer.Write(content);
                }
                File.SetUnixFileMode(tempPath, ownerReadWrite);
            }
            else
            {
                File.WriteAllText(tempPath, content, utf8NoBom);
            }
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, filePath, overwrite: true);
                    return;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < MoveRetryAttempts - 1)
                {
                    Thread.Sleep(20 * (attempt + 1));
                }
            }
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }

            throw;
        }
    }

    private static FileStream AcquireCrossProcessLock(string lockPath)
    {
        var deadline = Environment.TickCount64 + LockTimeoutMs;
        var delayMs = 15;
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(delayMs);
                delayMs = Math.Min(delayMs + 10, 50);
            }
        }
    }
}
