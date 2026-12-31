using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Decision.Core.Chat;
using Decision.Core.Engine;

namespace Decision.Core.Connectors;

/// <summary>Values maps a column header to the new cell value.</summary>
public sealed record ExcelRowUpdate(string RecordId, int? Row, string? RowHash, string? Key, IReadOnlyDictionary<string, object?> Values);

public sealed class ExcelWriteResult
{
    public int Updated { get; set; }
    public List<string> AddedColumns { get; init; } = [];
    public List<string> Problems { get; init; } = [];
}

/// <summary>What the settings form shows of a workbook. Rows are the first ones as displayed, starting at row 1.</summary>
public sealed class ExcelOverview
{
    public List<string> Sheets { get; init; } = [];
    public string Sheet { get; init; } = string.Empty;
    public int HeaderRow { get; init; }
    public int SuggestedHeaderRow { get; init; }
    /// <summary>Record field names, with their zero-based column.</summary>
    public List<ExcelOverviewColumn> Columns { get; init; } = [];
    public List<ExcelOverviewRow> Rows { get; init; } = [];
    /// <summary>
    /// The cells below the headings are laid out freely, as in a specification: many are merged across columns, or many
    /// columns have no heading. A category merged down the rows of a list does not count.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LaidOutFreely { get; init; }
}

public sealed record ExcelOverviewColumn(int Index, string Name);
public sealed record ExcelOverviewRow(int Number, List<string> Cells);

