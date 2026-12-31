namespace Decision.Core.Engine;

/// <summary>
/// macOS filesystem metadata and iCloud placeholder handling shared across folder batching, pipelines, and connectors.
/// </summary>
public static class MacMetadataFiles
{
    public const string DefaultExcludePattern = "*.bak;*.tmp;node_modules;bin;obj;.git;.DS_Store;._*;*.icloud";

    public static readonly string[] DefaultExcludeTokens = [".DS_Store", "._*", "*.icloud"];

    public static bool IsICloudPlaceholder(string fileName) =>
        !string.IsNullOrEmpty(fileName) && fileName.EndsWith(".icloud", StringComparison.OrdinalIgnoreCase);

    public static bool IsMacMetadataFile(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        return string.Equals(fileName, ".DS_Store", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("._", StringComparison.Ordinal)
            || IsICloudPlaceholder(fileName);
    }

    public static string[] MergeWithDefaults(string? excludePattern)
    {
        var tokens = (excludePattern ?? string.Empty)
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        foreach (var def in DefaultExcludeTokens)
        {
            if (!tokens.Any(t => string.Equals(t, def, StringComparison.OrdinalIgnoreCase)))
            {
                tokens.Add(def);
            }
        }
        return [.. tokens];
    }

    public static string FormatICloudWarning(IReadOnlyCollection<string> placeholders)
    {
        var sample = string.Join(", ", placeholders.Take(3));
        var more = placeholders.Count > 3 ? $" (+{placeholders.Count - 3} more)" : string.Empty;
        return $"Skipped {placeholders.Count} undownloaded iCloud placeholder file(s): {sample}{more}. Download them in Finder before running.";
    }
}
