using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Decision.Core.Chat;

public static class TextFileCodec
{
    static TextFileCodec()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>encoding is one of: "utf-8", "utf-8-bom", "utf-16le", "utf-16be", "shift_jis".</summary>
    public sealed record Decoded(string Text, string Encoding, string NewLine);

    public static Decoded Decode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        string name;
        string text;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            name = "utf-8-bom";
            text = new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            name = "utf-16le";
            text = new UnicodeEncoding(false, false).GetString(bytes, 2, bytes.Length - 2);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            name = "utf-16be";
            text = new UnicodeEncoding(true, false).GetString(bytes, 2, bytes.Length - 2);
        }
        else
        {
            try
            {
                text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
                name = "utf-8";
            }
            catch (DecoderFallbackException)
            {
                text = System.Text.Encoding.GetEncoding(932).GetString(bytes);
                name = "shift_jis";
            }
        }

        return new Decoded(text, name, DetectNewLine(text));
    }

    public static byte[] Encode(string text, string? encoding, string? newLine)
    {
        text ??= string.Empty;
        if (newLine is not null)
        {
            text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            if (newLine != "\n")
            {
                text = text.Replace("\n", newLine, StringComparison.Ordinal);
            }
        }

        switch ((encoding ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "utf-8-bom":
                return Combine([0xEF, 0xBB, 0xBF], new UTF8Encoding(false).GetBytes(text));
            case "utf-16le":
                return Combine([0xFF, 0xFE], new UnicodeEncoding(false, false).GetBytes(text));
            case "utf-16be":
                return Combine([0xFE, 0xFF], new UnicodeEncoding(true, false).GetBytes(text));
            case "shift_jis":
                return System.Text.Encoding.GetEncoding(932).GetBytes(text);
            default:
                return new UTF8Encoding(false).GetBytes(text);
        }
    }

    public static bool LooksBinary(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0)
        {
            return false;
        }

        var hasUtf16Bom = bytes.Length >= 2 &&
            ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF));
        if (hasUtf16Bom)
        {
            return false;
        }

        var sample = Math.Min(bytes.Length, 8192);
        var control = 0;
        for (var i = 0; i < sample; i++)
        {
            var b = bytes[i];
            if (b == 0)
            {
                return true;
            }

            if (b < 0x20 && b != '\t' && b != '\n' && b != '\r' && b != '\f' && b != 0x1B)
            {
                control++;
            }
        }

        return control * 100 > sample * 10;
    }

    private static string DetectNewLine(string text)
    {
        var crlf = 0;
        var lf = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                if (i > 0 && text[i - 1] == '\r')
                {
                    crlf++;
                }
                else
                {
                    lf++;
                }
            }
        }

        return crlf > lf ? "\r\n" : "\n";
    }

    private static byte[] Combine(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, r, 0, a.Length);
        Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
        return r;
    }
}

public static class XlsxReader
{
    private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    internal const long MaxUnzippedBytes = 50L * 1024 * 1024;
    internal const int MaxXmlDepth = 200;

    internal sealed class UnpackBudget(long limit = MaxUnzippedBytes)
    {
        private long _remaining = limit;