public static class ExcelWorkbook
{
    /// <summary>Sheets, columns and the first rows. An unknown sheet falls back to the first one.</summary>
    public static ExcelOverview Describe(string path, string? sheet, int headerRow)
    {
        const int MaxShownColumns = 40;
        CheckPath(path);
        using var stream = OpenShared(path);
        using var zip = OpenZip(stream, path);
        var budget = new XlsxReader.UnpackBudget();
        var workbook = XlsxReader.LoadXml(zip.GetEntry("xl/workbook.xml")
            ?? throw new InvalidDataException("Not a valid Excel workbook (xl/workbook.xml not found)."), budget);
        var sheets = workbook.Descendants().Where(e => e.Name.LocalName == "sheet").Select(s => (string?)s.Attribute("name") ?? string.Empty).ToList();
        var book = Book.Load(zip, sheets.Contains(sheet ?? string.Empty, StringComparer.OrdinalIgnoreCase) ? sheet : null, budget);
        var data = SheetData.Load(zip, book, budget);

        var first = data.Rows.Where(r => r.Key <= 20).ToDictionary(r => r.Key, r => data.Values(r.Value, book));
        var widest = first.Values.Select(v => v.Count).DefaultIfEmpty(0).Max();
        // A title above the table fills one or two cells; the headings fill most of the table's width.
        var suggested = first.Where(r => r.Value.Count > 0 && r.Value.Count >= widest * 0.6).Select(r => r.Key).DefaultIfEmpty(1).Min();
        headerRow = headerRow > 0 ? headerRow : suggested;

        var last = Math.Clamp(headerRow + 3, 6, 20);
        var rows = new List<ExcelOverviewRow>();
        for (var n = Math.Max(1, headerRow > last ? headerRow - 2 : 1); n <= Math.Max(last, headerRow > last ? headerRow + 3 : last); n++)
        {
            var values = data.Rows.TryGetValue(n, out var row) ? data.Values(row, book) : [];
            var width = values.Count == 0 ? 0 : Math.Min(MaxShownColumns, values.Keys.Max() + 1);
            rows.Add(new(n, [.. Enumerable.Range(0, width).Select(c =>
            {
                var text = values.TryGetValue(c, out var v) ? RecordTemplateRenderer.FormatValue(v) : string.Empty;
                return text.Length > 80 ? text[..80] + "…" : text;
            })]));
        }
        while (rows.Count > 1 && rows[^1].Cells.Count == 0) rows.RemoveAt(rows.Count - 1);
        var headers = Headers(data, book, headerRow);
        var unnamed = headers.Count(h => h.Name.StartsWith("column" + (h.Column + 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
        var across = data.Document.Descendants().Where(e => e.Name.LocalName == "mergeCell")
            .Count(e => Range.Parse((string?)e.Attribute("ref")) is { } m && m.LastColumn > m.FirstColumn && m.FirstRow > headerRow);
        return new()
        {
            Sheets = sheets, Sheet = book.SheetName, HeaderRow = headerRow, SuggestedHeaderRow = suggested, Rows = rows,
            Columns = [.. headers.Select(h => new ExcelOverviewColumn(h.Column, h.Name))],
            LaidOutFreely = across >= 3 || (unnamed > 0 && unnamed * 3 >= headers.Count)
        };
    }

    private const int MaxRows = 1_048_576;
    private const int MaxColumns = 16_384;
    private const int MaxCellText = 32_767;

    public static List<Dictionary<string, object?>> ReadRows(string path, string? sheet, int headerRow, int maxRecords)
    {
        CheckPath(path);
        headerRow = Math.Max(1, headerRow);
        using var stream = OpenShared(path);
        using var zip = OpenZip(stream, path);
        var budget = new XlsxReader.UnpackBudget();
        var book = Book.Load(zip, sheet, budget);
        var data = SheetData.Load(zip, book, budget);
        var headers = Headers(data, book, headerRow);
        var hasSource = headers.Any(h => string.Equals(h.Name, "source", StringComparison.OrdinalIgnoreCase));
        var fileName = Path.GetFileName(path);

        var result = new List<Dictionary<string, object?>>();
        foreach (var (rowNumber, row) in data.Rows)
        {
            if (rowNumber <= headerRow)
            {
                continue;
            }

            var values = data.Values(row, book);
            if (values.Count == 0)
            {
                continue;
            }

            var record = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (column, name) in headers)
            {
                record[name] = values.GetValueOrDefault(column);
            }

            record["_row"] = (long)rowNumber;
            record["_rowHash"] = Hash(values);
            if (!hasSource)
            {
                record["source"] = $"{fileName}#{book.SheetName}!{rowNumber}";
            }

            result.Add(record);
            if (result.Count > maxRecords)
            {
                break;
            }
        }

        return result;
    }

    public static ExcelWriteResult WriteRows(string sourcePath, string targetPath, string? sheet, int headerRow, string? keyColumn, IReadOnlyList<ExcelRowUpdate> updates, bool backup)
    {
        ArgumentNullException.ThrowIfNull(updates);
        CheckPath(sourcePath);
        var source = Path.GetFullPath(sourcePath);
        var target = Path.GetFullPath(targetPath);
        if (!string.Equals(Path.GetExtension(source), Path.GetExtension(target), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"The output file must have the same extension as the source ({Path.GetExtension(source)}).");
        }

        headerRow = Math.Max(1, headerRow);
        var result = new ExcelWriteResult();
        var folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".{Path.GetFileNameWithoutExtension(target)}.{Guid.NewGuid():N}.tmp");
        try
        {
            // Work on a snapshot so matching and editing see the same content.
            var snapshot = new MemoryStream();
            using (var input = OpenShared(source))
            {
                input.CopyTo(snapshot);
            }

            var bytes = snapshot.ToArray();
            Book book;
            SheetData data;
            using (var zip = OpenZip(new MemoryStream(bytes, writable: false), source))
            {
                var budget = new XlsxReader.UnpackBudget();
                book = Book.Load(zip, sheet, budget);
                data = SheetData.Load(zip, book, budget);
            }

            if (!Apply(book, data, headerRow, keyColumn, updates, result))
            {
                return result;
            }

            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                file.Write(bytes);
                file.Position = 0;
                using var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true);
                Save(zip, book.SheetPath, data.Document);
                SetFullCalcOnLoad(book.Document);
                Save(zip, "xl/workbook.xml", book.Document);
            }

            Replace(temp, source, target, backup);
            return result;
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    private static void Replace(string temp, string source, string target, bool backup)
    {
        try
        {
            if (File.Exists(target))
            {
                // Fails early (before any backup) while Excel holds the workbook.
                using var probe = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            }

            if (backup && string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            {
                var stem = Path.Combine(Path.GetDirectoryName(source)!, $"{Path.GetFileNameWithoutExtension(source)}.bak-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}");
                var ext = Path.GetExtension(source);
                var path = stem + ext;
                for (var i = 2; File.Exists(path); i++)
                {
                    path = $"{stem}-{i}{ext}";
                }

                File.Copy(source, path);
            }

            File.Move(temp, target, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Cannot write '{target}'. Close the workbook in Excel (or check that the file is not read-only) and try again.", ex);
        }
    }

    // ---- update logic ----

    private static bool Apply(Book book, SheetData data, int headerRow, string? keyColumn, IReadOnlyList<ExcelRowUpdate> updates, ExcelWriteResult result)
    {
        var headers = Headers(data, book, headerRow);
        var columns = headers.ToDictionary(h => h.Name, h => h.Column, StringComparer.OrdinalIgnoreCase);

        var keys = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(keyColumn))
        {
            if (!columns.TryGetValue(keyColumn.Trim(), out var keyIndex))
            {
                throw new InvalidDataException($"Key column '{keyColumn}' was not found in row {headerRow} of sheet '{book.SheetName}'.");
            }

            foreach (var (rowNumber, row) in data.Rows)
            {
                if (rowNumber <= headerRow || !data.Values(row, book).TryGetValue(keyIndex, out var value))
                {
                    continue;
                }

                var text = RecordTemplateRenderer.FormatValue(value).Trim();
                if (!keys.TryGetValue(text, out var rows))
                {
                    keys[text] = rows = [];
                }

                rows.Add(rowNumber);
            }
        }

        // Match everything before the first edit, so hashes refer to the sheet as it was read.
        var matches = new List<(int Row, ExcelRowUpdate Update)>();
        var used = new HashSet<int>();
        foreach (var update in updates)
        {
            int rowNumber;
            if (!string.IsNullOrWhiteSpace(keyColumn))
            {
                var key = update.Key?.Trim() ?? string.Empty;
                if (key.Length == 0 || !keys.TryGetValue(key, out var rows))
                {
                    result.Problems.Add($"{update.RecordId}: key '{key}' was not found in column '{keyColumn}'.");
                    continue;
                }

                if (rows.Count > 1)
                {
                    result.Problems.Add($"{update.RecordId}: key '{key}' is in several rows ({string.Join(", ", rows)}); nothing was written.");
                    continue;
                }

                rowNumber = rows[0];
            }
            else
            {
                if (update.Row is not { } r || r <= headerRow || !data.Rows.TryGetValue(r, out var row))
                {
                    result.Problems.Add($"{update.RecordId}: row {update.Row?.ToString(CultureInfo.InvariantCulture) ?? "(none)"} was not found.");
                    continue;
                }

                if (!string.Equals(Hash(data.Values(row, book)), update.RowHash, StringComparison.Ordinal))
                {
                    result.Problems.Add($"{update.RecordId}: row {r} changed since it was read; nothing was written.");
                    continue;
                }

                rowNumber = r;
            }

            if (!used.Add(rowNumber))
            {
                result.Problems.Add($"{update.RecordId}: row {rowNumber} is already updated by another record; nothing was written.");
                continue;
            }

            matches.Add((rowNumber, update));
        }

        if (matches.Count == 0)
        {
            return false;
        }

        var lastColumn = data.LastUsedColumn(headerRow);
        var arrays = data.ArrayFormulaRanges();
        var changed = false;
        foreach (var (rowNumber, update) in matches)
        {
            var wrote = false;
            foreach (var (header, raw) in update.Values)
            {
                var name = header.Trim();
                if (name.Length == 0 || name.Equals("_row", StringComparison.OrdinalIgnoreCase) || name.Equals("_rowHash", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = raw is System.Text.Json.JsonElement json ? RecordTemplateRenderer.UnwrapJsonElement(json) : raw;
                if (value is double d && !double.IsFinite(d) || value is float f && !float.IsFinite(f))
                {
                    result.Problems.Add($"{update.RecordId}: '{name}' is not a finite number.");
                    continue;
                }

                if (!columns.TryGetValue(name, out var column))
                {
                    if (lastColumn + 1 >= MaxColumns)
                    {
                        result.Problems.Add($"{update.RecordId}: no room for the new column '{name}'.");
                        continue;
                    }

                    column = ++lastColumn;
                    var headerCell = data.Cell(headerRow, column);
                    var style = data.LeftStyle(headerRow, column);
                    SetValue(headerCell, name);
                    headerCell.SetAttributeValue("s", style);
                    columns[name] = column;
                    result.AddedColumns.Add(name);
                    changed = true;
                }

                var existing = data.Find(rowNumber, column);
                if (existing?.Elements().Any(e => e.Name.LocalName == "f") == true || arrays.Any(a => a.Contains(rowNumber, column)))
                {
                    result.Problems.Add($"{update.RecordId}: {SimpleXlsxExporter.ColumnName(column)}{rowNumber} ('{name}') holds a formula and was not overwritten.");
                    continue;
                }

                if (value is not null || existing is not null)
                {
                    SetValue(data.Cell(rowNumber, column), value);
                }

                wrote = true;
            }

            if (wrote)
            {
                result.Updated++;
                changed = true;
                data.Rows[rowNumber].Attribute("spans")?.Remove();
            }
        }

        if (changed && result.AddedColumns.Count > 0 && data.Rows.TryGetValue(headerRow, out var head))
        {
            head.Attribute("spans")?.Remove();
        }

        return changed;
    }

    private static void SetValue(XElement cell, object? value)
    {
        var ns = cell.Name.Namespace;
        cell.Elements().Where(e => e.Name.LocalName is "v" or "is" or "f").Remove();
        foreach (var name in new[] { "t", "cm", "vm", "ph" })
        {
            cell.Attribute(name)?.Remove();
        }

        switch (value)
        {
            case null:
                return;
            case bool b:
                cell.SetAttributeValue("t", "b");
                cell.AddFirst(new XElement(ns + "v", b ? "1" : "0"));
                return;
            case byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal:
                cell.AddFirst(new XElement(ns + "v", ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture)));
                return;
        }

        var text = SimpleXlsxExporter.SanitizeXmlText(value as string ?? RecordTemplateRenderer.FormatValue(value));
        if (text.Length > MaxCellText)
        {
            text = text[..(char.IsHighSurrogate(text[MaxCellText - 1]) ? MaxCellText - 1 : MaxCellText)];
        }

        cell.SetAttributeValue("t", "inlineStr");
        cell.AddFirst(new XElement(ns + "is", new XElement(ns + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text)));
    }

    private static void SetFullCalcOnLoad(XDocument workbook)
    {
        var root = workbook.Root!;
        var calc = root.Elements().FirstOrDefault(e => e.Name.LocalName == "calcPr");
        if (calc is null)
        {
            calc = new XElement(root.Name.Namespace + "calcPr");
            var previous = root.Elements().LastOrDefault(e => e.Name.LocalName is "sheets" or "functionGroups" or "externalReferences" or "definedNames");
            if (previous is null)
            {
                root.Add(calc);
            }
            else
            {
                previous.AddAfterSelf(calc);
            }
        }

        calc.SetAttributeValue("fullCalcOnLoad", "1");
    }

    private static void Save(ZipArchive zip, string path, XDocument document)
    {
        var entry = zip.GetEntry(path)!;
        using var stream = entry.Open();
        stream.SetLength(0);
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), NewLineHandling = NewLineHandling.Entitize });
        document.Save(writer);
    }

