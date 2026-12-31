using System.Globalization;
using System.IO.Compression;
using System.Text;
using Decision.Core.Models;

namespace Decision.Core.Engine;

public static class SimpleXlsxExporter
{
    public static byte[] ExportPipelineRun(PipelineRunResult run, IReadOnlyList<string>? visibleColumns = null, PipelineXlsxScreen? screen = null)
    {
        var inputCols = run.Columns.Count > 0
            ? run.Columns
            : RecordTemplateRenderer.ExtractOrderedColumns(
                run.Records.Select(r => new PipelineRecord { Fields = r.Fields }));

        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeInputCols = visibleColumns is { Count: > 0 }
            ? visibleColumns.Where(c => inputCols.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList()
            : inputCols.Where(c => !string.Equals(c, "content", StringComparison.OrdinalIgnoreCase) || inputCols.Count == 1).ToList();

        var qCols = run.QuestionColumns.ToList();
        var hasBranches = run.HasBranches || run.Records.Any(r => !string.IsNullOrWhiteSpace(r.BranchId));
        var hasChained = run.Records.Any(r => r.ChainedResults.Count > 0);

        var headers = new List<string> { "No", "Source" };
        headers.AddRange(screen?.Headers ?? []);
        if (hasBranches)
        {
            headers.Add("Branch");
            headers.Add("Profile");
        }
        headers.AddRange(activeInputCols);
        foreach (var q in qCols)
        {
            headers.Add(q.Name);
        }

        headers.Add("Route");
        headers.Add("RouteLabel");
        headers.Add("PrimaryProbability");
        if (hasChained)
        {
            headers.Add("ChainedRoutes");
        }

        headers.Add("Status");
        headers.Add("LatencyMs");
        headers.Add("Note");

        var rows = new List<IReadOnlyList<object?>>(run.Records.Count);
        foreach (var (rec, words) in ShownRecords(run, screen))
        {
            var row = new List<object?>(headers.Count)
            {
                rec.Index,
                rec.Source
            };
            // Always as many cells as there are headers, or every later column would shift.
            for (var i = 0; i < (screen?.Headers.Count ?? 0); i++)
            {
                row.Add(words is not null && i < words.Count ? words[i] : null);
            }

            if (hasBranches)
            {
                row.Add(rec.BranchLabel ?? rec.BranchId ?? string.Empty);
                row.Add(rec.SkippedAi == true ? "(AI skipped)" : (rec.ProfileKey ?? string.Empty));
            }

            foreach (var col in activeInputCols)
            {
                var pRec = new PipelineRecord { Fields = rec.Fields, Source = rec.Source, Index = rec.Index, RecordId = rec.RecordId };
                row.Add(RecordTemplateRenderer.TryResolveValue(pRec, col, out var val) ? val : null);
            }

            foreach (var q in qCols)
            {
                var ans = rec.Execution?.Answers.FirstOrDefault(a => string.Equals(a.Name, q.Name, StringComparison.OrdinalIgnoreCase));
                row.Add(FormatAnswerCell(ans));
            }

            row.Add(rec.Execution?.Route ?? string.Empty);
            row.Add(rec.Execution?.RouteLabel ?? string.Empty);
            row.Add(rec.Execution?.PrimaryProbability.HasValue == true ? Math.Round(rec.Execution.PrimaryProbability.Value, 4) : null);

            if (hasChained)
            {
                row.Add(string.Join(" / ", rec.ChainedResults.Select(c => $"{c.TargetProfileKey}:{c.Execution.RouteLabel}")));
            }

            row.Add(rec.Status);
            row.Add(rec.Execution?.LatencyMs);
            row.Add(rec.Note ?? (rec.Truncated ? "truncated" : string.Empty));
            rows.Add(row);
        }

        return ExportTable("DecisionResults", headers, rows);
    }

    private static IEnumerable<(PipelineRecordResult Record, List<string?>? Words)> ShownRecords(PipelineRunResult run, PipelineXlsxScreen? screen)
    {
        if (screen is null)
        {
            return run.Records.Select(r => (r, (List<string?>?)null));
        }

        var byId = run.Records.ToLookup(r => r.RecordId, StringComparer.OrdinalIgnoreCase);
        return screen.Rows.SelectMany(row => byId[row.RecordId].Take(1).Select(r => (r, (List<string?>?)row.Values)));
    }

    public static byte[] ExportTable(
        string sheetName,
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        var safeSheetName = SanitizeXmlText(string.IsNullOrWhiteSpace(sheetName) ? "Sheet1" : sheetName);
        if (safeSheetName.Length > 31)
        {
            safeSheetName = safeSheetName[..31];
        }

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "[Content_Types].xml", ContentTypesXml);
            WriteEntry(zip, "_rels/.rels", RootRelsXml);
            WriteEntry(zip, "xl/workbook.xml", BuildWorkbookXml(safeSheetName));
            WriteEntry(zip, "xl/_rels/workbook.xml.rels", WorkbookRelsXml);
            WriteEntry(zip, "xl/styles.xml", StylesXml);
            WriteEntry(zip, "xl/worksheets/sheet1.xml", BuildWorksheetXml(headers, rows));
        }