        public void CopyTo(Stream source, MemoryStream destination)
        {
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                _remaining -= read;
                if (_remaining < 0)
                {
                    throw new InvalidDataException("The xlsx file is too large when unpacked.");
                }

                destination.Write(buffer, 0, read);
            }
        }
    }

    public sealed record Sheet(string Name, IReadOnlyList<IReadOnlyList<string>> Rows, int TotalRows, int TotalColumns, bool Truncated);

    public static IReadOnlyList<Sheet> Read(Stream stream, int maxRowsPerSheet = 200, int maxColumns = 50)
    {
        ArgumentNullException.ThrowIfNull(stream);
        maxRowsPerSheet = Math.Max(0, maxRowsPerSheet);
        maxColumns = Math.Max(0, maxColumns);

        ZipArchive zip;
        try
        {
            zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("Not a valid xlsx file (not a zip archive).", ex);
        }

        using (zip)
        {
            var budget = new UnpackBudget();
            var workbookEntry = zip.GetEntry("xl/workbook.xml")
                ?? throw new InvalidDataException("Not a valid xlsx file (xl/workbook.xml not found).");

            var rels = new Dictionary<string, string>(StringComparer.Ordinal);
            var relsEntry = zip.GetEntry("xl/_rels/workbook.xml.rels");
            if (relsEntry is not null)
            {
                var doc = LoadXml(relsEntry, budget);
                foreach (var rel in doc.Descendants().Where(e => e.Name.LocalName == "Relationship"))
                {
                    var id = (string?)rel.Attribute("Id");
                    var target = (string?)rel.Attribute("Target");
                    if (id is not null && target is not null)
                    {
                        rels[id] = target;
                    }
                }
            }

            var shared = ReadSharedStrings(zip, budget);

            var result = new List<Sheet>();
            var wb = LoadXml(workbookEntry, budget);
            var index = 0;
            foreach (var s in wb.Descendants().Where(e => e.Name.LocalName == "sheet"))
            {
                index++;
                var name = (string?)s.Attribute("name") ?? $"Sheet{index}";
                var rid = (string?)s.Attribute(System.Xml.Linq.XName.Get("id", RelNs));
                string? path = null;
                if (rid is not null && rels.TryGetValue(rid, out var target))
                {
                    path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
                    path = NormalizePath(path);
                }

                path ??= $"xl/worksheets/sheet{index}.xml";
                var entry = zip.GetEntry(path);
                if (entry is null)
                {
                    result.Add(new Sheet(name, [], 0, 0, false));
                    continue;
                }

                result.Add(ReadSheet(entry, name, shared, maxRowsPerSheet, maxColumns, budget));
            }

            return result;
        }
    }

    internal static System.Xml.Linq.XDocument LoadXml(ZipArchiveEntry entry, UnpackBudget? budget = null)
    {
        budget ??= new UnpackBudget();
        using var buffer = new MemoryStream();
        using (var s = entry.Open())
        {
            budget.CopyTo(s, buffer);
        }

        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        try
        {
            buffer.Position = 0;
            using (var scan = XmlReader.Create(buffer, settings))
            {
                // Checked before building the XDocument tree so deeply nested XML cannot overflow the stack.
                while (scan.Read())
                {
                    if (scan.Depth > MaxXmlDepth)
                    {
                        throw new InvalidDataException($"XML in '{entry.FullName}' is nested too deeply.");
                    }
                }
            }

            buffer.Position = 0;
            using var xr = XmlReader.Create(buffer, settings);
            return System.Xml.Linq.XDocument.Load(xr);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"Invalid XML in '{entry.FullName}'.", ex);
        }
    }

    internal static string NormalizePath(string path)
    {
        var parts = new List<string>();
        foreach (var p in path.Split('/'))
        {
            if (p == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (p.Length > 0 && p != ".")
            {
                parts.Add(p);
            }
        }

        return string.Join('/', parts);
    }

    internal static List<string> ReadSharedStrings(ZipArchive zip, UnpackBudget? budget = null)
    {
        var list = new List<string>();
        var entry = zip.GetEntry("xl/sharedStrings.xml");
        if (entry is null)
        {
            return list;
        }

        var doc = LoadXml(entry, budget);
        foreach (var si in doc.Root?.Elements().Where(e => e.Name.LocalName == "si") ?? [])
        {
            list.Add(CollectText(si));
        }

        return list;
    }

    // Concatenates <t> in <si>/<is> (plain or rich-text runs), ignoring phonetic <rPh> text.
    private static string CollectText(System.Xml.Linq.XElement el)
    {
        var sb = new StringBuilder();
        foreach (var child in el.Elements())
        {
            switch (child.Name.LocalName)
            {
                case "t":
                    sb.Append(child.Value);
                    break;
                case "r":
                    foreach (var t in child.Elements().Where(x => x.Name.LocalName == "t"))
                    {
                        sb.Append(t.Value);
                    }

                    break;
            }
        }

        return sb.ToString();
    }

    private static Sheet ReadSheet(ZipArchiveEntry entry, string name, List<string> shared, int maxRows, int maxCols, UnpackBudget budget)
    {
        var doc = LoadXml(entry, budget);
        var rows = new SortedDictionary<int, SortedDictionary<int, string>>();
        var totalCols = 0;
        var nextRow = 0;
        var sheetData = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "sheetData");
        foreach (var row in sheetData?.Elements().Where(e => e.Name.LocalName == "row") ?? [])
        {
            var rAttr = (string?)row.Attribute("r");
            nextRow = int.TryParse(rAttr, NumberStyles.None, CultureInfo.InvariantCulture, out var rn) && rn > 0 ? rn : nextRow + 1;
            var nextCol = 0;
            foreach (var c in row.Elements().Where(e => e.Name.LocalName == "c"))
            {
                var cref = (string?)c.Attribute("r");
                var col = TryParseColumn(cref);
                col = col >= 0 ? col : nextCol;
                nextCol = col + 1;

                var value = CellValue(c, shared);
                if (value.Length == 0)
                {
                    continue;
                }

                if (!rows.TryGetValue(nextRow, out var cells))
                {
                    cells = new SortedDictionary<int, string>();
                    rows[nextRow] = cells;
                }

                cells[col] = value;
                totalCols = Math.Max(totalCols, col + 1);
            }
        }

        var totalRows = rows.Count == 0 ? 0 : rows.Keys.Max();
        var outRows = new List<IReadOnlyList<string>>();
        var lastRow = Math.Min(totalRows, maxRows);
        var colsOut = Math.Min(totalCols, maxCols);
        for (var r = 1; r <= lastRow; r++)
        {
            var arr = new string[colsOut];
            Array.Fill(arr, string.Empty);
            var used = 0;
            if (rows.TryGetValue(r, out var cells))
            {
                foreach (var (col, val) in cells)
                {
                    if (col < colsOut)
                    {
                        arr[col] = val;
                        used = Math.Max(used, col + 1);
                    }
                }
            }

            outRows.Add(used == arr.Length ? arr : arr.Take(used).ToArray());
        }

        var truncated = totalRows > lastRow || totalCols > colsOut;
        return new Sheet(name, outRows, totalRows, totalCols, truncated);
    }

    internal static string CellValue(System.Xml.Linq.XElement c, List<string> shared)
    {
        var type = (string?)c.Attribute("t");
        if (type == "inlineStr")
        {
            var isEl = c.Elements().FirstOrDefault(e => e.Name.LocalName == "is");
            return isEl is null ? string.Empty : CollectText(isEl);
        }

        var v = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? string.Empty;
        switch (type)
        {
            case "s":
                return int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var idx) && idx >= 0 && idx < shared.Count
                    ? shared[idx]
                    : string.Empty;
            case "b":
                return v.Trim() switch { "1" => "TRUE", "0" => "FALSE", "" => string.Empty, var other => other };
            default:
                return v;
        }
    }

    internal static int TryParseColumn(string? cellRef)
    {
        if (string.IsNullOrEmpty(cellRef))
        {
            return -1;
        }

        var n = 0;
        var i = 0;
        for (; i < cellRef.Length; i++)
        {
            var ch = char.ToUpperInvariant(cellRef[i]);
            if (ch < 'A' || ch > 'Z')
            {
                break;
            }

            n = (n * 26) + (ch - 'A' + 1);
        }

        return i == 0 ? -1 : n - 1;
    }
}
