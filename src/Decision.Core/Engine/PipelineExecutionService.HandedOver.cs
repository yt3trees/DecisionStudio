using System.IO.Enumeration;
using System.Text;
using System.Text.Json;
using Decision.Core.Models;
using Decision.Core.Storage;

namespace Decision.Core.Engine;

/// <summary>Running a saved pipeline for an agent (MCP) on files or text handed over once, or as a trial of a few records.</summary>
public sealed partial class PipelineExecutionService
{
    public const int TrialRecords = 3;
    private const int HandedOverMaxFiles = 200;
    private const long HandedOverMaxBytes = 20L * 1024 * 1024;

    /// <summary>
    /// Reads the files (or the saved input when there are none) and runs the saved pipeline on the records, the way the Use side does:
    /// only the reading step sees the handed-over folder, so history, versions and reviews keep the definition as saved.
    /// request.Trial judges up to <see cref="TrialRecords"/> records spread over the input and leaves out the steps after the judgement.
    /// </summary>
    public async Task<PipelineRunResult> ExecuteHandedOverAsync(
        PipelineRunRequest request, IReadOnlyList<QuickInputFile>? files, CancellationToken cancellationToken = default)
    {
        var doc = _pipelineStore.GetPipeline(request.PipelineKey ?? string.Empty)
            ?? throw new FileNotFoundException($"Pipeline not found: {request.PipelineKey}");
        var reading = PipelineStore.CloneDefinition(doc.Pipeline);
        reading.Input ??= new PipelineInputConfig();
        var oneOff = files is { Count: > 0 };
        if (oneOff)
        {
            var patterns = HandedOverPatterns(reading);
            var folder = await StageQuickInputAsync(doc.Pipeline, files!, cancellationToken);
            reading.Input.SourceType = "folder";
            reading.Input.FolderPath = folder;
            reading.Input.FilePaths = [];
            reading.Input.SearchPattern = string.Join(';', patterns);
            // The files were chosen by name: the filters that narrow the usual folder do not apply.
            reading.Input.ExcludePattern = null;
            reading.Input.IncludeSubdirectories = false;
            reading.Input.MinSizeBytes = null;
            reading.Input.ModifiedWithinHours = null;
            reading.Input.ContentContains = null;
        }

        // With an LLM in the reading step, reading everything to pick a few records would cost quota.
        if (request.Trial && reading.Preprocess?.Llm is { Enabled: true }) reading.Input.MaxRecords = TrialRecords;

        var mode = string.Equals(request.Mode, "live", StringComparison.OrdinalIgnoreCase) ? "live" : "mock";
        var pre = await PreprocessAsync(reading, null, cancellationToken, mode, doc.PipelineKey);
        if (!pre.Success || pre.Records.Count == 0)
        {
            return new PipelineRunResult
            {
                PipelineKey = doc.PipelineKey,
                PipelineName = doc.Pipeline.Name,
                Mode = mode,
                DryRun = request.DryRun,
                OneOff = oneOff,
                FilteredOutCount = pre.FilteredOutCount,
                SkippedCount = pre.SkippedCount,
                DurationMs = pre.DurationMs,
                OcrWarning = pre.OcrWarning,
                Logs = pre.Logs,
                ErrorMessage = pre.Success ? "No records were read from the input." : pre.ErrorMessage ?? "Reading the input failed."
            };
        }

        if (oneOff)
        {
            // Steps that open the file have to find the copy, not a file of that name in the usual folder.
            foreach (var record in pre.Records.Where(r => !r.Fields.ContainsKey("path")))
            {
                var copy = Path.Combine(reading.Input.FolderPath!, SafeFileName(record.Source));
                if (File.Exists(copy)) record.Fields["path"] = copy;
            }
        }

        request.PipelineKey = doc.PipelineKey;
        request.OneOff = oneOff;
        request.PreloadedRecords = request.Trial ? Spread(pre.Records, TrialRecords) : pre.Records;
        if (request.Trial) request.AutoRunPostActions = false;
        var result = await ExecutePipelineAsync(request, cancellationToken);
        result.FilteredOutCount = pre.FilteredOutCount;
        result.SkippedCount = pre.SkippedCount;
        result.OcrWarning ??= pre.OcrWarning;
        result.Logs.InsertRange(0, pre.Logs);
        return result;
    }

