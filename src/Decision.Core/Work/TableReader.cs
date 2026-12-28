using Decision.Core.Chat;
using Decision.Core.Connectors;
using Decision.Core.Engine;

namespace Decision.Core.Work;

/// <summary>Rows a person handed over: the rows of a list, or one row per document.</summary>
public sealed class TableData
{
    /// <summary>"table" (each row is a row of the list) or "documents" (each row is a file: fileName, content).</summary>
    public string Kind { get; init; } = "table";
    public string Name { get; init; } = string.Empty;
    public List<string> Columns { get; init; } = [];
    public List<Dictionary<string, object?>> Rows { get; init; } = [];
    /// <summary>More rows were there than maxRows; Rows holds the first ones.</summary>
    public bool Truncated { get; init; }
    /// <summary>Files that could not be read: name and a code (scanned, locked, unreadable, unsupported, empty).</summary>
    public List<(string File, string Code)> Problems { get; init; } = [];
    /// <summary>Sheets of the workbook, when there is a choice.</summary>
    public List<string> Sheets { get; init; } = [];
    public string? Sheet { get; init; }
    /// <summary>A workbook read as a list whose cells look like a document's.</summary>
    public bool LooksLikeDocument { get; init; }
    /// <summary>An OCR note about how images and scanned pages were read (e.g. ocr_no_japanese_pack).</summary>
    public string? WarningCode { get; init; }
}

/// <summary>
/// Reads lists (.xlsx, .xlsm, .csv, .tsv, .json arrays) and documents (text, Word, PDF) into one shape.
/// One list gives its rows. Several files, or anything that is not a list, give one row per file. A workbook can be
/// either: alone it is a list unless asDocuments, among several files it is a document.
/// </summary>
public static class TableReader
{
    public const string FileNameColumn = "fileName";
    public const string ContentColumn = "content";
    private const long MaxFileBytes = 50L * 1024 * 1024;

    private static readonly string[] Lists = [".csv", ".tsv"];
    private static readonly string[] Texts = [".txt", ".md", ".log", ".json", ".xml", ".html", ".htm", ".eml", ".yml", ".yaml"];

    public static bool CanRead(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return DocumentText.IsWorkbook(ext) || Lists.Contains(ext) || Texts.Contains(ext) || DocumentText.CanReadDocumentOrImage(ext);
    }

    public static TableData Read(IReadOnlyList<string> paths, string? sheet, int? headerRow, int maxRows, CancellationToken cancellationToken = default, bool asDocuments = false)
    {
        if (paths is not { Count: > 0 }) throw new ArgumentException("No files were given.");
        foreach (var path in paths)
        {
            if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException($"{Path.GetFileName(path)} is larger than 50 MB.");
        }

        if (paths.Count == 1 && !asDocuments && ReadList(paths[0], sheet, headerRow, maxRows) is { } list) return list;

        var rows = new List<Dictionary<string, object?>>();
        var problems = new List<(string, string)>();
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rows.Count >= maxRows) break;
            var name = Path.GetFileName(path);
            var ext = Path.GetExtension(path).ToLowerInvariant();
            string text;
            if (DocumentText.CanRead(ext) || DocumentText.IsWorkbook(ext))
            {
                var read = DocumentText.Read(path, cancellationToken);
                if (read.Problem is not null) { problems.Add((name, read.Problem)); continue; }
                text = read.Text;
            }
            else if (Texts.Contains(ext) || Lists.Contains(ext))
            {
                text = TextFileCodec.Decode(File.ReadAllBytes(path)).Text;
            }
            else
            {
                problems.Add((name, "unsupported"));
                continue;
            }

