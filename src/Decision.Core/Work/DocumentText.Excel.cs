using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Decision.Core.Chat;
using Decision.Core.Connectors;

namespace Decision.Core.Work;

/// <summary>
/// Excel (.xlsx, .xlsm) written as a document, such as a design specification: every visible sheet, top to bottom.
/// What a person looking at the workbook does not see as valid (hidden sheets, rows and columns, struck-out text) is
/// left out, and the text says so. Reading a workbook as a list is ExcelWorkbook's job.
/// </summary>
public static partial class DocumentText
{
    private const string SheetIsHidden = "(非表示のシートのため読み込んでいません / hidden sheet, not read)";
    private const string SheetIsImage = "(このシートは画像のため読み取れていません / this sheet is an image and was not read)";
    private const string CellsAreHidden = "(非表示の行・列は読み込んでいません / hidden rows and columns were not read)";
    private const string TextIsStruck = "(取り消し線の文字は読み込んでいません / struck-out text was not read)";
    private const string ShapesFollow = "(図形の中の文字 / text in shapes)";

    // A merged cell beside many rows is a heading for each of them, unless it is long text of its own.
    private const int MaxCarriedRows = 200;
    private const int MaxCarriedText = 40;

    private static DocumentTextResult ReadWorkbook(string path, CancellationToken cancellationToken)
    {
        using var stream = OpenOffice(path, out var problem);
        if (problem is not null) return new(string.Empty, Problem: problem);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        return new WorkbookPackage(new OfficeZip(zip, cancellationToken), cancellationToken).Read();
    }

    [GeneratedRegex("_x([0-9A-Fa-f]{4})_")]
    private static partial Regex EscapedCharacter();

    private readonly record struct Area(int FirstRow, int FirstColumn, int LastRow, int LastColumn);

    /// <summary>Text of a cell, by zero-based column, and the heading that a merged cell above gives this row.</summary>
    private sealed class SheetRow
    {
        public SortedDictionary<int, string> Cells { get; } = [];
        public Dictionary<int, string> Carried { get; } = [];
        public SortedSet<int> Columns() => [.. Cells.Keys, .. Carried.Keys];
    }

    private sealed class SheetContent
    {
        public SortedDictionary<int, SheetRow> Rows { get; } = [];
        public List<Area> Merged { get; } = [];
        public List<Area> Filtered { get; } = [];
        public List<(int First, int Last)> HiddenColumns { get; } = [];
        public HashSet<int> HiddenRows { get; } = [];
        public bool LeftOut { get; set; }
        public bool Struck { get; set; }
        public int Pictures { get; set; }
        public List<string> Shapes { get; } = [];
    }

    private sealed class WorkbookPackage(OfficeZip zip, CancellationToken cancellationToken)
    {
        private sealed record SharedText(string Text, bool Rich, bool Struck);
        private sealed record CellStyle(int FormatId, string? Format, bool Struck);

        private readonly List<SharedText> _shared = [];
        private readonly List<CellStyle> _styles = [];
        private bool _date1904;

        public DocumentTextResult Read()
        {
            var main = zip.Relations(string.Empty).FirstOrDefault(r => r.Type == "officeDocument").Target ?? "xl/workbook.xml";
            var workbook = zip.Load(main) ?? throw new InvalidDataException("No workbook inside.");
            var relations = zip.Relations(main);
            _date1904 = IsOn(Attr(Named(workbook, "workbookPr").FirstOrDefault(), "date1904"));
            if (relations.FirstOrDefault(r => r.Type == "styles").Target is { } styles) ReadStyles(zip.Load(styles));
            if (relations.FirstOrDefault(r => r.Type == "sharedStrings").Target is { } shared) ReadSharedStrings(shared);

            var text = new StringBuilder();
            var found = false;
            var pictures = false;
            var truncated = false;
            foreach (var sheet in Named(workbook, "sheet"))
            {
                var name = Attr(sheet, "name") ?? string.Empty;
                var relation = relations.FirstOrDefault(r => r.Id == Attr(sheet, "id"));
                if (relation.Type != "worksheet") continue; // Chart sheets have no cells.
                if (Attr(sheet, "state") is "hidden" or "veryHidden")
                {
                    text.Append($"=== {name} ===\n{SheetIsHidden}\n\n");
                    continue;
                }

                var content = new SheetContent();
                try
                {
                    ReadSheet(relation.Target, content);
                }
                catch (TooLargeException) when (found || content.Rows.Count > 0)
                {
                    truncated = true; // What was read so far is worth more than nothing.
                }

                var body = SheetText(content);
                if (body.Length > 0) found = true;
                else if (content.Pictures > 0) (body, pictures) = (SheetIsImage, true);
                if (body.Length > 0) text.Append($"=== {name} ===\n{body}\n\n");
                if (truncated || (truncated = text.Length > MaxChars)) break;
            }

            return found ? Finish(text.ToString(), null, truncated) : new(string.Empty, Problem: pictures ? "scanned" : null);
        }

