using System.Text.Json.Serialization;
using Decision.Core.Models;
using Decision.Core.Portable;
using Decision.Core.Storage;

namespace Decision.Core.Engine;

/// <summary>A file handed over for one check. The bytes travel as they are, so files that are not UTF-8 survive.</summary>
public sealed class QuickInputFile
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("data")]
    public byte[] Data { get; set; } = [];
}

/// <summary>Checking files the user hands over, instead of what the pipeline is set to read.</summary>
public sealed partial class PipelineExecutionService
{
    private const long QuickSiblingMaxBytes = 20L * 1024 * 1024;

    /// <summary>
    /// Puts the files in a folder of their own and returns it, so the pipeline reads them exactly like its usual folder.
    /// Scripts often look beside the input folder (a vendor master, say) and write their output there: the files they
    /// name are copied along, and what they write stays apart from the results of the usual input.
    /// The folder is kept, because steps that wait for approval still need the files later.
    /// </summary>
    public async Task<string> StageQuickInputAsync(PipelineDefinition pipeline, IReadOnlyList<QuickInputFile> files, CancellationToken cancellationToken = default)
    {
        if (files is not { Count: > 0 }) throw new ArgumentException("No files were given.");

        var root = Path.Combine(
            DefinitionVersionStore.SiblingOfRuns(_runStore.RootDirectory, "quick-input"),
            $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}");
        var folder = Path.Combine(root, "input");
        Directory.CreateDirectory(folder);

        foreach (var file in files)
        {
            await File.WriteAllBytesAsync(FreePath(folder, SafeFileName(file.Name)), file.Data ?? [], cancellationToken);
        }

        CopyReferencedSiblings(pipeline, root);
        return folder;
    }

    private static string SafeFileName(string? name)
    {
        // Path.GetFileName keeps a client from naming a place outside the folder.
        var clean = Path.GetFileName((name ?? string.Empty).Replace('\\', '/'));
        clean = string.Concat(clean.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).TrimEnd('.', ' ');
        return clean.Length == 0 ? "input.txt" : clean;
    }

    private static string FreePath(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        for (var n = 2; File.Exists(path); n++)
        {
            path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
        }

        return path;
    }

    private static void CopyReferencedSiblings(PipelineDefinition pipeline, string root)
    {
        if (string.IsNullOrWhiteSpace(pipeline.Input?.FolderPath)) return;
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(NormalizeFolderPath(pipeline.Input.FolderPath)));
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;

        var scripts = PortablePipelineWalker.AllActions(pipeline)
            .Select(a => ResolveScriptText(a.Script, a.ScriptFile))
            .Append(ResolveScriptText(pipeline.Preprocess?.Script, pipeline.Preprocess?.ScriptFile))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
        if (scripts.Count == 0) return;

        foreach (var file in Directory.EnumerateFiles(parent))
        {
            var name = Path.GetFileName(file);
            if (name.Length < 5 || !scripts.Any(s => PipelinePortableExporter.ReferencesFileName(s!, name))) continue;
            if (new FileInfo(file).Length > QuickSiblingMaxBytes)
            {
                throw new IOException($"{name} is too large to copy for this check.");
            }

            File.Copy(file, Path.Combine(root, name));
        }
    }
}