        return ms.ToArray();
    }

    private static object? FormatAnswerCell(DecisionAnswerDto? ans)
    {
        if (ans is null)
        {
            return null;
        }

        return ans.Kind.ToLowerInvariant() switch
        {
            "boolean" => ans.Probability.HasValue ? FormattableString.Invariant($"{Math.Round(ans.Probability.Value * 100, 1)}%") : null,
            "choice" => ans.Value ?? string.Empty,
            "score" => ans.Score.HasValue ? FormattableString.Invariant($"{ans.Level} ({ans.Score.Value:0.00})") : ans.Level ?? string.Empty,
            _ => ans.Value ?? ans.Level ?? (ans.Probability?.ToString("0.00", CultureInfo.InvariantCulture))
        };
    }

    private static void WriteEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string BuildWorksheetXml(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        var colCount = Math.Max(1, headers.Count);
        var maxRow = rows.Count + 1;
        var lastCol = ColumnName(colCount - 1);

        var widths = new double[colCount];
        for (var c = 0; c < headers.Count; c++)
        {
            widths[c] = Math.Clamp((headers[c]?.Length ?? 6) + 4, 10, 48);
        }

        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            for (var c = 0; c < Math.Min(colCount, row.Count); c++)
            {
                var len = Convert.ToString(row[c], CultureInfo.InvariantCulture)?.Length ?? 0;
                widths[c] = Math.Max(widths[c], Math.Clamp(len + 3, 10, 54));
            }
        }

        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sb.Append("""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");
        sb.Append("""<sheetViews><sheetView tabSelected="1" workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>""");
        sb.Append("<cols>");
        for (var c = 0; c < colCount; c++)
        {
            sb.Append(FormattableString.Invariant($"<col min=\"{c + 1}\" max=\"{c + 1}\" width=\"{widths[c]:0.0}\" customWidth=\"1\"/>"));
        }

        sb.Append("</cols><sheetData>");

        // Header row
        sb.Append("<row r=\"1\">");
        for (var c = 0; c < headers.Count; c++)
        {
            var cellRef = ColumnName(c) + "1";
            sb.Append($"<c r=\"{cellRef}\" s=\"1\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{EscapeXml(headers[c])}</t></is></c>");
        }

        sb.Append("</row>");

        // Data rows
        for (var r = 0; r < rows.Count; r++)
        {
            var rowNum = r + 2;
            var row = rows[r];
            sb.Append($"<row r=\"{rowNum}\">");
            for (var c = 0; c < colCount; c++)
            {
                var cellRef = ColumnName(c) + rowNum.ToString(CultureInfo.InvariantCulture);
                var val = c < row.Count ? row[c] : null;
                if (val is null)
                {
                    continue;
                }

                if (TryGetFiniteNumber(val, out var num))
                {
                    sb.Append($"<c r=\"{cellRef}\" t=\"n\"><v>{num.ToString(CultureInfo.InvariantCulture)}</v></c>");
                }
                else
                {
                    var text = RecordTemplateRenderer.FormatValue(val);
                    if (text.Length > 32000)
                    {
                        text = text[..(char.IsHighSurrogate(text[31999]) ? 31999 : 32000)]; // keep emoji whole
                    }

                    sb.Append($"<c r=\"{cellRef}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{EscapeXml(text)}</t></is></c>");
                }
            }

            sb.Append("</row>");
        }

        sb.Append("</sheetData>");
        sb.Append($"<autoFilter ref=\"A1:{lastCol}{maxRow}\"/>");
        sb.Append("</worksheet>");
        return sb.ToString();
    }

    private static bool TryGetFiniteNumber(object val, out double number)
    {
        switch (val)
        {
            case int i:
                number = i;
                return true;
            case long l:
                number = l;
                return true;
            case double d when !double.IsNaN(d) && !double.IsInfinity(d):
                number = d;
                return true;
            case float f when !float.IsNaN(f) && !float.IsInfinity(f):
                number = f;
                return true;
            case decimal m:
                number = (double)m;
                return true;
            default:
                number = 0;
                return false;
        }
    }

    internal static string ColumnName(int zeroBasedIndex)
    {
        var sb = new StringBuilder();
        var n = zeroBasedIndex;
        while (n >= 0)
        {
            sb.Insert(0, (char)('A' + (n % 26)));
            n = (n / 26) - 1;
        }

        return sb.ToString();
    }

    private static string EscapeXml(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var clean = SanitizeXmlText(value);
        return clean
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);
    }

    internal static string SanitizeXmlText(string input)
    {
        var sb = new StringBuilder(input.Length);
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch == '\t' || ch == '\n' || ch == '\r' || (ch >= 0x20 && ch <= 0xD7FF) || (ch >= 0xE000 && ch <= 0xFFFD))
            {
                sb.Append(ch);
            }
            else if (char.IsHighSurrogate(ch) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
            {
                // A complete surrogate pair (emoji, rare kanji such as 𠮷) is valid XML; only lone halves are dropped.
                sb.Append(ch).Append(input[++i]);
            }
        }

        return sb.ToString();
    }

    private static string BuildWorkbookXml(string sheetName) => $"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
  <sheets>
    <sheet name="{EscapeXml(sheetName)}" sheetId="1" r:id="rId1"/>
  </sheets>
</workbook>
""";

    private const string ContentTypesXml = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
  <Default Extension="xml" ContentType="application/xml"/>
  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
</Types>
""";

    private const string RootRelsXml = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
</Relationships>
""";

    private const string WorkbookRelsXml = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
</Relationships>
""";

    private const string StylesXml = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
  <fonts count="2">
    <font><sz val="11"/><name val="Calibri"/></font>
    <font><b/><sz val="11"/><color rgb="FF1F2328"/><name val="Calibri"/></font>
  </fonts>
  <fills count="3">
    <fill><patternFill patternType="none"/></fill>
    <fill><patternFill patternType="gray125"/></fill>
    <fill><patternFill patternType="solid"><fgColor rgb="FFEAEFF5"/></patternFill></fill>
  </fills>
  <borders count="1">
    <border><left/><right/><top/><bottom/><diagonal/></border>
  </borders>
  <cellStyleXfs count="1">
    <xf numFmtId="0" fontId="0" fillId="0" borderId="0"/>
  </cellStyleXfs>
  <cellXfs count="2">
    <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
    <xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/>
  </cellXfs>
</styleSheet>
""";
}