        private static IEnumerable<XElement> Named(XElement element, string name) => element.Descendants().Where(e => e.Name.LocalName == name);

        private static XElement? Child(XElement? element, string name) => element?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

        private static string? Attr(XElement? element, string name) => element?.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;

        private static bool IsOn(string? value) => value is "1" or "true";

        private void ReadStyles(XElement? root)
        {
            var formats = Child(root, "numFmts")?.Elements().ToLookup(f => Attr(f, "numFmtId"), f => Attr(f, "formatCode"));
            var struck = Child(root, "fonts")?.Elements().Select(f => Child(f, "strike") is { } s && Attr(s, "val") is null or "1" or "true").ToList() ?? [];
            foreach (var style in Child(root, "cellXfs")?.Elements() ?? [])
            {
                _ = int.TryParse(Attr(style, "numFmtId"), out var id);
                _styles.Add(new(id, formats?[Attr(style, "numFmtId")].FirstOrDefault(),
                    int.TryParse(Attr(style, "fontId"), out var font) && font >= 0 && font < struck.Count && struck[font]));
            }
        }

        private void ReadSharedStrings(string part)
        {
            using var stream = zip.Open(part);
            if (stream is null) return;
            using var reader = OfficeZip.Reader(stream);
            while (reader.Read())
            {
                OfficeZip.CheckDepth(reader);
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "si") _shared.Add(RichText(reader));
            }
        }

        /// <summary>The text of the element the reader is on, without readings (furigana) and struck-out parts.</summary>
        private static SharedText RichText(XmlReader reader)
        {
            if (reader.IsEmptyElement) return new(string.Empty, false, false);
            var depth = reader.Depth;
            var text = new StringBuilder();
            bool rich = false, struckAny = false, struck = false, reading = false, inText = false;
            while (reader.Read() && reader.Depth > depth)
            {
                OfficeZip.CheckDepth(reader);
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element when !reader.IsEmptyElement || reader.LocalName == "strike":
                        switch (reader.LocalName)
                        {
                            case "r": rich = true; break;
                            case "rPh": reading = true; break;
                            case "t": inText = !reading; break;
                            case "strike": struck = reader.GetAttribute("val") is null or "1" or "true"; break;
                        }

                        break;
                    case XmlNodeType.EndElement:
                        switch (reader.LocalName)
                        {
                            case "r": struck = false; break;
                            case "rPh": reading = false; break;
                            case "t": inText = false; break;
                        }

                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace when inText:
                        if (struck) struckAny = true;
                        else text.Append(reader.Value);
                        break;
                }
            }

