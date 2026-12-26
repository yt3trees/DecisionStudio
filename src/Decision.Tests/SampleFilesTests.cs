using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Decision.Desktop;
using Xunit;

namespace Decision.Tests;

public sealed class SampleFilesTests : IDisposable
{
    private const string Old = "pipelines/Sample/old.pipeline.json";
    private const string Added = "pipelines/Sample/excel/added.pipeline.json";
    private const string Invoice = "samples/invoice-risk/inbox/inv-001.txt";
    private const string Master = "samples/invoice-risk/vendor-master.csv";
    private readonly string _root = Directory.CreateTempSubdirectory("samples-test-").FullName;

    private string PathOf(string name) => Path.Combine(_root, name);
    private string Text(string name) => File.ReadAllText(PathOf(name));

    private void Put(string name, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(name))!);
        File.WriteAllText(PathOf(name), text);
    }

    // "v1\n" and "v2\n" are the versions shipped before; the pack holds "new\n".
    private SampleFiles.Result Refresh(params string[] names)
    {
        var versions = new[] { "v1\n", "v2\n", "new\n" }.SelectMany(v => SampleFiles.BlobIds(Encoding.UTF8.GetBytes(v))).ToArray();
        using var pack = new MemoryStream();
        using (var zip = new ZipArchive(pack, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
            foreach (var name in names) Add(name, "new\n");
            Add(SampleFiles.KnownEntry, JsonSerializer.Serialize(new { files = names.ToDictionary(n => n, _ => versions), shipped = new[] { Old } }));
        }
        pack.Position = 0;
        return SampleFiles.Refresh(pack, _root);
    }

    [Fact]
    public void AddsMissingSamplesAndRefreshesOnlyUneditedOnes()
    {
        const string edited = "profiles/Sample/edited.decision.json", mine = "pipelines/mine.pipeline.json";
        Put(Old, "v1\r\n"); // Checked out on Windows with CRLF.
        Put(edited, "v1 with my change\n");
        Put(mine, "v1\n");
        var result = Refresh(Old, Added, edited, Invoice, Master);
        Assert.Empty(result.Errors);
        Assert.Equal(4, result.Changed);
        Assert.All(new[] { Old, Added, Invoice, Master }, name => Assert.Equal("new\n", Text(name)));
        Assert.Equal("v1 with my change\n", Text(edited));
        Assert.Equal("v1\n", Text(mine));
        Assert.Equal(0, Refresh(Old, Added, edited, Invoice, Master).Changed);
        Assert.Empty(Directory.GetFiles(_root, "*.update-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void KeepsDeletedSamplesDeleted()
    {
        Put("pipelines/Sample/other.pipeline.json", "x");
        Refresh(Old, Added); // Old came with every install, so its absence means it was deleted.
        Assert.False(File.Exists(PathOf(Old)));
        Assert.True(File.Exists(PathOf(Added)));
        File.Delete(PathOf(Added));
        Assert.Equal(1, Refresh(Old, Added, Master).Changed); // A sample that is new in a later version still arrives.
        Assert.False(File.Exists(PathOf(Added)));
        Assert.True(File.Exists(PathOf(Master)));
    }

    [Fact]
    public void AddsNothingWhenAllSamplesWereRemoved()
    {
        Put("pipelines/mine.pipeline.json", "x");
        Assert.Equal(0, Refresh(Old, Added, Invoice).Changed);
        Assert.Equal(0, Refresh(Old, Added, Invoice).Changed);
    }

    [Fact]
    public void DoesNotPutSampleDataIntoAnInboxInUse()
    {
        Put("pipelines/Sample/other.pipeline.json", "x");
        Put("samples/invoice-risk/inbox/real.txt", "real");
        Refresh(Invoice, Master);
        Assert.False(File.Exists(PathOf(Invoice)));
        Assert.True(File.Exists(PathOf(Master)));
    }

    [Fact]
    public void LockedSampleIsReportedAndRetried()
    {
        if (!OperatingSystem.IsWindows()) return;
        Put(Old, "v1\n");
        using (new FileStream(PathOf(Old), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = Refresh(Old, Added);
            Assert.Single(result.Errors);
            Assert.Equal(1, result.Changed);
        }
        Assert.Equal("v1\n", Text(Old));
        Assert.Equal(1, Refresh(Old, Added).Changed);
        Assert.Equal("new\n", Text(Old));
    }

    public void Dispose() => Directory.Delete(_root, true);
}
