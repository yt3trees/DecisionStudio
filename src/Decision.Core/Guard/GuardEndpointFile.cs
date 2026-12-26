using System.Diagnostics;
using System.Text.Json;
using Decision.Core.Work;

namespace Decision.Core.Guard;

/// <summary>
/// Tells the hook where the running app listens: guard-endpoint.json beside the settings file,
/// with a password that changes each time the app starts.
/// </summary>
public sealed record GuardEndpoint(string Url, string Token, int Pid)
{
    public const string FileName = "guard-endpoint.json";
    public const string TokenHeader = "X-Guard-Token";

    public static string PathFor(string settingsPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!, FileName);

    public void Write(string settingsPath)
    {
        var path = PathFor(settingsPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, WorkFolder.Json));
        File.Move(temp, path, overwrite: true);
    }

    public static GuardEndpoint? Read(string settingsPath)
    {
        try
        {
            var path = PathFor(settingsPath);
            return File.Exists(path) ? JsonSerializer.Deserialize<GuardEndpoint>(File.ReadAllText(path), WorkFolder.Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A file left by an app that crashed does not count.</summary>
    public bool IsAlive()
    {
        try
        {
            using var process = Process.GetProcessById(Pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Removes the file unless another instance has taken it over since.</summary>
    public void Delete(string settingsPath)
    {
        try
        {
            if (Read(settingsPath)?.Token == Token) File.Delete(PathFor(settingsPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
