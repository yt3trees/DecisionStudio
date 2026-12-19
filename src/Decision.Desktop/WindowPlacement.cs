using System.Text.Json;

namespace Decision.Desktop;

internal sealed class WindowPlacement
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; }
    public double Zoom { get; set; } = 1.0;

    // Port of the embedded web server. Reusing it keeps the page origin stable, so the WebView's
    // localStorage (theme, sidebar, guided tour seen, ...) survives a restart.
    public int Port { get; set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DecisionStudio",
        "window.json");

    public static WindowPlacement? Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(FilePath))
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Window placement is a convenience; ignore persistence failures.
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public Rectangle Bounds => new(X, Y, Width, Height);

    public bool IsVisibleOnAnyScreen()
    {
        if (Width < 200 || Height < 150)
        {
            return false;
        }

        var titleBar = new Rectangle(X + 40, Y, Math.Max(80, Width - 80), 40);
        return Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(titleBar));
    }
}