using System.Text;

namespace Decision.Core.Storage;

/// <summary>
/// Applies owner-only POSIX permissions (0700 for directories, 0600 for files) on macOS and Linux.
/// No-op on Windows; safely ignores chmod failures on filesystems that do not support POSIX modes (e.g. exFAT/SMB).
/// </summary>
public static class OwnerOnlyStorage
{
    public const UnixFileMode OwnerDirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    public const UnixFileMode OwnerFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void EnsurePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        SetPrivateDirectory(path);
    }

    public static void SetPrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, OwnerDirMode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException)
        {
            // Best-effort on filesystems that do not support POSIX mode bits.
        }
    }

    public static void SetPrivateFile(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, OwnerFileMode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException)
        {
            // Best-effort on filesystems that do not support POSIX mode bits.
        }
    }

    public static void AppendAllTextPrivate(string path, string content, Encoding encoding)
    {
        if (OperatingSystem.IsWindows())
        {
            File.AppendAllText(path, content, encoding);
            return;
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.Append,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            UnixCreateMode = OwnerFileMode
        };
        using (var writer = new StreamWriter(path, encoding, options))
        {
            writer.Write(content);
        }
        SetPrivateFile(path);
    }

    public static FileStream CreatePrivateFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return File.Create(path);
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = OwnerFileMode
        };
        var stream = new FileStream(path, options);
        SetPrivateFile(path);
        return stream;
    }
}
