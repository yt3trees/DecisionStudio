using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using Xunit;

public class UpdaterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdatePreservesUserFilesAndRollsBackFailedRestart(bool restart)
    {
        string dir = Path.Combine(Path.GetTempPath(), "updater-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string install = Path.Combine(dir, "install"); Directory.CreateDirectory(install);
            string[] names = ["DecisionStudio.exe", "Decision.Cli.exe", "Decision.Mcp.exe", "Decision.Updater.exe"];
            foreach (string name in names) File.WriteAllText(Path.Combine(install, name), "original");
            Directory.CreateDirectory(Path.Combine(install, "profiles"));
            File.WriteAllText(Path.Combine(install, "profiles", "user.json"), "user");
            string zip = Path.Combine(dir, "update.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                foreach (string name in names) { using var writer = new StreamWriter(archive.CreateEntry(name).Open()); writer.Write("new"); }
                using var writer2 = new StreamWriter(archive.CreateEntry("profiles/user.json").Open()); writer2.Write("overwrite");
            }
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardError = true };
            foreach (string arg in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(typeof(UpdaterTests).Assembly.Location, ".runtimeconfig.json"), System.Reflection.Assembly.Load("Decision.Updater").Location, "--package", zip, "--sha256", Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zip))), "--install-dir", install, "--parent-pid", "2147483647" }) start.ArgumentList.Add(arg);
            if (restart) start.ArgumentList.Add("--restart");
            using var process = Process.Start(start)!;
            process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(30000));
            if (restart) Assert.NotEqual(0, process.ExitCode); else Assert.Equal(0, process.ExitCode);
            foreach (string name in names) Assert.Equal(restart ? "original" : "new", File.ReadAllText(Path.Combine(install, name)));
            Assert.Equal("user", File.ReadAllText(Path.Combine(install, "profiles", "user.json")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void LockedDestinationRollsBackEarlierFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Combine(Path.GetTempPath(), "updater-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string install = Path.Combine(dir, "install"); Directory.CreateDirectory(install);
            string[] names = ["DecisionStudio.exe", "Decision.Cli.exe", "Decision.Mcp.exe", "Decision.Updater.exe"];
            foreach (string name in names) File.WriteAllText(Path.Combine(install, name), "original");
            string zip = Path.Combine(dir, "update.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
                foreach (string name in names) { using var writer = new StreamWriter(archive.CreateEntry(name).Open()); writer.Write("new"); }
            using (var locked = new FileStream(Path.Combine(install, names[2]), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardError = true };
                foreach (string arg in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(typeof(UpdaterTests).Assembly.Location, ".runtimeconfig.json"), System.Reflection.Assembly.Load("Decision.Updater").Location, "--package", zip, "--sha256", Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zip))), "--install-dir", install, "--parent-pid", "2147483647" }) start.ArgumentList.Add(arg);
                using var process = Process.Start(start)!;
                process.StandardError.ReadToEnd();
                Assert.True(process.WaitForExit(30000));
                Assert.NotEqual(0, process.ExitCode);
            }
            foreach (string name in names) Assert.Equal("original", File.ReadAllText(Path.Combine(install, name)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsBadHashOrTraversalWithoutChangingInstallation(bool traversal)
    {
        string dir = Path.Combine(Path.GetTempPath(), "updater-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string install = Path.Combine(dir, "install"); Directory.CreateDirectory(install);
            string original = Path.Combine(install, "DecisionStudio.exe"); File.WriteAllText(original, "original");
            string zip = Path.Combine(dir, "update.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry(traversal ? "../outside" : "DecisionStudio.exe").Open());
                writer.Write("replacement");
            }
            string hash = traversal ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zip))) : new string('0', 64);
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardError = true };
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add("--runtimeconfig");
            start.ArgumentList.Add(Path.ChangeExtension(typeof(UpdaterTests).Assembly.Location, ".runtimeconfig.json"));
            start.ArgumentList.Add(System.Reflection.Assembly.Load("Decision.Updater").Location);
            foreach (string arg in new[] { "--package", zip, "--sha256", hash, "--install-dir", install, "--parent-pid", "2147483647" }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            string error = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(30000), "Updater timed out");
            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains(traversal ? "Invalid package path" : "hash mismatch", error);
            Assert.Equal("original", File.ReadAllText(original));
            Assert.False(File.Exists(Path.Combine(dir, "outside")));
        }
        finally { Directory.Delete(dir, true); }
    }
}
