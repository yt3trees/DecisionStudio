using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Decision.Core.Work;

/// <summary>Word (.docx, .docm) without a library: the parts of the zip that hold text.</summary>
public static partial class DocumentText
{
    private static DocumentTextResult ReadWord(string path, CancellationToken cancellationToken)
    {
        using var stream = File.OpenRead(path);
        // A password-protected Word file is not a zip but an OLE container holding the encrypted package.
        Span<byte> magic = stackalloc byte[4];
        if (stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) == 4 && magic is [0xD0, 0xCF, 0x11, 0xE0])
        {
            var bytes = File.ReadAllBytes(path);
            var locked = bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes("EncryptedPackage")) >= 0;
            return new(string.Empty, Problem: locked ? "locked" : "unreadable");
        }

        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var package = new WordPackage(zip, cancellationToken);
        return Finish(package.Text(), null, truncated: false);
    }

    private sealed class WordPackage(ZipArchive zip, CancellationToken cancellationToken)
    {
        // The sizes written in a zip can lie, so what is actually unpacked is counted.
        private long _budget = MaxUnzippedBytes;
        private readonly Dictionary<string, XElement> _abstractNumbers = [];
        private readonly Dictionary<string, (string Abstract, XElement Num)> _numbers = [];
        private readonly Dictionary<string, XElement> _styles = [];
        private readonly Dictionary<string, int[]> _counters = [];
        private readonly HashSet<string> _restarted = [];
        private readonly List<string> _footnoteOrder = [];

        private XElement? Load(string name)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = zip.GetEntry(name);
            if (entry is null) return null;
            using var unpacked = entry.Open();
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = unpacked.Read(chunk)) > 0)
            {
                if ((_budget -= read) < 0) throw new InvalidDataException("The document is too large when unpacked.");
                buffer.Write(chunk, 0, read);
            }

            buffer.Position = 0;
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(buffer, settings);
            // Checked before building the tree: walking it recurses, and a crafted depth would end the process.
            while (reader.Read())
            {
                if (reader.Depth > MaxXmlDepth) throw new InvalidDataException("The document is nested too deeply.");
            }

            buffer.Position = 0;
            using var again = XmlReader.Create(buffer, settings);
            return XDocument.Load(again, LoadOptions.PreserveWhitespace).Root;
        }

        private List<(string Type, string Target)> Relations(string part)
        {
            var slash = part.LastIndexOf('/') + 1;
            var folder = part[..slash];
            var root = Load($"{folder}_rels/{part[slash..]}.rels");
            var result = new List<(string, string)>();
            foreach (var relation in root?.Elements() ?? [])
            {
                var target = relation.Attribute("Target")?.Value;
                var type = relation.Attribute("Type")?.Value;
                if (target is null || type is null || relation.Attribute("TargetMode")?.Value == "External") continue;
                result.Add((type[(type.LastIndexOf('/') + 1)..], target.StartsWith('/') ? target[1..] : folder + target));
            }

            return result;
        }

        public string Text()
        {
            var main = Relations(string.Empty).FirstOrDefault(r => r.Type == "officeDocument").Target ?? "word/document.xml";
            var body = Child(Load(main) ?? throw new InvalidDataException("No document inside."), "body")
                ?? throw new InvalidDataException("No document body.");
            var relations = Relations(main);
            string? Part(string type) => relations.FirstOrDefault(r => r.Type == type).Target;

            if (Part("numbering") is { } numbering && Load(numbering) is { } numbers)
            {
                foreach (var a in Children(numbers, "abstractNum")) _abstractNumbers[Attr(a, "abstractNumId") ?? ""] = a;
                foreach (var n in Children(numbers, "num")) _numbers[Attr(n, "numId") ?? ""] = (Val(Child(n, "abstractNumId")) ?? "", n);
            }

            if (Part("styles") is { } styles && Load(styles) is { } styleRoot)
            {
                foreach (var s in Children(styleRoot, "style")) _styles[Attr(s, "styleId") ?? ""] = s;
            }

            var headers = new List<string>();
            var footers = new List<string>();
            foreach (var (type, target) in relations)
            {
                if (type is not ("header" or "footer") || Load(target) is not { } part) continue;
                var text = Blocks(part).Trim();
                // Each section repeats them (first page, even pages): once is enough.
                if (text.Length > 0 && !headers.Contains(text) && !footers.Contains(text)) (type == "header" ? headers : footers).Add(text);
            }

            var all = new StringBuilder();
            foreach (var header in headers) all.Append(header).Append('\n');
            all.Append(Blocks(body));

            foreach (var (type, mark) in new[] { ("footnotes", ""), ("endnotes", "*") })
            {
                if (Part(type) is not { } name || Load(name) is not { } notes) continue;
                foreach (var note in notes.Elements())
                {
                    if (Attr(note, "type") is "separator" or "continuationSeparator") continue;
                    var text = Blocks(note).Trim();
                    var at = _footnoteOrder.IndexOf(mark + Attr(note, "id"));
                    if (text.Length > 0) all.Append($"[{mark}{(at < 0 ? Attr(note, "id") : NoteNumber(at, mark))}] {text}\n");
                }
            }

            foreach (var footer in footers) all.Append(footer).Append('\n');
            return all.ToString();
        }

        private int NoteNumber(int at, string mark) => _footnoteOrder.Take(at + 1).Count(n => n.StartsWith('*') == (mark == "*"));

        private static bool IsWord(XElement element) =>
            element.Name.NamespaceName.Contains("wordprocessingml", StringComparison.Ordinal);

        private static IEnumerable<XElement> Children(XElement element, string name) =>
            element.Elements().Where(e => e.Name.LocalName == name && IsWord(e));

        private static XElement? Child(XElement? element, string name) => element is null ? null : Children(element, name).FirstOrDefault();

        private static string? Attr(XElement? element, string name) =>
            element?.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;

        private static string? Val(XElement? element) => Attr(element, "val");

        /// <summary>Paragraphs and tables, one line each. Content controls and the like are looked through.</summary>
        private string Blocks(XElement container)
        {
            var result = new StringBuilder();
            Walk(container);
            return result.ToString();

            void Walk(XElement element)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var child in element.Elements())
                {
                    switch (child.Name.LocalName)
                    {
                        case "p": result.Append(Paragraph(child)).Append('\n'); break;
                        case "tbl": Table(child, result); break;
                        case "del" or "moveFrom" or "Fallback" or "sectPr" or "tblPr": break;
                        default: Walk(child); break;
                    }
                }
            }
        }

        private void Table(XElement table, StringBuilder result)
        {
            foreach (var row in Rows(table, "tr"))
            {
                var cells = Rows(row, "tc").Select(cell => string.Join(' ', Blocks(cell)
                    .Split(['\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
                if (Child(Child(row, "trPr"), "del") is null) result.AppendJoin('\t', cells).Append('\n');
            }
        }

        // Rows and cells can be wrapped in content controls or insertions.
        private static IEnumerable<XElement> Rows(XElement element, string name) =>
            element.Elements().SelectMany(child => child.Name.LocalName switch
            {
                var n when n == name => [child],
                "sdt" or "sdtContent" or "ins" or "moveTo" or "customXml" => Rows(child, name),
                _ => []
            });

        private string Paragraph(XElement paragraph)
        {
            var text = new StringBuilder();
            var boxes = new StringBuilder();
            Walk(paragraph);
            var line = text.ToString();
            if (line.Trim().Length > 0) line = Marker(Child(paragraph, "pPr")) + line;
            return boxes.Length == 0 ? line : line + "\n" + boxes.ToString().TrimEnd('\n');

            void Walk(XElement element)
            {
                foreach (var child in element.Elements())
                {
                    switch (child.Name.LocalName)
                    {
                        case "t" when IsWord(child) || child.Name.NamespaceName.EndsWith("/math", StringComparison.Ordinal):
                            text.Append(child.Value);
                            break;
                        case "tab": text.Append('\t'); break;
                        case "br" or "cr": text.Append('\n'); break;
                        case "noBreakHyphen": text.Append('-'); break;
                        case "footnoteReference": Note(child, ""); break;
                        case "endnoteReference": Note(child, "*"); break;
                        case "txbxContent": boxes.Append(Blocks(child)); break;
                        // Deleted text is not part of the document, and properties hold tab stops, not tabs.
                        case "del" or "moveFrom" or "Fallback" or "pPr" or "rPr": break;
                        default: Walk(child); break;
                    }
                }
            }

            void Note(XElement reference, string mark)
            {
                _footnoteOrder.Add(mark + Attr(reference, "id"));
                text.Append($"[{mark}{NoteNumber(_footnoteOrder.Count - 1, mark)}]");
            }
        }

        /// <summary>The list number or bullet Word draws itself. Contracts often number their articles only this way.</summary>
        private string Marker(XElement? properties)
        {
            var numbering = Child(properties, "numPr");
            var numId = Val(Child(numbering, "numId"));
            var level = Val(Child(numbering, "ilvl"));
            var styleId = Val(Child(properties, "pStyle"));
            for (var depth = 0; styleId is not null && depth < 10 && _styles.TryGetValue(styleId, out var style); depth++)
            {
                var inherited = Child(Child(style, "pPr"), "numPr");
                numId ??= Val(Child(inherited, "numId"));
                level ??= Val(Child(inherited, "ilvl"));
                styleId = Val(Child(style, "basedOn"));
            }

            if (numId is null || !_numbers.TryGetValue(numId, out var number) || !_abstractNumbers.TryGetValue(number.Abstract, out var definition)) return string.Empty;
            var index = int.TryParse(level, out var l) ? Math.Clamp(l, 0, 8) : 0;
            var levels = Enumerable.Range(0, 9).Select(i => Children(definition, "lvl").FirstOrDefault(x => Attr(x, "ilvl") == i.ToString())).ToArray();
            int Start(int i) => int.TryParse(Val(Child(levels[i], "start")), out var s) ? s : 1;

            if (!_counters.TryGetValue(number.Abstract, out var counters))
            {
                _counters[number.Abstract] = counters = Enumerable.Range(0, 9).Select(i => Start(i) - 1).ToArray();
            }

            if (_restarted.Add(numId))
            {
                foreach (var restart in Children(number.Num, "lvlOverride"))
                {
                    if (int.TryParse(Attr(restart, "ilvl"), out var i) && i is >= 0 and < 9 && int.TryParse(Val(Child(restart, "startOverride")), out var from))
                    {
                        counters[i] = from - 1;
                    }
                }
            }

            counters[index]++;
            for (var i = index + 1; i < 9; i++) counters[i] = Start(i) - 1;

            var format = Val(Child(levels[index], "numFmt"));
            if (format == "none") return string.Empty;
            var indent = new string(' ', index * 2);
            if (format == "bullet") return indent + "- ";
            var marker = Val(Child(levels[index], "lvlText")) ?? $"%{index + 1}.";
            for (var i = 0; i <= index; i++)
            {
                marker = marker.Replace($"%{i + 1}", Format(Math.Max(counters[i], Start(i)), Val(Child(levels[i], "numFmt"))));
            }

            return indent + marker + " ";
        }

        private static string Format(int n, string? format) => format switch
        {
            "decimalFullWidth" => string.Concat(n.ToString().Select(c => (char)(c - '0' + '０'))),
            "lowerLetter" when n is >= 1 and <= 26 => ((char)('a' + n - 1)).ToString(),
            "upperLetter" when n is >= 1 and <= 26 => ((char)('A' + n - 1)).ToString(),
            "lowerRoman" => Roman(n).ToLowerInvariant(),
            "upperRoman" => Roman(n),
            "aiueoFullWidth" when n is >= 1 and <= 46 => "アイウエオカキクケコサシスセソタチツテトナニヌネノハヒフヘホマミムメモヤユヨラリルレロワヲン"[n - 1].ToString(),
            "decimalEnclosedCircle" when n is >= 1 and <= 20 => ((char)('①' + n - 1)).ToString(),
            _ => n.ToString()
        };

        private static string Roman(int n)
        {
            if (n is < 1 or > 3999) return n.ToString();
            var result = new StringBuilder();
            foreach (var (value, letters) in new[] { (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I") })
            {
                for (; n >= value; n -= value) result.Append(letters);
            }

            return result.ToString();
        }
    }
}
