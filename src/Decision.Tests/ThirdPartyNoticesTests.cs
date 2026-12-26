using System.Xml.Linq;
using Xunit;

namespace Decision.Tests;

public sealed class ThirdPartyNoticesTests
{
    /// <summary>Adding or updating a package that ships must update THIRD-PARTY-NOTICES.txt too.</summary>
    [Fact]
    public void EveryShippedPackageIsListedWithItsVersion()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "THIRD-PARTY-NOTICES.txt"))) root = root.Parent!;
        var notices = File.ReadAllText(Path.Combine(root.FullName, "THIRD-PARTY-NOTICES.txt"));

        var packages = Directory.GetDirectories(Path.Combine(root.FullName, "src"))
            .Where(d => !d.EndsWith("Tests", StringComparison.Ordinal))
            .SelectMany(d => Directory.GetFiles(d, "*.csproj"))
            .SelectMany(f => XDocument.Load(f).Descendants("PackageReference"))
            .Select(p => $"{p.Attribute("Include")!.Value} {p.Attribute("Version")!.Value}")
            .ToList();

        Assert.NotEmpty(packages);
        Assert.All(packages, p => Assert.Contains($"- {p} ", notices));
    }
}
