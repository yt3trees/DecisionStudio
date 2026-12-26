using Decision.Core.Models;
using Decision.Core.Work;

namespace Decision.Core.Engine;

/// <summary>Word and PDF files as pipeline input.</summary>
public sealed partial class PipelineExecutionService
{
    /// <summary>The document's text, or null with the reason in the log.</summary>
    private static DocumentTextResult? ReadInputDocument(string path, string shown, List<PipelineLogEntry> logs, CancellationToken cancellationToken)
    {
        var read = DocumentText.Read(path, cancellationToken);
        var problem = read.Problem switch
        {
            "scanned" => "no text inside (a scanned image?)",
            "locked" => "password-protected",
            not null => "could not be read (damaged?)",
            _ => string.IsNullOrWhiteSpace(read.Text) ? "empty" : null
        };
        if (problem is not null)
        {
            logs.Add(Log("warn", "input", $"Skipped document: {shown}: {problem}"));
            return null;
        }

        if (read.Truncated) logs.Add(Log("warn", "input", $"Too long, only the beginning was read: {shown}"));
        return read;
    }

    private static void AddDocumentRecord(List<Dictionary<string, object?>> target, string relativePath, string fileName, long sizeBytes, DocumentTextResult read)
    {
        AppendTextContentRecords(target, relativePath, fileName, Path.GetExtension(fileName), sizeBytes, read.Text, expandStructured: false);
        if (read.Pages is { } pages) target[^1]["pages"] = pages;
    }

    /// <summary>
    /// Word and PDF files in an input file list picked in the browser arrive as bytes; records and scripts need their text.
    /// Those without readable text are left out and counted.
    /// </summary>
    private static async Task<(List<(PipelineInlineFile File, DocumentTextResult? Document)> Files, int Skipped)> ReadInlineDocumentsAsync(
        IReadOnlyList<PipelineInlineFile> files, List<PipelineLogEntry> logs, CancellationToken cancellationToken)
    {
        var result = new List<(PipelineInlineFile, DocumentTextResult?)>();
        var skipped = 0;
        foreach (var file in files)
        {
            var extension = Path.GetExtension(file.Name);
            if (!DocumentText.CanRead(extension))
            {
                result.Add((file, null));
                continue;
            }

            DocumentTextResult? read;
            if (file.Data is null)
            {
                // A caller that hands over text only: a Word or PDF file does not survive that.
                logs.Add(Log("warn", "input", $"Skipped document: {file.Name}: only its text was handed over. Add its path to the file list instead."));
                skipped++;
                continue;
            }

            var temp = Path.Combine(Path.GetTempPath(), "decision-doc-" + Guid.NewGuid().ToString("N") + extension);
            try
            {
                await File.WriteAllBytesAsync(temp, file.Data, cancellationToken);
                read = ReadInputDocument(temp, file.Name, logs, cancellationToken);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }

            if (read is null) skipped++;
            else result.Add((file, read));
        }

        return (result, skipped);
    }
}