            // Excel writes control characters, such as the \r of a pasted line break, as _x000D_.
            return new(EscapedCharacter().Replace(text.ToString(), m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString()), rich, struckAny);
        }

        // ---- one sheet ----

        /// <summary>Streamed: cells that only carry borders and colours are most of a sheet, and none of them is kept.</summary>
        private void ReadSheet(string part, SheetContent content)
        {
            var folded = new Dictionary<int, SheetRow>();
            try
            {
                ReadCells(part, content, folded);
                foreach (var (_, type, target) in zip.Relations(part))
                {
                    if (type == "drawing" && zip.Load(target) is { } drawing) ReadShapes(drawing, content);
                    // Each table of a sheet has a filter of its own.
                    if (type == "table" && zip.Load(target) is { } table && Named(table, "filterColumn").Any()
                        && Named(table, "autoFilter").FirstOrDefault() is { } autoFilter
                        && Area(Attr(autoFilter, "ref")) is { } area) content.Filtered.Add(area);
                }
            }
            finally
            {
                // A filter hides rows only for the moment. Rows hidden by hand are out.
                foreach (var (number, row) in folded)
                {
                    if (content.Filtered.Any(f => number >= f.FirstRow && number <= f.LastRow)) content.Rows[number] = row;
                    else content.LeftOut = true;
                }
            }
        }

        private void ReadCells(string part, SheetContent content, Dictionary<int, SheetRow> hidden)
        {
            using var stream = zip.Open(part);
            if (stream is null) return;
            using var reader = OfficeZip.Reader(stream);
            var number = 0;
            var next = 0;
            var isHidden = false;
            Area? filter = null;
            SheetRow? row = null;
            while (reader.Read())
            {
                OfficeZip.CheckDepth(reader);
                if (reader.NodeType != XmlNodeType.Element) continue;
                switch (reader.LocalName)
                {
                    case "col" when IsHidden(reader) && int.TryParse(reader.GetAttribute("min"), out var min) && int.TryParse(reader.GetAttribute("max"), out var max):
                        content.HiddenColumns.Add((min - 1, max - 1));
                        break;
                    case "row":
                        cancellationToken.ThrowIfCancellationRequested();
                        number = int.TryParse(reader.GetAttribute("r"), out var r) && r > 0 ? r : number + 1;
                        next = 0;
                        row = null;
                        isHidden = IsHidden(reader);
                        if (isHidden) content.HiddenRows.Add(number);
                        break;
                    case "c":
                        var column = XlsxReader.TryParseColumn(reader.GetAttribute("r"));
                        if (column < 0) column = next;
                        next = column + 1;
                        var text = CellText(reader, content).Trim();
                        if (text.Length == 0) break;
                        if (content.HiddenColumns.Any(h => column >= h.First && column <= h.Last))
                        {
                            content.LeftOut = true;
                            break;
                        }

                        if (row is null) (isHidden ? hidden : (IDictionary<int, SheetRow>)content.Rows)[number] = row = new SheetRow();
                        row.Cells[column] = text;
                        break;
                    case "mergeCell" when Area(reader.GetAttribute("ref")) is { } merged:
                        content.Merged.Add(merged);
                        break;
                    case "autoFilter":
                        filter = Area(reader.GetAttribute("ref"));
                        break;
                    case "filterColumn" when filter is { } filtered:
                        content.Filtered.Add(filtered);
                        filter = null;
                        break;
                }
            }
        }

        // Rows and columns folded under a [+] are still announced on the sheet, so they count as visible.
        private static bool IsHidden(XmlReader reader) =>
            IsOn(reader.GetAttribute("hidden")) && reader.GetAttribute("outlineLevel") is null or "0";

        private static Area? Area(string? reference)
        {
            var parts = reference?.Split(':') ?? [];
            if (parts.Length is < 1 or > 2) return null;
            var (first, last) = (Cell(parts[0]), Cell(parts[^1]));
            return first is { } a && last is { } b ? new Area(a.Row, a.Column, b.Row, b.Column) : null;

            static (int Row, int Column)? Cell(string text)
            {
                var cleaned = text.Trim().Replace("$", string.Empty);
                var i = 0;
                while (i < cleaned.Length && char.IsAsciiLetter(cleaned[i])) i++;
                if (i == 0) return null;
                var column = XlsxReader.TryParseColumn(cleaned[..i]);
                return column >= 0 && int.TryParse(cleaned[i..], NumberStyles.None, CultureInfo.InvariantCulture, out var row) && row > 0
                    ? (row, column)
                    : null;
            }
        }

        private string CellText(XmlReader reader, SheetContent content)
        {
            if (reader.IsEmptyElement) return string.Empty;
            var type = reader.GetAttribute("t");
            var style = int.TryParse(reader.GetAttribute("s"), out var s) && s >= 0 && s < _styles.Count ? _styles[s] : null;
            var depth = reader.Depth;
            StringBuilder value = new(), formula = new();
            StringBuilder? into = null;
            SharedText? rich = null;
            while (reader.Read() && reader.Depth > depth)
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element when reader.LocalName == "is": rich = RichText(reader); break;
                    case XmlNodeType.Element: into = reader.IsEmptyElement ? null : reader.LocalName switch { "v" => value, "f" => formula, _ => null }; break;
                    case XmlNodeType.EndElement: into = null; break;
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace: into?.Append(reader.Value); break;
                }
            }

            var raw = value.ToString();
            if (type == "s") rich = int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < _shared.Count ? _shared[index] : null;
            var text = type switch
            {
                "s" or "inlineStr" => rich?.Text ?? string.Empty,
                "b" => raw.Trim() == "1" ? "TRUE" : "FALSE",
                "str" or "e" or "d" => raw,
                // Excel saves the result with the formula. A file that some tool wrote may not have it yet.
                _ when raw.Length == 0 => formula.Length > 0 ? "=" + formula : string.Empty,
                _ => Number(raw, style)
            };
            if (rich is { Struck: true }) content.Struck = true;
            if (style is not { Struck: true } || rich is { Rich: true } || text.Length == 0) return text;
            content.Struck = true;
            return string.Empty;
        }

        // ---- numbers as the sheet shows them ----

        private string Number(string raw, CellStyle? style)
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)) return raw;
            if (style is not null && ExcelWorkbook.IsDateFormat(style.FormatId, style.Format) && ExcelWorkbook.FormatDate(number, _date1904) is { } date) return date;
            var plain = Math.Abs(number) < 1e15 ? Math.Round((decimal)number, 10).ToString("0.##########", CultureInfo.InvariantCulture) : number.ToString("G15", CultureInfo.InvariantCulture);
            var format = style?.Format ?? style?.FormatId switch { 3 or 4 or (>= 37 and <= 40) => "#,##0", 9 or 10 => "0%", _ => null };
            return format is null || Math.Abs(number) >= 1e15 ? plain : Formatted((decimal)number, format) ?? plain;
        }

        /// <summary>
        /// Zero padding, thousands, percent and fixed words around the number ("F-"000, 0"桁"). Decimals are not rounded
        /// away. Null when the format is something else.
        /// </summary>
        private static string? Formatted(decimal number, string format)
        {
            StringBuilder before = new(), after = new();
            var digits = string.Empty;
            var percent = false;
            for (var i = 0; i < format.Length && format[i] != ';'; i++)
            {
                var c = format[i];
                var words = digits.Length == 0 ? before : after;
                switch (c)
                {
                    case '0' or '#' or '?' or '.' or ',':
                        if (after.Length > 0) return null; // Digits in groups, such as a postal code.
                        digits += c;
                        break;
                    case '"':
                        var quote = format.IndexOf('"', i + 1);
                        if (quote < 0) return null;
                        words.Append(format, i + 1, quote - i - 1);
                        i = quote;
                        break;
                    case '[':
                        var bracket = format.IndexOf(']', i + 1);
                        if (bracket < 0 || format[i + 1] is '<' or '>' or '=') return null;
                        // [$¥-411] is a currency sign, [Red] and the like are colours.
                        if (format[i + 1] == '$') words.Append(format[(i + 2)..bracket].Split('-')[0]);
                        i = bracket;
                        break;
                    case '\\': if (++i < format.Length) words.Append(format[i]); break;
                    case '_' or '*': i++; break;
                    case '%': percent = true; words.Append(c); break;
                    case 'E' or 'e' or '@' or 'G': return null;
                    default: words.Append(c); break;
                }
            }

            if (digits.Length == 0) return null;
            if (percent) number *= 100;
            var zeros = digits.Split('.')[0].Count(c => c == '0');
            var shown = Math.Round(Math.Abs(number), 10).ToString((digits.Contains(',') ? "#," : "") + new string('0', Math.Max(1, zeros)) + ".##########", CultureInfo.InvariantCulture);
            return (number < 0 ? "-" : "") + before + shown + after;
        }

        // ---- shapes ----

        private static void ReadShapes(XElement drawing, SheetContent content)
        {
            var shapes = new List<(int Row, int Column, long Y, long X, string Text)>();
            foreach (var anchor in drawing.Elements())
            {
                var from = Child(anchor, "from");
                _ = int.TryParse(Child(from, "row")?.Value, out var row);
                _ = int.TryParse(Child(from, "col")?.Value, out var column);
                Walk(anchor);

                void Walk(XElement element)
                {
                    foreach (var child in element.Elements())
                    {
                        switch (child.Name.LocalName)
                        {
                            case "sp":
                                if (IsOn(Attr(Named(child, "cNvPr").FirstOrDefault(), "hidden"))) break;
                                var text = ShapeText(Child(child, "txBody"), content);
                                var off = Named(child, "off").FirstOrDefault();
                                _ = long.TryParse(Attr(off, "y"), out var y);
                                _ = long.TryParse(Attr(off, "x"), out var x);
                                if (text.Length > 0) shapes.Add((row, column, y, x, text));
                                break;
                            case "pic" or "graphicFrame": content.Pictures++; break;
                            case "Fallback": break;
                            default: Walk(child); break;
                        }
                    }
                }
            }

            content.Shapes.AddRange(shapes.OrderBy(s => s.Row).ThenBy(s => s.Column).ThenBy(s => s.Y).ThenBy(s => s.X).Select(s => s.Text));
        }

        private static string ShapeText(XElement? body, SheetContent content)
        {
            var lines = new List<string>();
            foreach (var paragraph in body?.Elements().Where(e => e.Name.LocalName == "p") ?? [])
            {
                var line = new StringBuilder();
                foreach (var run in paragraph.Elements())
                {
                    if (run.Name.LocalName == "br") line.Append('\n');
                    if (Child(run, "t")?.Value is not { } text) continue;
                    if (Attr(Child(run, "rPr"), "strike") is null or "noStrike") line.Append(text);
                    else content.Struck = true;
                }

                lines.Add(line.ToString().TrimEnd());
            }

            return string.Join('\n', lines).Trim();
        }

        // ---- layout ----

        private string SheetText(SheetContent content)
        {
            var until = CarryMerged(content);
            var text = new StringBuilder();
            var block = new List<SheetRow>();
            var last = 0;
            foreach (var (number, row) in content.Rows)
            {
                // An empty row ends a block, unless a merged cell or hidden rows fill the gap.
                var expected = last + 1;
                while (expected < number && content.HiddenRows.Contains(expected)) expected++;
                if (block.Count > 0 && expected < number)
                {
                    AppendBlock(text, block);
                    text.Append('\n');
                    block.Clear();
                }

                block.Add(row);
                last = Math.Max(last, until.GetValueOrDefault(number, number));
            }

            AppendBlock(text, block);
            if (content.Shapes.Count > 0) text.Append($"\n{ShapesFollow}\n").AppendJoin('\n', content.Shapes).Append('\n');
            if (text.Length == 0) return string.Empty;
            if (content.LeftOut) text.Append(CellsAreHidden).Append('\n');
            if (content.Struck) text.Append(TextIsStruck).Append('\n');
            return text.ToString().Trim('\n');
        }

        /// <summary>Gives rows beside a tall merged cell its text, and returns where the tallest cell of each row ends.</summary>
        private Dictionary<int, int> CarryMerged(SheetContent content)
        {
            var until = new Dictionary<int, int>();
            foreach (var area in content.Merged.Where(m => m.LastRow > m.FirstRow))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!content.Rows.TryGetValue(area.FirstRow, out var top) || !top.Cells.TryGetValue(area.FirstColumn, out var text)) continue;
                until[area.FirstRow] = Math.Max(until.GetValueOrDefault(area.FirstRow), area.LastRow);
                for (var number = area.FirstRow + 1; number <= Math.Min(area.LastRow, area.FirstRow + MaxCarriedRows); number++)
                {
                    if (content.Rows.TryGetValue(number, out var row) && !row.Cells.ContainsKey(area.FirstColumn)) row.Carried[area.FirstColumn] = text;
                }
            }

            return until;
        }

        /// <summary>
        /// Rows without an empty one between them. On grid paper the columns say nothing, but the rows of a table start
        /// their cells in the same places: such rows keep their empty cells, all others are just their texts in a line.
        /// </summary>
        private static void AppendBlock(StringBuilder text, List<SheetRow> block)
        {
            for (var i = 0; i < block.Count; i++)
            {
                var columns = block[i].Columns();
                var last = i;
                for (var j = i + 1; columns.Count >= 3 && j < block.Count; j++)
                {
                    var next = block[j].Columns();
                    if (next.Count == 1) continue; // A line of text inside or under the table.
                    if (!next.IsSubsetOf(columns) && !columns.IsSubsetOf(next)) break;
                    columns.UnionWith(next);
                    last = j;
                }

                if (last == i)
                {
                    // The last cell is the text itself more often than not, so it keeps its lines.
                    var cells = block[i].Cells.Values.ToList();
                    text.AppendJoin('\t', cells.Select((c, n) => n == cells.Count - 1 ? c.Replace('\t', ' ') : OneLine(c))).Append('\n');
                    continue;
                }

                for (; i <= last; i++)
                {
                    var row = block[i];
                    var line = row.Columns().Count == 1 ? row.Cells.First().Value
                        : string.Join('\t', columns.Select(c => row.Cells.TryGetValue(c, out var own) ? OneLine(own)
                            : row.Carried.TryGetValue(c, out var above) && above.Length <= MaxCarriedText ? OneLine(above) : string.Empty)).TrimEnd('\t');
                    text.Append(line).Append('\n');
                }

                i--;
            }
        }

        private static string OneLine(string cell) =>
            cell.AsSpan().IndexOfAny('\n', '\r', '\t') < 0 ? cell
                : string.Join(' ', cell.Split(['\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
