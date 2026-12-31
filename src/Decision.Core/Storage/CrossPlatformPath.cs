namespace Decision.Core.Storage;

/// <summary>
/// Cross-platform path helpers so Windows-authored pipeline definitions behave predictably on macOS/Linux.
/// </summary>
public static class CrossPlatformPath
{
    public static bool IsWindowsDrivePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';

    public static bool IsWindowsUncPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>
    /// True when running on macOS/Linux and the path uses a Windows drive letter or UNC prefix.
    /// Callers must avoid passing such paths to <see cref="Path.GetFullPath(string)"/> on non-Windows,
    /// because the runtime would treat them as relative and prepend the current directory.
    /// </summary>
    public static bool IsForeignWindowsRooted(string path) =>
        !OperatingSystem.IsWindows() && (IsWindowsDrivePath(path) || IsWindowsUncPath(path));

    public static bool IsAnyRootedPath(string path) =>
        Path.IsPathRooted(path) || IsWindowsDrivePath(path) || IsWindowsUncPath(path);

    public static string NormalizeSeparatorsForOs(string path) =>
        OperatingSystem.IsWindows() ? path : path.Replace('\\', '/');

    /// <summary>
    /// Resolves <paramref name="path"/> against <paramref name="baseDirectory"/> when relative.
    /// On non-Windows, relative backslashes are normalized to '/' and Windows drive/UNC paths are returned unchanged.
    /// </summary>
    public static string ResolvePath(string path, string? baseDirectory, bool fallbackToCurrentIfMissing = false)
    {
        var trimmed = path.Trim().Trim('"');
        if (trimmed.Length == 0) return string.Empty;

        if (IsAnyRootedPath(trimmed))
        {
            return IsForeignWindowsRooted(trimmed) ? trimmed : Path.GetFullPath(trimmed);
        }

        var relative = NormalizeSeparatorsForOs(trimmed);
        var fromCurrent = Path.GetFullPath(relative);
        if (string.IsNullOrWhiteSpace(baseDirectory)) return fromCurrent;

        var fromBase = Path.GetFullPath(Path.Combine(baseDirectory, relative));
        return fallbackToCurrentIfMissing && !Path.Exists(fromBase) && Path.Exists(fromCurrent)
            ? fromCurrent
            : fromBase;
    }
}
