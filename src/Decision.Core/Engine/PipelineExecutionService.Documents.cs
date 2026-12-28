using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;

namespace Decision.Core.Engine;

/// <summary>Word, PDF, image and Excel files as pipeline input, one record each.</summary>
public sealed partial class PipelineExecutionService
{
    /// <summary>A workbook is a document only when the pipeline does not expand files into rows.</summary>
    private static bool IsDocument(string? extension, PipelineInputConfig input) =>
        DocumentText.CanReadDocumentOrImage(extension) || (!input.ExpandStructuredFiles && DocumentText.IsWorkbook(extension));

    private DocumentReadOptions BuildDocumentReadOptions(PipelineInputConfig input) => new()
    {
        ImageMode = ImageReadModes.Parse(input.ImageReadMode),
        AiEngine = input.ImageAiEngine,
        AiModel = input.ImageAiModel,
        MaxImagePages = input.MaxImagePages is > 0 ? Math.Clamp(input.MaxImagePages.Value, 1, 500) : 50,
        CacheDirectory = DefinitionVersionStore.SiblingOfRuns(_runStore.RootDirectory, "ocr-cache"),
        AiRunner = _aiRunner
    };

    /// <summary>The document's text, or null with the reason in the log.</summary>
    private async Task<DocumentTextResult?> ReadInputDocumentAsync(
        string path, string shown, PipelineInputConfig input, List<PipelineLogEntry> logs,
        CancellationToken cancellationToken, OcrWarningHolder? ocrWarning = null)
    {
        var read = await DocumentText.ReadAsync(path, BuildDocumentReadOptions(input), cancellationToken);
        if (read.WarningCode is not null) ocrWarning?.Capture(read.WarningCode, logs);
        var problem = read.Problem switch
        {
            "scanned" => "no text inside (a scanned image?)",
            "locked" => "password-protected",
            "image_disabled" => "an image, and image reading is off (image_disabled)",
            "ocr_unavailable" => "OCR is not available on this PC (ocr_unavailable)",
            "ocr_failed" => "OCR could not read the image (ocr_failed)",
            "ai_unavailable" => "AI image reading is not available (ai_unavailable)",
            "ai_failed" => "AI could not read the image (ai_failed)",
            not null => "could not be read (damaged?)",
            _ => string.IsNullOrWhiteSpace(read.Text) ? "empty" : null
        };
        if (problem is not null)
        {
            lock (logs) logs.Add(Log("warn", "input", $"Skipped document: {shown}: {problem}"));
            return null;
        }

        if (read.Truncated) lock (logs) logs.Add(Log("warn", "input", $"Too long, only the beginning was read: {shown}"));
        return read;
    }

    private static void AddDocumentRecord(List<Dictionary<string, object?>> target, string relativePath, string fileName, long sizeBytes, DocumentTextResult read)
    {
        AppendTextContentRecords(target, relativePath, fileName, Path.GetExtension(fileName), sizeBytes, read.Text, expandStructured: false);
        if (read.Pages is { } pages) target[^1]["pages"] = pages;
    }

    /// <summary>
    /// Word, PDF, image and Excel files in an input file list picked in the browser arrive as bytes; records and scripts need their text.
    /// Those without readable text are left out and counted.
    /// </summary>
    private async Task<(List<(PipelineInlineFile File, DocumentTextResult? Document)> Files, int Skipped)> ReadInlineDocumentsAsync(
        IReadOnlyList<PipelineInlineFile> files, PipelineInputConfig input, List<PipelineLogEntry> logs,
        OcrWarningHolder ocrWarning, CancellationToken cancellationToken)
    {
        var result = new List<(PipelineInlineFile, DocumentTextResult?)>();
        var skipped = 0;
        foreach (var file in files)
        {
            var extension = Path.GetExtension(file.Name);
            if (!IsDocument(extension, input))
            {
                result.Add((file, null));
                continue;
            }

            DocumentTextResult? read;
            if (file.Data is null)
            {
                // A caller that hands over text only: such a file does not survive that.
                logs.Add(Log("warn", "input", $"Skipped document: {file.Name}: only its text was handed over. Add its path to the file list instead."));
                skipped++;
                continue;
            }

            var temp = Path.Combine(Path.GetTempPath(), "decision-doc-" + Guid.NewGuid().ToString("N") + extension);
            try
            {
                await File.WriteAllBytesAsync(temp, file.Data, cancellationToken);
                read = await ReadInputDocumentAsync(temp, file.Name, input, logs, cancellationToken, ocrWarning);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
            }

            if (read is null) skipped++;
            else result.Add((file, read));
        }

        return (result, skipped);
    }
}

/// <summary>Remembers the first OCR warning of one preprocess and adds it to the log once.</summary>
internal sealed class OcrWarningHolder
{
    private string? _code;

    public string? Code => _code;

    public void Capture(string? code, List<PipelineLogEntry> logs)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        lock (this)
        {
            if (_code is not null) return;
            _code = code;
        }

        var message = code == "ocr_no_japanese_pack"
            ? "OCR has no Japanese language pack; Japanese text in images may not be read (ocr_no_japanese_pack)"
            : $"OCR warning: {code}";
        lock (logs) logs.Add(new PipelineLogEntry { Level = "warn", Stage = "input", Message = message });
    }
}
