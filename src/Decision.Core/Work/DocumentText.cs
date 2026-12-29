using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Exceptions;

namespace Decision.Core.Work;

/// <summary>
/// The text of one document. Problem is a code the screen translates: scanned (no text inside), locked or unreadable.
/// Truncated: the document was too long and Text holds its beginning.
/// WarningCode: a note about how the text was read (ocr_no_japanese_pack). OcrPages: pages read through image OCR.
/// FromCache: the text came from the OCR cache and no file was read again.
/// </summary>
public sealed record DocumentTextResult(string Text, int? Pages = null, string? Problem = null, bool Truncated = false,
    string? WarningCode = null, int OcrPages = 0, bool FromCache = false);

/// <summary>Reads the text out of documents that are not plain text (Word, PDF, and Excel workbooks written as documents).</summary>
public static partial class DocumentText
{
    public const int MaxPdfPages = 500;
    private const int MaxChars = 2_000_000;
    private const long MaxUnzippedBytes = 50L * 1024 * 1024;
    private const int MaxXmlDepth = 200;
    private static readonly TimeSpan PdfTimeBudget = TimeSpan.FromSeconds(60);

    // Written into the text itself, so neither a person nor the judging AI takes a part that was not read for absent.
    /// <summary>The reader itself gave up before the end of the document and wrote so.</summary>
    public static bool StoppedEarly(string text) => text.EndsWith(RestNotRead, StringComparison.Ordinal);

    private const string RestNotRead = "(これより後は長すぎるため読み込んでいません / the rest was not read)";
    private const string PageIsImage = "(このページは画像のため読み取れていません / this page is an image and was not read)";

    public static bool CanRead(string? extension, bool includeImages = false) =>
        extension?.ToLowerInvariant() is ".docx" or ".docm" or ".pdf" || (includeImages && IsImage(extension));

    /// <summary>Word, PDF and image files: what can be read with ReadAsync.</summary>
    public static bool CanReadDocumentOrImage(string? extension) => CanRead(extension, includeImages: true);

    /// <summary>Images the OCR readers know (.png, .jpg, .jpeg, .webp, .bmp, .tif, .tiff).</summary>
    public static bool IsImage(string? extension) =>
        extension?.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".tif" or ".tiff";

    /// <summary>
    /// Read takes workbooks too, but a workbook is just as often a list. So CanRead leaves them out, and each caller
    /// decides when one is a document.
    /// </summary>
    public static bool IsWorkbook(string? extension) => extension?.ToLowerInvariant() is ".xlsx" or ".xlsm";

