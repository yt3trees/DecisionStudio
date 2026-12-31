using System.Runtime.InteropServices;

namespace Decision.Core.Storage;

/// <summary>
/// Marks caches, temporary inputs, runtime endpoint files, and lock files as excluded from macOS Time Machine backups
/// via the standard <c>com.apple.metadata:com_apple_backup_excludeItem</c> extended attribute. No-op on other OSes.
/// </summary>
public static partial class MacBackupExclusion
{
    private const string AttributeName = "com.apple.metadata:com_apple_backup_excludeItem";

    // Binary plist encoding of string "com.apple.backupd" (verified via Python plistlib.FMT_BINARY).
    private static readonly byte[] ExcludePlistValue =
    [
        0x62, 0x70, 0x6c, 0x69, 0x73, 0x74, 0x30, 0x30,
        0x5f, 0x10, 0x11, 0x63, 0x6f, 0x6d, 0x2e, 0x61,
        0x70, 0x70, 0x6c, 0x65, 0x2e, 0x62, 0x61, 0x63,
        0x6b, 0x75, 0x70, 0x64, 0x08, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x01, 0x01, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x1c
    ];

    public static void ExcludeFromBackup(string? path)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(path)) return;
        try
        {
            _ = SetXattrMacOS(path, AttributeName, ExcludePlistValue, (nuint)ExcludePlistValue.Length, 0, 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Best-effort: never fail app operations if backup exclusion cannot be applied.
        }
    }

    // macOS libc signature: int setxattr(const char *path, const char *name, const void *value, size_t size, u_int32_t position, int options)
    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetXattrMacOS(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] value,
        nuint size,
        uint position,
        int options);
}
