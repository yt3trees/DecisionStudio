using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

try
{
    int separator = Array.IndexOf(args, "--");
    var options = Parse(separator < 0 ? args : args[..separator]);
    Apply(options, separator < 0 ? [] : args[(separator + 1)..]);
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "DecisionStudio-updater.log"), $"{DateTimeOffset.Now:O} {ex}{Environment.NewLine}"); } catch { }
    try
    {
        var tools = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DecisionStudio", "Updates", "Tools");
        if (Path.GetDirectoryName(Environment.ProcessPath)?.Equals(tools, StringComparison.OrdinalIgnoreCase) == true)
            File.WriteAllText(Path.Combine(tools, "failure.txt"), ex.Message);
    }
    catch (Exception logError) { Console.Error.WriteLine(logError.Message); }
    return 1;
}

static Dictionary<string, string> Parse(string[] args)
{
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    for (int i = 0; i < args.Length; i++)
    {
        string key = args[i];
        if (key == "--restart") { result.Add(key, "true"); continue; }
        if (key is not ("--package" or "--sha256" or "--install-dir" or "--parent-pid") || ++i >= args.Length)
            throw new ArgumentException("Invalid updater arguments.");
        result.Add(key, args[i]);
    }
    foreach (var key in new[] { "--package", "--sha256", "--install-dir", "--parent-pid" })
        if (!result.ContainsKey(key)) throw new ArgumentException($"Missing {key}.");
    return result;
}

static bool Allowed(string path)
{
    var parts = path.Split('/');
    if (parts.Length == 1)
        return new[] { "DecisionStudio.exe", "Decision.Cli.exe", "Decision.Mcp.exe", "Decision.Updater.exe" }.Contains(path, StringComparer.OrdinalIgnoreCase);
    return new[] { "wwwroot", "runtimes", "docs" }.Contains(parts[0], StringComparer.OrdinalIgnoreCase);
}

static void CheckParents(string root, string relative)
{
    var current = root;
    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Install directory is a reparse point.");
    foreach (var part in relative.Split('/'))
    {
        current = Path.Combine(current, part);
        if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Reparse point in destination: " + current);
    }
}

static void Apply(Dictionary<string, string> options, string[] restartArgs)
{
    string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options["--install-dir"]));
    string package = Path.GetFullPath(options["--package"]);
    if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
    using var input = File.OpenRead(package);
    var expected = Convert.FromHexString(options["--sha256"]);
    if (expected.Length != 32 || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(input), expected)) throw new InvalidDataException("Package hash mismatch.");
    input.Position = 0;
    using var mutex = new Mutex(false, @"Local\DecisionStudio.Updater." + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(root.ToUpperInvariant()))));
    if (!mutex.WaitOne(0)) throw new IOException("Another update is already running.");
    string staging = Path.Combine(Path.GetTempPath(), "DecisionStudio-staging-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(staging);
    var changed = new List<(string Destination, string? Backup)>();
    Process? launched = null;
    bool cleanup = true;
    try
    {
        using (var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                string name = entry.FullName.Replace('\\', '/');
                if (name.EndsWith('/')) continue;
                var parts = name.Split('/');
                if (parts.Any(p => p.Length == 0 || p == "." || p == ".." || p.Contains(':')) || Path.IsPathRooted(name)) throw new InvalidDataException("Invalid package path: " + name);
                if (!Allowed(name)) continue;
                if (!names.Add(name)) throw new InvalidDataException("Duplicate package path: " + name);
                if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000) throw new InvalidDataException("Symlink in package.");
                string target = Path.Combine(staging, "new", Path.Combine(parts));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target);
            }
            foreach (var required in new[] { "DecisionStudio.exe", "Decision.Cli.exe", "Decision.Mcp.exe", "Decision.Updater.exe" })
                if (!names.Contains(required)) throw new InvalidDataException("Package missing " + required);
        }
        int parentId = int.Parse(options["--parent-pid"]);
        try { using var parent = Process.GetProcessById(parentId); if (!parent.WaitForExit(60000)) throw new TimeoutException("Application did not exit."); } catch (ArgumentException) { }
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            bool busy = false;
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    if (process.Id == Environment.ProcessId) continue;
                    try
                    {
                        string? path = process.MainModule?.FileName;
                        if (path != null && Path.GetDirectoryName(path)?.Equals(root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) == true &&
                            new[] { "DecisionStudio.exe", "Decision.Cli.exe", "Decision.Mcp.exe", "Decision.Updater.exe" }.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)) busy = true;
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
                }
            }
            if (!busy) break;
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Decision Studio processes are still running.");
            Thread.Sleep(500);
        }
        foreach (string source in Directory.EnumerateFiles(Path.Combine(staging, "new"), "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(Path.Combine(staging, "new"), source).Replace('\\', '/');
            CheckParents(root, relative);
            string destination = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            string? backup = null;
            if (File.Exists(destination))
            {
                backup = Path.Combine(staging, "backup", relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(destination, backup);
            }
            string adjacent = destination + ".update-" + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(source, adjacent);
                File.Move(adjacent, destination, true);
                changed.Add((destination, backup));
            }
            finally { if (File.Exists(adjacent)) File.Delete(adjacent); }
        }
        if (options.ContainsKey("--restart"))
        {
            string eventName = @"Local\DecisionStudio.Update." + Guid.NewGuid().ToString("N");
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
            var start = new ProcessStartInfo(Path.Combine(root, "DecisionStudio.exe")) { UseShellExecute = false, WorkingDirectory = root };
            start.ArgumentList.Add("--update-handshake"); start.ArgumentList.Add(eventName);
            foreach (string arg in restartArgs) start.ArgumentList.Add(arg);
            launched = Process.Start(start) ?? throw new IOException("Could not restart application.");
            var startup = Stopwatch.StartNew();
            while (!ready.WaitOne(250))
            {
                if (launched.HasExited) throw new IOException("Updated application exited during startup.");
                if (startup.Elapsed > TimeSpan.FromSeconds(60))
                    throw new TimeoutException("Updated application did not report successful startup.");
            }
        }
    }
    catch
    {
        try { if (launched != null && !launched.HasExited) { launched.Kill(true); launched.WaitForExit(); } }
        catch (Exception error) { Console.Error.WriteLine("Could not stop failed application: " + error); }
        cleanup = false;
        var errors = new List<Exception>();
        foreach (var (destination, backup) in changed.AsEnumerable().Reverse())
        {
            try
            {
                if (backup == null) File.Delete(destination);
                else
                {
                    string adjacent = destination + ".rollback-" + Guid.NewGuid().ToString("N");
                    try { File.Copy(backup, adjacent); File.Move(adjacent, destination, true); }
                    finally { if (File.Exists(adjacent)) File.Delete(adjacent); }
                }
            }
            catch (Exception error) { errors.Add(error); }
        }
        if (errors.Count != 0) throw new AggregateException("Rollback failed; backups retained in " + staging, errors);
        cleanup = true;
        throw;
    }
    finally
    {
        launched?.Dispose();
        // Retain backups if rollback itself failed.
        if (cleanup)
            try { Directory.Delete(staging, true); } catch { }
    }
}
