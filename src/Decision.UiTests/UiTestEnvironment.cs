using Xunit;

namespace Decision.UiTests;

/// <summary>Locates the repository and the browser the UI tests drive.</summary>
internal static class UiTestEnvironment
{
    private static readonly Lazy<string> RepoRootLazy = new(FindRepoRoot);

    public static string RepoRoot => RepoRootLazy.Value;

    public static string WebRoot => Path.Combine(RepoRoot, "src", "Decision.Web", "wwwroot");

    /// <summary>Why the UI tests cannot run here, or null when they can.</summary>
    public static string? SkipReason { get; } = DetectSkipReason();

    /// <summary>Set DECISION_UI_HEADED=1 to watch the browser.</summary>
    public static bool Headed => Environment.GetEnvironmentVariable("DECISION_UI_HEADED") == "1";

    /// <summary>Playwright channel: msedge by default, override with DECISION_UI_CHANNEL (chrome, chromium, ...).</summary>
    public static string Channel => Environment.GetEnvironmentVariable("DECISION_UI_CHANNEL") is { Length: > 0 } c ? c : "msedge";

    private static string? DetectSkipReason()
    {
        if (Environment.GetEnvironmentVariable("DECISION_SKIP_UI_TESTS") == "1")
        {
            return "DECISION_SKIP_UI_TESTS=1";
        }

        if (Environment.GetEnvironmentVariable("DECISION_UI_CHANNEL") is { Length: > 0 })
        {
            return null;
        }

        string[] edgePaths = OperatingSystem.IsWindows()
            ? [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe")
            ]
            : OperatingSystem.IsMacOS()
                ? ["/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"]
                : ["/opt/microsoft/msedge/msedge", "/usr/bin/microsoft-edge"];
        return edgePaths.Any(File.Exists)
            ? null
            : "Microsoft Edge was not found. Install it or set DECISION_UI_CHANNEL (e.g. chromium after 'playwright install chromium').";
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DecisionStudio.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("DecisionStudio.slnx was not found above " + AppContext.BaseDirectory);
    }
}

/// <summary>A browser test: skipped when no browser is available.</summary>
public sealed class UiFactAttribute : FactAttribute
{
    public UiFactAttribute()
    {
        if (UiTestEnvironment.SkipReason is { } reason)
        {
            Skip = reason;
        }
    }
}