    /// <summary>Loads files named by absolute path; a folder stands for the files directly in it that the pipeline reads.</summary>
    public static async Task<List<QuickInputFile>> LoadHandedOverFilesAsync(
        PipelineDefinition pipeline, IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        var patterns = HandedOverPatterns(pipeline);
        var found = new List<string>();
        foreach (var raw in paths)
        {
            var path = (raw ?? string.Empty).Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path)) throw new ArgumentException($"Give an absolute path: '{path}'.");
            if (Directory.Exists(path))
            {
                var inside = Directory.EnumerateFiles(path)
                    .Where(f => !MacMetadataFiles.IsMacMetadataFile(Path.GetFileName(f)) && Fits(patterns, Path.GetFileName(f)))
                    .Order(StringComparer.OrdinalIgnoreCase).Take(HandedOverMaxFiles + 1).ToList();
                if (inside.Count == 0) throw new ArgumentException($"No file directly in '{path}' matches what this pipeline reads ({string.Join(';', patterns)}).");
                found.AddRange(inside);
            }
            else if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {path}");
            else if (!Fits(patterns, Path.GetFileName(path)))
                throw new ArgumentException($"This pipeline reads {string.Join(';', patterns)}, so it cannot read '{Path.GetFileName(path)}'.");
            else found.Add(path);
        }

        found = found.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (found.Count > HandedOverMaxFiles) throw new ArgumentException($"Hand over at most {HandedOverMaxFiles} files at once.");
        if (found.Sum(f => new FileInfo(f).Length) > HandedOverMaxBytes)
            throw new ArgumentException($"The files are larger than {HandedOverMaxBytes / 1024 / 1024} MB in total.");

        var files = new List<QuickInputFile>(found.Count);
        foreach (var file in found)
        {
            files.Add(new QuickInputFile { Name = Path.GetFileName(file), Data = await File.ReadAllBytesAsync(file, cancellationToken) });
        }
        return files;
    }

    /// <summary>Text as a file this pipeline reads. Without a name, JSON becomes .json where the pipeline reads that, other text .txt.</summary>
    public static QuickInputFile HandedOverText(PipelineDefinition pipeline, string text, string? name = null)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("The text is empty.");
        var data = Encoding.UTF8.GetBytes(text);
        if (data.Length > HandedOverMaxBytes) throw new ArgumentException($"The text is larger than {HandedOverMaxBytes / 1024 / 1024} MB.");
        var patterns = HandedOverPatterns(pipeline);
        if (!string.IsNullOrWhiteSpace(name))
        {
            var given = SafeFileName(name.Trim());
            if (!Fits(patterns, given)) throw new ArgumentException($"This pipeline reads {string.Join(';', patterns)}, so the text cannot be named '{given}'.");
            return new QuickInputFile { Name = given, Data = data };
        }

        string[] extensions = IsJson(text) ? [".json", ".txt", ".md", ".log", ".csv"] : [".txt", ".md", ".log", ".csv", ".json"];
        var fitting = extensions
            .SelectMany(ext => patterns.Where(p => p.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Replace("*", "input").Replace('?', '1')).Prepend("input" + ext))
            .FirstOrDefault(n => Fits(patterns, n))
            ?? throw new ArgumentException($"This pipeline reads {string.Join(';', patterns)}, not text. Hand over files instead.");
        return new QuickInputFile { Name = fitting, Data = data };
    }

    private static List<string> HandedOverPatterns(PipelineDefinition pipeline)
    {
        var source = (pipeline.Input?.SourceType ?? "folder").Trim().ToLowerInvariant();
        if (source is not ("folder" or "files" or ""))
            throw new ArgumentException($"This pipeline reads from '{source}', not from files, so files or text cannot be handed over. Run it on its saved input.");
        var patterns = source == "files" ? [] : (pipeline.Input?.SearchPattern ?? string.Empty)
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (patterns.Count > 0) return patterns;
        // The staged files are read as a folder, which takes workbooks only by name.
        return pipeline.Input?.ExpandStructuredFiles == false ? ["*", "*.xlsx", "*.xlsm"] : ["*"];
    }

    private static bool Fits(List<string> patterns, string name)
    {
        var normName = name.Normalize(NormalizationForm.FormC);
        return patterns.Any(p => p == "*.*" || FileSystemName.MatchesSimpleExpression(p.Normalize(NormalizationForm.FormC), normName, ignoreCase: true));
    }

    private static bool IsJson(string text)
    {
        if (text.TrimStart() is not ['{' or '[', ..]) return false;
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>First, last and evenly between, so a trial does not only see the start of the input.</summary>
    private static List<T> Spread<T>(List<T> all, int count) =>
        all.Count <= count ? all : Enumerable.Range(0, count).Select(i => all[(int)Math.Round(i * (all.Count - 1) / (double)(count - 1))]).ToList();
}
