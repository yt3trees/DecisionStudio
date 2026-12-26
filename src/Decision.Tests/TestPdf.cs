using System.Text;

namespace Decision.Tests;

/// <summary>The smallest PDF that carries Japanese: a Type0 font without a file, read through its ToUnicode map.</summary>
internal static class TestPdf
{
    public sealed record Line(double X, double Y, string Text);

    public static string Write(string folder, string name, IReadOnlyList<Line> page, bool encrypted = false) =>
        Save(folder, name, [page], encrypted);

    public static string WritePages(string folder, string name, params IReadOnlyList<Line>[] pages) => Save(folder, name, pages, false);

    private static string Save(string folder, string name, IReadOnlyList<Line>[] pages, bool encrypted)
    {
        static string Hex(string text) => string.Concat(text.Select(c => ((int)c).ToString("X4")));
        static string Stream(string content) => $"<< /Length {content.Length} >>\nstream\n{content}\nendstream";

        var used = pages.SelectMany(p => p).SelectMany(l => l.Text).Distinct().ToList();
        var cmap = "/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapType 2 def\n1 begincodespacerange <0000> <FFFF> endcodespacerange\n"
            + string.Concat(used.Chunk(100).Select(c => $"{c.Length} beginbfchar\n{string.Concat(c.Select(x => $"<{Hex($"{x}")}> <{Hex($"{x}")}>\n"))}endbfchar\n"))
            + "endcmap end end";

        // 1 catalog, 2 pages, 3 font, 4 descendant font, 5 descriptor, 6 ToUnicode, then a page and its content each.
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages /Kids [{string.Join(' ', pages.Select((_, i) => $"{7 + i * 2} 0 R"))}] /Count {pages.Length} >>",
            "<< /Type /Font /Subtype /Type0 /BaseFont /Test /Encoding /Identity-H /DescendantFonts [4 0 R] /ToUnicode 6 0 R >>",
            "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Test /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor 5 0 R /DW 1000 /W [32 126 500] >>",
            "<< /Type /FontDescriptor /FontName /Test /Flags 4 /FontBBox [0 -200 1000 900] /ItalicAngle 0 /Ascent 880 /Descent -120 /CapHeight 700 /StemV 80 >>",
            Stream(cmap)
        };
        foreach (var page in pages)
        {
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents {objects.Count + 2} 0 R >>");
            objects.Add(Stream(string.Concat(page.Select(l => FormattableString.Invariant($"BT /F1 10 Tf 1 0 0 1 {l.X} {l.Y} Tm <{Hex(l.Text)}> Tj ET\n")))));
        }

        var trailer = string.Empty;
        if (encrypted)
        {
            var key = new string('A', 64);
            objects.Add($"<< /Filter /Standard /V 1 /R 2 /O <{key}> /U <{key}> /P -4 >>");
            trailer = $"/Encrypt {objects.Count} 0 R /ID [<00112233445566778899AABBCCDDEEFF> <00112233445566778899AABBCCDDEEFF>]";
        }

        // Everything is ASCII, so character counts are byte offsets.
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var table = pdf.Length;
        pdf.Append($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R {trailer} >>\nstartxref\n{table}\n%%EOF\n");

        var path = Path.Combine(folder, name);
        File.WriteAllText(path, pdf.ToString(), Encoding.ASCII);
        return path;
    }
}
