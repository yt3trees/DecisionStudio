using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Decision.Core.Chat;

namespace Decision.Core.Work;

/// <summary>What Word and Excel files have in common: a zip of XML parts that point at each other.</summary>
public static partial class DocumentText
{
    private static readonly byte[] EncryptedPackageMarker = Encoding.Unicode.GetBytes("EncryptedPackage");

    /// <summary>The file may be open in Word or Excel. Problem is set when it is not a zip that can be read.</summary>
    private static FileStream OpenOffice(string path, out string? problem)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        problem = null;
        // A password-protected Office file is not a zip but an OLE container holding the encrypted package.
        Span<byte> magic = stackalloc byte[4];
        if (stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) == 4 && magic is [0xD0, 0xCF, 0x11, 0xE0])
        {
            // Scan in fixed chunks with a byte cap instead of allocating new byte[stream.Length].
            problem = ContainsBytes(stream, EncryptedPackageMarker, MaxUnzippedBytes) ? "locked" : "unreadable";
        }

        stream.Position = 0;
        return stream;
    }

    private static bool ContainsBytes(Stream stream, ReadOnlySpan<byte> needle, long maxBytes)
    {
        stream.Position = 0;
        const int chunkSize = 64 * 1024;
        var overlap = needle.Length - 1;
        var buffer = new byte[overlap + chunkSize];
        var carry = 0;
        var remaining = maxBytes;

        while (remaining > 0)
        {
            var toRead = (int)Math.Min(chunkSize, remaining);
            var read = stream.Read(buffer, carry, toRead);
            if (read == 0) return false;

            var window = buffer.AsSpan(0, carry + read);
            if (window.IndexOf(needle) >= 0) return true;

            remaining -= read;
            carry = Math.Min(overlap, window.Length);
            window[^carry..].CopyTo(buffer);
        }

        return false;
    }

    private sealed class TooLargeException() : IOException("The document is too large when unpacked.");

    private sealed class OfficeZip(ZipArchive zip, CancellationToken cancellationToken)
    {
        // The sizes written in a zip can lie, so what is actually unpacked is counted.
        private long _budget = MaxUnzippedBytes;

        public static XmlReader Reader(Stream stream) =>
            XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });

        /// <summary>The unpacked part. Reading past the budget throws TooLargeException.</summary>
        public Stream? Open(string name)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return zip.GetEntry(name) is { } entry ? new Counted(entry.Open(), this) : null;
        }

        public XElement? Load(string name)
        {
            using var unpacked = Open(name);
            if (unpacked is null) return null;
            using var buffer = new MemoryStream();
            unpacked.CopyTo(buffer);

            buffer.Position = 0;
            using var reader = Reader(buffer);
            // Checked before building the tree: walking it recurses, and a crafted depth would end the process.
            while (reader.Read()) CheckDepth(reader);

            buffer.Position = 0;
            using var again = Reader(buffer);
            return XDocument.Load(again, LoadOptions.PreserveWhitespace).Root;
        }

        public static void CheckDepth(XmlReader reader)
        {
            if (reader.Depth > MaxXmlDepth) throw new InvalidDataException("The document is nested too deeply.");
        }

        public List<(string Id, string Type, string Target)> Relations(string part)
        {
            var slash = part.LastIndexOf('/') + 1;
            var folder = part[..slash];
            var root = Load($"{folder}_rels/{part[slash..]}.rels");
            var result = new List<(string, string, string)>();
            foreach (var relation in root?.Elements() ?? [])
            {
                var target = relation.Attribute("Target")?.Value;
                var type = relation.Attribute("Type")?.Value;
                if (target is null || type is null || relation.Attribute("TargetMode")?.Value == "External") continue;
                result.Add((relation.Attribute("Id")?.Value ?? string.Empty, type[(type.LastIndexOf('/') + 1)..],
                    XlsxReader.NormalizePath(target.StartsWith('/') ? target : folder + target)));
            }

            return result;
        }

        private sealed class Counted(Stream inner, OfficeZip owner) : Stream
        {
            public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
            public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

            private int Count(int read) => (owner._budget -= read) < 0 ? throw new TooLargeException() : read;

            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