            if (string.IsNullOrWhiteSpace(text)) { problems.Add((name, "empty")); continue; }
            rows.Add(new(StringComparer.OrdinalIgnoreCase) { [FileNameColumn] = name, [ContentColumn] = text });
        }

        return new TableData
        {
            Kind = "documents",
            Name = paths.Count == 1 ? Path.GetFileName(paths[0]) : $"{Path.GetFileName(paths[0])} +{paths.Count - 1}",
            Columns = [FileNameColumn, ContentColumn],
            Rows = rows,
            Truncated = rows.Count + problems.Count < paths.Count,
            Problems = problems
        };
    }

    /// <summary>
    /// Reads lists and documents like <see cref="Read"/>, but reads Word, PDF, Excel-as-document and image files
    /// with <see cref="DocumentText.ReadAsync"/> so scanned pages and images can be OCR'd. Files are read in parallel
    /// (max 4 for local OCR, 2 for AI) and the rows keep the order of <paramref name="paths"/>.
    /// </summary>
    public static async Task<TableData> ReadAsync(IReadOnlyList<string> paths, string? sheet, int? headerRow, int maxRows,
        DocumentReadOptions? readOptions = null, CancellationToken cancellationToken = default, bool asDocuments = false)
    {
        if (paths is not { Count: > 0 }) throw new ArgumentException("No files were given.");
        foreach (var path in paths)
        {
            if (new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException($"{Path.GetFileName(path)} is larger than 50 MB.");
        }

        if (paths.Count == 1 && !asDocuments && ReadList(paths[0], sheet, headerRow, maxRows) is { } list) return list;

        var options = readOptions ?? new DocumentReadOptions();
        var concurrency = options.ImageMode == ImageReadMode.Ai ? 2 : 4;
        var reads = new (string Text, string? Problem, string? WarningCode)[paths.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, paths.Count),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                var path = paths[i];
                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (DocumentText.CanReadDocumentOrImage(ext) || DocumentText.IsWorkbook(ext))
                {
                    var read = await DocumentText.ReadAsync(path, options, token);
                    if (read.Problem is not null) reads[i] = (string.Empty, read.Problem, read.WarningCode);
                    else if (string.IsNullOrWhiteSpace(read.Text)) reads[i] = (string.Empty, "empty", read.WarningCode);
                    else reads[i] = (read.Text, null, read.WarningCode);
                }
                else if (Texts.Contains(ext) || Lists.Contains(ext))
                {
                    var text = TextFileCodec.Decode(await File.ReadAllBytesAsync(path, token)).Text;
                    reads[i] = string.IsNullOrWhiteSpace(text) ? (string.Empty, "empty", null) : (text, null, null);
                }
                else
                {
                    reads[i] = (string.Empty, "unsupported", null);
                }
            });

        var warningCode = reads.Select(r => r.WarningCode).FirstOrDefault(w => w is not null);
        var rows = new List<Dictionary<string, object?>>();
        var problems = new List<(string, string)>();
        for (var i = 0; i < paths.Count; i++)
        {
            if (rows.Count >= maxRows) break;
            var name = Path.GetFileName(paths[i]);
            var result = reads[i];
            if (result.Problem is not null) { problems.Add((name, result.Problem)); continue; }
            rows.Add(new(StringComparer.OrdinalIgnoreCase) { [FileNameColumn] = name, [ContentColumn] = result.Text });
        }

        return new TableData
        {
            Kind = "documents",
            Name = paths.Count == 1 ? Path.GetFileName(paths[0]) : $"{Path.GetFileName(paths[0])} +{paths.Count - 1}",
            Columns = [FileNameColumn, ContentColumn],
            Rows = rows,
            Truncated = rows.Count + problems.Count < paths.Count,
            Problems = problems,
            WarningCode = warningCode
        };
    }

    /// <summary>Null when the file is not a list, so it is read as a document.</summary>
    private static TableData? ReadList(string path, string? sheet, int? headerRow, int maxRows)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        List<Dictionary<string, object?>> rows;
        List<string> sheets = [];
        string? usedSheet = null;
        var free = false;
        if (DocumentText.IsWorkbook(ext))
        {
            var overview = ExcelWorkbook.Describe(path, sheet, headerRow ?? 0); // 0: find the headings.
            sheets = overview.Sheets;
            usedSheet = overview.Sheet;
            free = overview.LaidOutFreely;
            rows = ExcelWorkbook.ReadRows(path, usedSheet, overview.HeaderRow, maxRows);
            foreach (var row in rows)
            {
                foreach (var key in new[] { "_row", "_rowHash" }) row.Remove(key);
                // ReadRows adds "source" only when the sheet has no such column of its own.
                if (row.TryGetValue("source", out var s) && s is string text && text.StartsWith(Path.GetFileName(path) + "#", StringComparison.Ordinal)) row.Remove("source");
            }
        }
        else if (Lists.Contains(ext))
        {
            var text = TextFileCodec.Decode(File.ReadAllBytes(path)).Text;
            rows = SimpleCsvParser.ParseToRecords(text, delimiter: ext == ".tsv" ? '\t' : ',');
        }
        else if (ext == ".json")
        {
            var text = TextFileCodec.Decode(File.ReadAllBytes(path)).Text;
            if (!text.TrimStart().StartsWith('[')) return null;
            try { rows = ScriptExecutionService.ParseRecordsFromJson(text); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { return null; }
        }
        else
        {
            return null;
        }

        rows.RemoveAll(r => r.Values.All(v => string.IsNullOrWhiteSpace(RecordTemplateRenderer.FormatValue(v))));
        var columns = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in rows.SelectMany(r => r.Keys)) if (seen.Add(key)) columns.Add(key);
        return new TableData
        {
            Name = Path.GetFileName(path),
            Columns = columns,
            Rows = rows.Take(maxRows).ToList(),
            Truncated = rows.Count > maxRows,
            Sheets = sheets,
            Sheet = usedSheet,
            LooksLikeDocument = free
        };
    }
}