    public static DocumentTextResult Read(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            var extension = Path.GetExtension(path);
            return extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? ReadPdf(path, cancellationToken)
                : IsWorkbook(extension) ? ReadWorkbook(path, cancellationToken)
                : ReadWord(path, cancellationToken);
        }
        catch (PdfDocumentEncryptedException)
        {
            return new(string.Empty, Problem: "locked");
        }
        // The parsers throw many kinds of exception on damaged files; one bad file must not stop the others.
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return new(string.Empty, Problem: "unreadable");
        }
    }

    /// <summary>
    /// Reads Word, PDF, Excel-as-document and image files. Images go through Windows OCR (local) or the writing AI
    /// (ai); scanned PDF pages are rendered and read only when the page has almost no text and carries an image.
    /// </summary>
    public static async Task<DocumentTextResult> ReadAsync(string path, DocumentReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new DocumentReadOptions();
        var extension = Path.GetExtension(path);
        try
        {
            if (IsImage(extension)) return await ReadImageFileAsync(path, options, cancellationToken);
            if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return await ReadPdfAsync(path, options, cancellationToken);
            return Read(path, cancellationToken);
        }
        catch (PdfDocumentEncryptedException)
        {
            return new(string.Empty, Problem: "locked");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(string.Empty, Problem: "unreadable");
        }
    }

    private static async Task<byte[]> ReadAllBytesSharedAsync(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken);
        return bytes;
    }

    private static async Task<DocumentTextResult> ReadImageFileAsync(string path, DocumentReadOptions options, CancellationToken cancellationToken)
    {
        if (options.ImageMode == ImageReadMode.Off) return new(string.Empty, Problem: "image_disabled");

        var bytes = await ReadAllBytesSharedAsync(path, cancellationToken);
        var cache = new OcrCacheStore(options.CacheDirectory);
        var key = cache.KeyFor(bytes, options, "image");
        if (key is not null && cache.TryRead(key, out var cached))
        {
            return new DocumentTextResult(cached.Text, cached.Pages ?? 1, cached.Problem, cached.Truncated,
                cached.WarningCode, cached.OcrPages, FromCache: true);
        }

        var reader = options.ImageReader ?? CompositeImageTextReader.Shared;
        var read = await reader.ReadImageAsync(bytes, Path.GetFileName(path), options, cancellationToken);
        if (read.Problem is not null)
        {
            return new(string.Empty, Problem: read.Problem, WarningCode: read.WarningCode, OcrPages: 0);
        }

        var done = Finish(read.Text, 1, truncated: false, read.WarningCode, ocrPages: 1, read.FromCache);
        if (key is not null)
        {
            cache.Write(key, new OcrCacheEntry
            {
                Text = done.Text,
                Problem = done.Problem,
                WarningCode = done.WarningCode,
                EngineUsed = read.EngineUsed,
                OcrPages = done.OcrPages,
                Pages = done.Pages,
                Truncated = done.Truncated
            });
        }

        return done;
    }

    private static DocumentTextResult Finish(string text, int? pages, bool truncated, string? warningCode = null, int ocrPages = 0, bool fromCache = false)
    {
        text = ExtraBlankLines().Replace(text.Replace("\r", string.Empty), "\n\n").Trim('\n', ' ');
        if (text.Length > MaxChars)
        {
            text = text[..MaxChars];
            truncated = true;
        }

        return new(truncated ? text + "\n\n" + RestNotRead : text, pages, Truncated: truncated,
            WarningCode: warningCode, OcrPages: ocrPages, FromCache: fromCache);
    }

    [GeneratedRegex("\n{3,}")]
    private static partial Regex ExtraBlankLines();

    // ---- PDF ----

    private static DocumentTextResult ReadPdf(string path, CancellationToken cancellationToken)
    {
        using var document = PdfDocument.Open(path);
        var count = document.NumberOfPages;
        if (count == 0) return new(string.Empty, 0, "unreadable");

        var clock = Stopwatch.StartNew();
        var text = new StringBuilder();
        var found = false;
        var truncated = false;
        for (var number = 1; number <= count; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (number > MaxPdfPages || text.Length > MaxChars || clock.Elapsed > PdfTimeBudget)
            {
                truncated = true;
                break;
            }

            var page = document.GetPage(number);
            var pageText = PageText(page);
            if (pageText.Length > 0) found = true;
            else if (page.GetImages().Any()) pageText = PageIsImage;
            if (pageText.Length > 0) text.Append(pageText).Append("\n\n");
        }

        return found ? Finish(text.ToString(), count, truncated) : new(string.Empty, count, "scanned");
    }

    private static async Task<DocumentTextResult> ReadPdfAsync(string path, DocumentReadOptions options, CancellationToken cancellationToken)
    {
        var bytes = await ReadAllBytesSharedAsync(path, cancellationToken);
        using var document = PdfDocument.Open(bytes);
        var count = document.NumberOfPages;
        if (count == 0) return new(string.Empty, 0, "unreadable");

        var cache = new OcrCacheStore(options.CacheDirectory);
        var cacheKey = options.ImageMode == ImageReadMode.Off
            ? null
            : cache.KeyFor(bytes, options, $"pdf:{options.MaxImagePages}");
        if (cacheKey is not null && cache.TryRead(cacheKey, out var cached))
        {
            return new DocumentTextResult(cached.Text, cached.Pages ?? count, cached.Problem, cached.Truncated,
                cached.WarningCode, cached.OcrPages, FromCache: true);
        }

        var timeBudget = options.ImageMode == ImageReadMode.Ai
            ? TimeSpan.FromMinutes(10)
            : options.ImageMode == ImageReadMode.Local
                ? TimeSpan.FromMinutes(5)
                : PdfTimeBudget;
        var clock = Stopwatch.StartNew();
        var text = new StringBuilder();
        var found = false;
        var truncated = false;
        var ocrPages = 0;
        var attempts = 0;
        string? warningCode = null;
        string? lastError = null;
        var reader = options.ImageReader ?? CompositeImageTextReader.Shared;

        for (var number = 1; number <= count; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (number > MaxPdfPages || text.Length > MaxChars || clock.Elapsed > timeBudget)
            {
                truncated = true;
                break;
            }

            var page = document.GetPage(number);
            var pageText = PageText(page);
            var isImagePage = pageText.Trim().Length < 20 && PageHasImage(page);
            if (isImagePage)
            {
                if (options.ImageMode == ImageReadMode.Off)
                {
                    var hadText = pageText.Length > 0;
                    if (!hadText) pageText = PageIsImage;
                    if (hadText) found = true;
                    if (pageText.Length > 0) text.Append(pageText).Append("\n\n");
                    continue;
                }

                if (attempts >= options.MaxImagePages)
                {
                    truncated = true;
                    break;
                }

                attempts++;
                var rendered = RenderPdfPageToPng(bytes, number - 1, options.ImageMode);
                if (rendered is null)
                {
                    lastError = "unreadable";
                    continue;
                }

                ImageReadResult result;
                try
                {
                    result = await reader.ReadImageAsync(rendered, $"page-{number}.png", options, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    result = new ImageReadResult(string.Empty, Problem: "unreadable");
                }

                if (result.WarningCode is not null) warningCode ??= result.WarningCode;
                if (result.Problem is null && !string.IsNullOrWhiteSpace(result.Text))
                {
                    ocrPages++;
                    found = true;
                    text.Append(result.Text.Trim()).Append("\n\n");
                }
                else
                {
                    lastError = result.Problem ?? "scanned";
                }

                continue;
            }

            if (pageText.Length > 0)
            {
                found = true;
                text.Append(pageText).Append("\n\n");
            }
        }

        if (!found)
        {
            if (options.ImageMode == ImageReadMode.Off) return new(string.Empty, count, "scanned");
            return new(string.Empty, count, lastError ?? "scanned", WarningCode: warningCode, OcrPages: ocrPages);
        }

        var done = Finish(text.ToString(), count, truncated, warningCode, ocrPages);
        if (cacheKey is not null && ocrPages > 0 && done.Problem is null)
        {
            cache.Write(cacheKey, new OcrCacheEntry
            {
                Text = done.Text,
                Problem = done.Problem,
                WarningCode = done.WarningCode,
                OcrPages = done.OcrPages,
                Pages = done.Pages,
                Truncated = done.Truncated
            });
        }

        return done;
    }

    private static bool PageHasImage(Page page)
    {
        try { return page.GetImages().Any(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    /// <summary>
    /// Renders one 0-based page of a PDF to PNG at 150 DPI for a screen preview, together with the total page count.
    /// Returns a null image when the page is out of range or the PDF cannot be read.
    /// </summary>
    public static (byte[]? Png, int Pages) RenderPdfPagePreview(byte[] pdfBytes, int pageIndex)
    {
        var pages = 0;
        try
        {
            using var document = PdfDocument.Open(pdfBytes);
            pages = document.NumberOfPages;
            if (pageIndex < 0 || pageIndex >= pages) return (null, pages);
            return (RenderPdfPageToPng(pdfBytes, pageIndex, ImageReadMode.Local, dpiOverride: 150), pages);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, pages);
        }
    }

#pragma warning disable CA1416 // PDFtoImage supports Windows, Linux and macOS; the project is platform-neutral only for the TFM.
    private static byte[]? RenderPdfPageToPng(byte[] pdfBytes, int pageIndex, ImageReadMode mode, int? dpiOverride = null)
    {
        try
        {
            var dpi = dpiOverride ?? (mode == ImageReadMode.Ai ? 150 : 200);
            using var bitmap = PDFtoImage.Conversion.ToImage(pdfBytes, page: pageIndex, password: null,
                options: new PDFtoImage.RenderOptions { Dpi = dpi });
            if (bitmap is null) return null;
            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return data?.ToArray();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
#pragma warning restore CA1416

    private sealed record Glyph(string Value, double Left, double Right, double Y, double Size);

    /// <summary>Letters of one line that stand together: a whole line, a table cell, or one column's half of a line.</summary>
    private sealed record Segment(double Left, double Right, double Y, string Text);

    private static string PageText(Page page)
    {
        // Diagonal watermarks would cut into the lines. A page that is rotated as a whole keeps all its letters.
        var letters = page.Letters.Where(l => l.TextOrientation == TextOrientation.Horizontal).ToList();
        if (letters.Count == 0) letters = [.. page.Letters];

        var glyphs = letters
            .Select(l => new Glyph(l.Value, l.StartBaseLine.X, l.EndBaseLine.X, l.StartBaseLine.Y, l.PointSize > 1 ? l.PointSize : 10))
            .OrderByDescending(g => g.Y)
            .ToList();

        var lines = new List<List<Segment>>();
        var line = new List<Glyph>();
        foreach (var glyph in glyphs)
        {
            if (line.Count > 0 && line[0].Y - glyph.Y > line[0].Size * 0.5)
            {
                Add(line);
                line = [];
            }

            line.Add(glyph);
        }

        Add(line);
        return InReadingOrder(lines);

        void Add(List<Glyph> of)
        {
            var segments = Segments(of);
            if (segments.Count > 0) lines.Add(segments);
        }
    }

    private static List<Segment> Segments(List<Glyph> line)
    {
        var result = new List<Segment>();
        var text = new StringBuilder();
        Glyph? first = null, last = null;
        var space = string.Empty;
        foreach (var glyph in line.OrderBy(g => g.Left))
        {
            if (string.IsNullOrWhiteSpace(glyph.Value))
            {
                space = glyph.Value.Length > 0 ? glyph.Value : " ";
                continue;
            }

            if (last is not null)
            {
                // Some producers fake bold by drawing a letter twice in almost the same place.
                if (glyph.Value == last.Value && Math.Abs(glyph.Left - last.Left) < glyph.Size * 0.15) continue;
                var gap = glyph.Left - last.Right;
                if (gap > glyph.Size)
                {
                    Close();
                }
                else if (space.Length > 0)
                {
                    text.Append(space);
                }
                // Japanese has no spaces between words and justified lines spread it out, so only a wide gap counts there.
                else if (gap > glyph.Size * (IsWide(last.Value) || IsWide(glyph.Value) ? 0.6 : 0.2))
                {
                    text.Append(' ');
                }
            }

            first ??= glyph;
            last = glyph;
            space = string.Empty;
            foreach (var c in glyph.Value)
            {
                if (!char.IsControl(c)) text.Append(c);
            }
        }

        Close();
        return result;

        void Close()
        {
            if (first is not null && text.Length > 0) result.Add(new Segment(first.Left, last!.Right, first.Y, text.ToString()));
            text.Clear();
            first = last = null;
        }
    }

    private static bool IsWide(string value) => value.Length > 0 && value[0] >= 0x2E80;

    /// <summary>
    /// Top to bottom. When the page has two columns, the left column is read through before the right one, up to the
    /// next line that spans both. Only long parts on both sides count as columns, so table rows stay together.
    /// </summary>
    private static string InReadingOrder(List<List<Segment>> lines)
    {
        var gutter = FindGutter(lines);
        var result = new StringBuilder();
        var left = new StringBuilder();
        var right = new StringBuilder();
        var pitches = lines.Zip(lines.Skip(1), (above, below) => above[0].Y - below[0].Y).Order().ToList();
        var pitch = pitches.Count > 0 ? pitches[pitches.Count / 2] : 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (gutter is not { } x || Spans(line, x) || BelowTheColumns(i, x))
            {
                Flush();
                result.AppendJoin(' ', line.Select(s => s.Text)).Append('\n');
                continue;
            }

            Put(left, line.Where(s => s.Right <= x));
            Put(right, line.Where(s => s.Left >= x));
        }

        Flush();
        return result.ToString().TrimEnd('\n');

        static bool Spans(List<Segment> line, double x) => line.Any(s => s.Left < x && s.Right > x);

        // What follows both columns but is narrow (a table, a signature) sits under the left one: set apart by a gap,
        // with nothing more on the right, it is not part of that column.
        bool BelowTheColumns(int i, double x) =>
            right.Length > 0 && lines[i - 1][0].Y - lines[i][0].Y > pitch * 1.5
            && !lines.Skip(i).TakeWhile(l => !Spans(l, x)).Any(l => l.Any(s => s.Left >= x));

        static void Put(StringBuilder column, IEnumerable<Segment> parts)
        {
            var text = string.Join(' ', parts.Select(s => s.Text));
            if (text.Length > 0) column.Append(text).Append('\n');
        }

        void Flush()
        {
            result.Append(left).Append(right);
            left.Clear();
            right.Clear();
        }
    }

    private static double? FindGutter(List<List<Segment>> lines)
    {
        var segments = lines.SelectMany(l => l).ToList();
        if (segments.Count < 10) return null;
        if (segments.Any(s => !double.IsFinite(s.Left) || !double.IsFinite(s.Right))) return null;
        var start = segments.Min(s => s.Left);
        var width = segments.Max(s => s.Right) - start;
        if (!double.IsFinite(start) || !double.IsFinite(width) || width <= 0 || width > 20_000) return null;
        var span = width * 0.4;
        var steps = Math.Clamp((int)Math.Ceiling(span / 2), 1, 500);
        var step = span / steps;
        double? best = null;
        var bestCrossing = int.MaxValue;
        var bestOffCentre = double.MaxValue;
        for (var i = 0; i <= steps; i++)
        {
            var x = start + width * 0.3 + step * i;
            var left = segments.Where(s => s.Right <= x).Select(s => s.Right - s.Left).Order().ToList();
            var right = segments.Where(s => s.Left >= x).Select(s => s.Right - s.Left).Order().ToList();
            var crossing = segments.Count - left.Count - right.Count;
            if (left.Count < 5 || right.Count < 5 || crossing > (left.Count + right.Count) / 4) continue;
            if (left[left.Count / 2] < width * 0.3 || right[right.Count / 2] < width * 0.3) continue;
            var offCentre = Math.Abs(x - start - width / 2);
            if (crossing > bestCrossing || (crossing == bestCrossing && offCentre >= bestOffCentre)) continue;
            (best, bestCrossing, bestOffCentre) = (x, crossing, offCentre);
        }

        return best;
    }
}