    // ---- reading helpers ----

    private static void CheckPath(string path)
    {
        var ext = Path.GetExtension(path);
        if (!ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".xlsm", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Only .xlsx and .xlsm workbooks are supported: '{Path.GetFileName(path)}'.");
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Workbook not found: '{path}'.", path);
        }
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static ZipArchive OpenZip(Stream stream, string path)
    {
        try
        {
            return new ZipArchive(stream, ZipArchiveMode.Read);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a valid Excel workbook (it may be password protected or damaged).", ex);
        }
    }

    private static List<(int Column, string Name)> Headers(SheetData data, Book book, int headerRow)
    {
        var header = data.Rows.TryGetValue(headerRow, out var row) ? data.Values(row, book) : [];
        var columns = new SortedSet<int>(header.Keys);
        foreach (var (rowNumber, other) in data.Rows)
        {
            if (rowNumber > headerRow)
            {
                columns.UnionWith(data.Values(other, book).Keys);
            }
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "_row", "_rowHash" };
        var result = new List<(int, string)>();
        foreach (var column in columns)
        {
            var name = header.TryGetValue(column, out var value) ? RecordTemplateRenderer.FormatValue(value).Trim() : string.Empty;
            if (name.Length == 0)
            {
                name = "column" + (column + 1).ToString(CultureInfo.InvariantCulture);
            }

            var unique = name;
            for (var i = 2; !used.Add(unique); i++)
            {
                unique = $"{name}_{i}";
            }

            result.Add((column, unique));
        }

        return result;
    }

    private static string Hash(SortedDictionary<int, object> values)
    {
        var text = new StringBuilder();
        foreach (var (column, value) in values)
        {
            var cell = RecordTemplateRenderer.FormatValue(value);
            text.Append(column).Append(':').Append(cell.Length).Append(':').Append(cell);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 8).ToLowerInvariant();
    }

    private sealed class Book
    {
        public required XDocument Document { get; init; }
        public required string SheetName { get; init; }
        public required string SheetPath { get; init; }
        public required List<string> Shared { get; init; }
        public required HashSet<int> DateStyles { get; init; }
        public required bool Date1904 { get; init; }

        public static Book Load(ZipArchive zip, string? sheet, XlsxReader.UnpackBudget budget)
        {
            var workbook = XlsxReader.LoadXml(zip.GetEntry("xl/workbook.xml")
                ?? throw new InvalidDataException("Not a valid Excel workbook (xl/workbook.xml not found)."), budget);
            var sheets = workbook.Descendants().Where(e => e.Name.LocalName == "sheet").ToList();
            var names = sheets.Select(s => (string?)s.Attribute("name") ?? string.Empty).ToList();
            var index = string.IsNullOrWhiteSpace(sheet) ? 0 : names.FindIndex(n => n.Equals(sheet, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || index >= sheets.Count)
            {
                throw new InvalidDataException($"Sheet '{sheet}' was not found. Sheets in this workbook: {string.Join(", ", names)}.");
            }

            var relationId = sheets[index].Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && a.Name.NamespaceName.Length > 0)?.Value;
            string? path = null;
            if (zip.GetEntry("xl/_rels/workbook.xml.rels") is { } rels)
            {
                var target = XlsxReader.LoadXml(rels, budget).Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "Relationship" && (string?)e.Attribute("Id") == relationId)?.Attribute("Target")?.Value;
                if (target is not null)
                {
                    path = XlsxReader.NormalizePath(target.StartsWith('/') ? target : "xl/" + target);
                }
            }

            var date1904 = workbook.Descendants().FirstOrDefault(e => e.Name.LocalName == "workbookPr")?.Attribute("date1904")?.Value;
            return new Book
            {
                Document = workbook,
                SheetName = names[index],
                SheetPath = path ?? $"xl/worksheets/sheet{index + 1}.xml",
                Shared = XlsxReader.ReadSharedStrings(zip, budget),
                DateStyles = ReadDateStyles(zip, budget),
                Date1904 = date1904 is "1" or "true",
            };
        }

        private static HashSet<int> ReadDateStyles(ZipArchive zip, XlsxReader.UnpackBudget budget)
        {
            var result = new HashSet<int>();
            if (zip.GetEntry("xl/styles.xml") is not { } entry)
            {
                return result;
            }

            var root = XlsxReader.LoadXml(entry, budget).Root!;
            var custom = new Dictionary<int, string>();
            foreach (var format in root.Elements().Where(e => e.Name.LocalName == "numFmts").Elements())
            {
                if (int.TryParse((string?)format.Attribute("numFmtId"), out var id))
                {
                    custom[id] = (string?)format.Attribute("formatCode") ?? string.Empty;
                }
            }

            var index = 0;
            foreach (var xf in root.Elements().Where(e => e.Name.LocalName == "cellXfs").Elements().Where(e => e.Name.LocalName == "xf"))
            {
                _ = int.TryParse((string?)xf.Attribute("numFmtId"), out var id);
                if (IsDateFormat(id, custom.GetValueOrDefault(id)))
                {
                    result.Add(index);
                }

                index++;
            }

            return result;
        }

        public object? Value(XElement cell)
        {
            var text = XlsxReader.CellValue(cell, Shared);
            if (text.Length == 0)
            {
                return null;
            }

            var type = (string?)cell.Attribute("t");
            if (type == "b")
            {
                return text == "TRUE";
            }

            if (type is not (null or "n") || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
            {
                return text;
            }

            if (int.TryParse((string?)cell.Attribute("s"), out var style) && DateStyles.Contains(style) && FormatDate(number, Date1904) is { } date)
            {
                return date;
            }

            if (number == Math.Floor(number) && Math.Abs(number) < 1e15)
            {
                return (long)number;
            }

            return double.Parse(number.ToString("G15", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        }
    }

    /// <summary>True for a style whose numbers are dates or times. Code is the workbook's own format, null for a built-in one.</summary>
    internal static bool IsDateFormat(int id, string? code) =>
        code is not null ? IsDateFormat(code) : id is >= 14 and <= 22 or >= 27 and <= 36 or >= 45 and <= 47 or >= 50 and <= 58;

    private static bool IsDateFormat(string code)
    {
        for (var i = 0; i < code.Length; i++)
        {
            switch (code[i])
            {
                case '"':
                    var quote = code.IndexOf('"', i + 1);
                    i = quote < 0 ? code.Length : quote;
                    break;
                case '[':
                    var bracket = code.IndexOf(']', i + 1);
                    i = bracket < 0 ? code.Length : bracket;
                    break;
                case '\\' or '_' or '*':
                    i++;
                    break;
                case 'y' or 'm' or 'd' or 'h' or 's' or 'Y' or 'M' or 'D' or 'H' or 'S':
                    return true;
            }
        }

        return false;
    }

    internal static string? FormatDate(double serial, bool date1904)
    {
        if (serial < 0 || serial >= 2_958_466)
        {
            return null;
        }

        var seconds = (long)Math.Round(serial * 86400, MidpointRounding.AwayFromZero);
        if (serial < 1 && seconds < 86400)
        {
            return TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        }

        // The 1900 system counts a non-existent 1900-02-29, hence the two epochs.
        var epoch = date1904 ? new DateTime(1904, 1, 1) : serial < 60 ? new DateTime(1899, 12, 31) : new DateTime(1899, 12, 30);
        if (seconds / 86400 > (DateTime.MaxValue - epoch).Days)
        {
            return null;
        }

        var date = epoch.AddSeconds(seconds);
        return date.ToString(seconds % 86400 == 0 ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private readonly record struct Range(int FirstRow, int FirstColumn, int LastRow, int LastColumn)
    {
        public bool Contains(int row, int column) => row >= FirstRow && row <= LastRow && column >= FirstColumn && column <= LastColumn;

        public static Range? Parse(string? reference)
        {
            var parts = reference?.Split(':') ?? [];
            if (parts.Length is < 1 or > 2 || !TryCell(parts[0], out var r1, out var c1) || !TryCell(parts[^1], out var r2, out var c2))
            {
                return null;
            }

            return new Range(r1, c1, r2, c2);
        }

        private static bool TryCell(string text, out int row, out int column)
        {
            column = XlsxReader.TryParseColumn(text);
            return int.TryParse(text.TrimStart([.. "ABCDEFGHIJKLMNOPQRSTUVWXYZ"]), NumberStyles.None, CultureInfo.InvariantCulture, out row) && column >= 0;
        }
    }

    private sealed class SheetData
    {
        public required XDocument Document { get; init; }
        private XElement Container { get; init; } = null!;
        public SortedDictionary<int, XElement> Rows { get; } = [];
        private readonly Dictionary<int, SortedDictionary<int, XElement>> _cells = [];

        public static SheetData Load(ZipArchive zip, Book book, XlsxReader.UnpackBudget budget)
        {
            var document = XlsxReader.LoadXml(zip.GetEntry(book.SheetPath)
                ?? throw new InvalidDataException($"Sheet '{book.SheetName}' has no data part in the workbook."), budget);
            var container = document.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "sheetData")
                ?? throw new InvalidDataException($"Sheet '{book.SheetName}' is not a worksheet.");
            var data = new SheetData { Document = document, Container = container };
            var rowNumber = 0;
            foreach (var row in container.Elements().Where(e => e.Name.LocalName == "row"))
            {
                rowNumber = int.TryParse((string?)row.Attribute("r"), NumberStyles.None, CultureInfo.InvariantCulture, out var r) && r > 0 ? r : rowNumber + 1;
                // Explicit references keep implicit positions stable when cells are inserted.
                row.SetAttributeValue("r", rowNumber);
                data.Rows[rowNumber] = row;
                var cells = data._cells[rowNumber] = [];
                var next = 0;
                foreach (var cell in row.Elements().Where(e => e.Name.LocalName == "c"))
                {
                    var column = XlsxReader.TryParseColumn((string?)cell.Attribute("r"));
                    column = column >= 0 ? column : next;
                    next = column + 1;
                    cell.SetAttributeValue("r", Reference(rowNumber, column));
                    cells[column] = cell;
                }
            }

            return data;
        }

        private static string Reference(int row, int column) =>
            SimpleXlsxExporter.ColumnName(column) + row.ToString(CultureInfo.InvariantCulture);

        /// <summary>Non-blank typed values of a row, by zero-based column.</summary>
        public SortedDictionary<int, object> Values(XElement row, Book book)
        {
            var result = new SortedDictionary<int, object>();
            foreach (var (column, cell) in _cells[(int)row.Attribute("r")!])
            {
                if (book.Value(cell) is { } value)
                {
                    result[column] = value;
                }
            }

            return result;
        }

        public XElement? Find(int row, int column) =>
            _cells.TryGetValue(row, out var cells) ? cells.GetValueOrDefault(column) : null;

        public XElement Cell(int rowNumber, int column)
        {
            if (rowNumber > MaxRows)
            {
                throw new InvalidDataException($"Row {rowNumber} is outside the sheet.");
            }

            var ns = Container.Name.Namespace;
            if (!Rows.TryGetValue(rowNumber, out var row))
            {
                row = new XElement(ns + "row", new XAttribute("r", rowNumber));
                var after = Rows.Where(p => p.Key > rowNumber).Select(p => p.Value).FirstOrDefault();
                if (after is null)
                {
                    Container.Add(row);
                }
                else
                {
                    after.AddBeforeSelf(row);
                }

                Rows[rowNumber] = row;
                _cells[rowNumber] = [];
            }

            var cells = _cells[rowNumber];
            if (cells.TryGetValue(column, out var cell))
            {
                return cell;
            }

            cell = new XElement(ns + "c", new XAttribute("r", Reference(rowNumber, column)));
            var next = cells.Where(p => p.Key > column).Select(p => p.Value).FirstOrDefault();
            if (next is not null)
            {
                next.AddBeforeSelf(cell);
            }
            else if (row.Elements().FirstOrDefault(e => e.Name.LocalName == "extLst") is { } ext)
            {
                ext.AddBeforeSelf(cell);
            }
            else
            {
                row.Add(cell);
            }

            cells[column] = cell;
            ExtendDimension(rowNumber, column);
            return cell;
        }

        private void ExtendDimension(int row, int column)
        {
            var dimension = Document.Root!.Elements().FirstOrDefault(e => e.Name.LocalName == "dimension");
            if (dimension is null || Range.Parse((string?)dimension.Attribute("ref")) is not { } range)
            {
                return;
            }

            var first = Reference(Math.Min(range.FirstRow, row), Math.Min(range.FirstColumn, column));
            var last = Reference(Math.Max(range.LastRow, row), Math.Max(range.LastColumn, column));
            dimension.SetAttributeValue("ref", first == last ? first : $"{first}:{last}");
        }

        public int LastUsedColumn(int headerRow)
        {
            var last = -1;
            foreach (var (row, cells) in _cells)
            {
                foreach (var (column, cell) in cells)
                {
                    if (column > last && (row == headerRow || row > headerRow) && cell.Elements().Any(e => e.Name.LocalName is "v" or "is" or "f"))
                    {
                        last = column;
                    }
                }
            }

            return last;
        }

        public string? LeftStyle(int row, int column) =>
            _cells.TryGetValue(row, out var cells)
                ? (string?)cells.LastOrDefault(p => p.Key < column).Value?.Attribute("s")
                : null;

        public List<Range> ArrayFormulaRanges() =>
            Container.Descendants()
                .Where(e => e.Name.LocalName == "f" && (string?)e.Attribute("t") is "array" or "dataTable")
                .Select(e => Range.Parse((string?)e.Attribute("ref")))
                .OfType<Range>()
                .ToList();
    }
}
