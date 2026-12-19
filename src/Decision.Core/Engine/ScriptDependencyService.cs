using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Decision.Core.Engine;

/// <summary>A module or package that a pipeline script needs (PowerShell module or Python package).</summary>
public sealed class ScriptDependency
{
    /// <summary>Name to install: PowerShell module name or pip package name.</summary>
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;

    /// <summary>Name used in the script: module name or Python import name.</summary>
    [JsonPropertyName("module")] public string Module { get; set; } = string.Empty;

    /// <summary>"powershell-module" or "python-package".</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;

    /// <summary>What in the script pointed at it, e.g. "Import-Module", "Import-Excel", "import".</summary>
    [JsonPropertyName("detectedBy")] public string DetectedBy { get; set; } = string.Empty;

    /// <summary>null when the check could not run.</summary>
    [JsonPropertyName("installed")] public bool? Installed { get; set; }

    [JsonPropertyName("version")] public string? Version { get; set; }

    /// <summary>Command the install button runs, for display.</summary>
    [JsonPropertyName("installCommand")] public string InstallCommand { get; set; } = string.Empty;
}

public sealed class ScriptDependencyCheckResult
{
    [JsonPropertyName("engine")] public string Engine { get; set; } = "powershell";
    [JsonPropertyName("dependencies")] public List<ScriptDependency> Dependencies { get; set; } = [];
    [JsonPropertyName("missingCount")] public int MissingCount => Dependencies.Count(d => d.Installed == false);
    [JsonPropertyName("errorMessage")] public string? ErrorMessage { get; set; }
    [JsonPropertyName("durationMs")] public long DurationMs { get; set; }
}

public sealed class ScriptDependencyInstallResult
{
    [JsonPropertyName("success")] public bool Success { get; set; }
    [JsonPropertyName("exitCode")] public int ExitCode { get; set; }
    [JsonPropertyName("output")] public string Output { get; set; } = string.Empty;
    [JsonPropertyName("errorMessage")] public string? ErrorMessage { get; set; }
    [JsonPropertyName("durationMs")] public long DurationMs { get; set; }
    [JsonPropertyName("dependency")] public ScriptDependency? Dependency { get; set; }
}

/// <summary>
/// Finds the PowerShell modules / Python packages a pipeline script uses, checks whether they are
/// installed for the engine that runs the script, and installs a missing one for the current user
/// (Install-Module -Scope CurrentUser / python -m pip install).
/// </summary>
public sealed class ScriptDependencyService
{
    public const string PowerShellModuleKind = "powershell-module";
    public const string PythonPackageKind = "python-package";

    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private static readonly Regex SafeName = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]{0,99}$", RegexOptions.Compiled);

    private static readonly Regex PsImportModule = new(
        @"^\s*(?:Import-Module|ipmo)\s+(?:-Name\s+)?['""]?(?<name>[A-Za-z][\w.\-]*)",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private static readonly Regex PsRequires = new(
        @"^\s*#Requires\s+-Modules?\s+(?<list>.+)$",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private static readonly Regex PyImport = new(
        @"^[ \t]*import[ \t]+(?<list>[A-Za-z_][\w., \t]*)",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex PyFromImport = new(
        @"^[ \t]*from[ \t]+(?<name>[A-Za-z_]\w*)[\w.]*[ \t]+import\b",
        RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>Cmdlets that only exist in a gallery module, so using them means the module is needed.</summary>
    private static readonly (string Cmdlet, string Module)[] KnownCmdlets =
    [
        ("Import-Excel", "ImportExcel"),
        ("Export-Excel", "ImportExcel"),
        ("Open-ExcelPackage", "ImportExcel"),
        ("Close-ExcelPackage", "ImportExcel"),
        ("Get-ExcelSheetInfo", "ImportExcel"),
        ("Get-ExcelFileSummary", "ImportExcel"),
        ("ConvertFrom-ExcelSheet", "ImportExcel"),
        ("Invoke-Sqlcmd", "SqlServer"),
        ("ConvertFrom-Yaml", "powershell-yaml"),
        ("ConvertTo-Yaml", "powershell-yaml"),
    ];

    /// <summary>Python import names whose pip package has a different name.</summary>
    private static readonly Dictionary<string, string> PipNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["yaml"] = "PyYAML",
        ["PIL"] = "Pillow",
        ["cv2"] = "opencv-python",
        ["sklearn"] = "scikit-learn",
        ["docx"] = "python-docx",
        ["pptx"] = "python-pptx",
        ["bs4"] = "beautifulsoup4",
        ["dateutil"] = "python-dateutil",
        ["dotenv"] = "python-dotenv",
        ["fitz"] = "PyMuPDF",
        ["win32com"] = "pywin32",
        ["Crypto"] = "pycryptodome",
    };

    private readonly ConcurrentDictionary<string, (ScriptDependency Dep, DateTime At)> _cache = new(StringComparer.OrdinalIgnoreCase);

    public static string NormalizeEngine(string? engine)
    {
        var e = (engine ?? "powershell").Trim().ToLowerInvariant();
        return e is "python" or "pwsh" ? e : "powershell";
    }

    /// <summary>Lists the modules / packages the script refers to, without checking them.</summary>
    public static List<ScriptDependency> Detect(string? engine, string? script)
    {
        var eng = NormalizeEngine(engine);
        var text = script ?? string.Empty;
        var found = new List<ScriptDependency>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string module, string name, string kind, string detectedBy)
        {
            if (!SafeName.IsMatch(name) || !seen.Add(name)) return;
            found.Add(new ScriptDependency
            {
                Module = module,
                Name = name,
                Kind = kind,
                DetectedBy = detectedBy,
                InstallCommand = kind == PythonPackageKind
                    ? $"python -m pip install {name}"
                    : $"Install-Module {name} -Scope CurrentUser"
            });
        }

        if (eng == "python")
        {
            foreach (Match m in PyImport.Matches(text))
            {
                foreach (var part in m.Groups["list"].Value.Split(','))
                {
                    var mod = part.Trim().Split([' ', '\t', '.'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (!string.IsNullOrEmpty(mod)) Add(mod, PipNames.GetValueOrDefault(mod, mod), PythonPackageKind, "import");
                }
            }
            foreach (Match m in PyFromImport.Matches(text))
            {
                var mod = m.Groups["name"].Value;
                Add(mod, PipNames.GetValueOrDefault(mod, mod), PythonPackageKind, "import");
            }
            return found;
        }

        foreach (Match m in PsRequires.Matches(text))
        {
            foreach (var part in m.Groups["list"].Value.Split(','))
            {
                var name = part.Trim().Trim('\'', '"');
                if (!IsBuiltInPsModule(name)) Add(name, name, PowerShellModuleKind, "#Requires");
            }
        }
        foreach (Match m in PsImportModule.Matches(text))
        {
            var name = m.Groups["name"].Value;
            if (!IsBuiltInPsModule(name)) Add(name, name, PowerShellModuleKind, "Import-Module");
        }
        foreach (var (cmdlet, module) in KnownCmdlets)
        {
            if (Regex.IsMatch(text, $@"(?<![\w-]){Regex.Escape(cmdlet)}(?![\w-])", RegexOptions.IgnoreCase))
            {
                Add(module, module, PowerShellModuleKind, cmdlet);
            }
        }
        return found;
    }

    private static bool IsBuiltInPsModule(string name) =>
        name.StartsWith("Microsoft.PowerShell.", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Microsoft.WSMan.Management", StringComparison.OrdinalIgnoreCase)
        || name.Equals("PSReadLine", StringComparison.OrdinalIgnoreCase)
        || name.Equals("PackageManagement", StringComparison.OrdinalIgnoreCase)
        || name.Equals("PowerShellGet", StringComparison.OrdinalIgnoreCase)
        || name.Equals("CimCmdlets", StringComparison.OrdinalIgnoreCase);

    /// <summary>Finds the script's dependencies and checks whether each is installed for the engine.</summary>
    public async Task<ScriptDependencyCheckResult> CheckAsync(string? engine, string? script, bool refresh = false, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var eng = NormalizeEngine(engine);
        var deps = Detect(eng, script);
        var result = new ScriptDependencyCheckResult { Engine = eng };

        var toCheck = new List<ScriptDependency>();
        foreach (var d in deps)
        {
            if (!refresh && _cache.TryGetValue(CacheKey(eng, d.Module), out var hit) && DateTime.UtcNow - hit.At < CacheTtl)
            {
                d.Installed = hit.Dep.Installed;
                d.Version = hit.Dep.Version;
                if (hit.Dep.Kind == "stdlib") continue;
                result.Dependencies.Add(d);
            }
            else
            {
                toCheck.Add(d);
            }
        }

        if (toCheck.Count > 0)
        {
            try
            {
                var checkedDeps = eng == "python"
                    ? await CheckPythonAsync(toCheck, ct)
                    : await CheckPowerShellAsync(eng, toCheck, ct);
                result.Dependencies.AddRange(checkedDeps);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.ErrorMessage = ex.Message;
                result.Dependencies.AddRange(toCheck);
            }
        }

        // Keep the order in which the script mentions them.
        var order = deps.Select((d, i) => (d.Name, i)).ToDictionary(x => x.Name, x => x.i, StringComparer.OrdinalIgnoreCase);
        result.Dependencies = result.Dependencies.OrderBy(d => order.GetValueOrDefault(d.Name, int.MaxValue)).ToList();
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    /// <summary>Installs one module / package for the current user with the engine that runs the script.</summary>
    public async Task<ScriptDependencyInstallResult> InstallAsync(string? engine, string? name, int timeoutSec = 300, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var eng = NormalizeEngine(engine);
        var pkg = (name ?? string.Empty).Trim();
        if (!SafeName.IsMatch(pkg))
        {
            return new ScriptDependencyInstallResult { Success = false, ExitCode = -1, ErrorMessage = $"Invalid module or package name: '{pkg}'." };
        }

        (int ExitCode, string Stdout, string Stderr) run;
        if (eng == "python")
        {
            run = await RunAsync(ScriptExecutionService.ResolvePythonExecutable(),
                ["-m", "pip", "install", "--disable-pip-version-check", pkg], null, timeoutSec, ct);
        }
        else
        {
            var ps = $$"""
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
if (-not (Get-PackageProvider -ListAvailable -Name NuGet -ErrorAction SilentlyContinue)) {
    Install-PackageProvider -Name NuGet -MinimumVersion 2.8.5.201 -Scope CurrentUser -Force | Out-Null
}
try {
    Install-Module -Name '{{pkg}}' -Scope CurrentUser -Repository PSGallery -Force -AllowClobber
    $m = Get-Module -ListAvailable -Name '{{pkg}}' | Sort-Object Version -Descending | Select-Object -First 1
    if ($m) { "Installed $($m.Name) $($m.Version) to $($m.ModuleBase)" } else { throw "Install-Module finished but '{{pkg}}' was not found." }
} catch {
    # Write the error as plain text: a redirected error stream comes back as CLIXML.
    [Console]::Out.WriteLine("ERROR: " + $_.Exception.Message)
    exit 1
}
""";
            run = await RunPowerShellAsync(eng, ps, timeoutSec, ct);
        }

        var stderr = ReadableStderr(run.Stderr);
        var output = string.Join("\n", new[] { run.Stdout.Trim(), stderr }.Where(s => s.Length > 0));
        var errorLine = run.Stdout.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("ERROR: ", StringComparison.Ordinal));
        var result = new ScriptDependencyInstallResult
        {
            Success = run.ExitCode == 0,
            ExitCode = run.ExitCode,
            Output = output,
            ErrorMessage = run.ExitCode == 0
                ? null
                : errorLine is not null ? errorLine["ERROR: ".Length..]
                : stderr.Length > 0 ? stderr
                : $"Exit code {run.ExitCode}."
        };

        // Re-check so the GUI shows the real state.
        foreach (var key in _cache.Keys.Where(k => k.StartsWith(eng + "|", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            _cache.TryRemove(key, out _);
        }
        var probeScript = eng == "python" ? $"import {ModuleForPackage(pkg)}" : $"Import-Module {pkg}";
        var after = await CheckAsync(eng, probeScript, refresh: true, ct);
        result.Dependency = after.Dependencies.FirstOrDefault();
        if (result.Success && result.Dependency?.Installed == false)
        {
            result.Success = false;
            result.ErrorMessage = $"'{pkg}' was installed but the {eng} engine still cannot find it.";
        }
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    private static string ModuleForPackage(string pkg)
    {
        var hit = PipNames.FirstOrDefault(kv => string.Equals(kv.Value, pkg, StringComparison.OrdinalIgnoreCase));
        return hit.Key ?? pkg.Replace('-', '_');
    }

    /// <summary>Windows PowerShell returns a redirected error stream as CLIXML: keep only the message text.</summary>
    public static string ReadableStderr(string stderr)
    {
        var text = (stderr ?? string.Empty).Trim();
        if (!text.StartsWith("#< CLIXML", StringComparison.Ordinal)) return text;
        var parts = Regex.Matches(text, @"<S S=""Error"">(?<t>.*?)</S>", RegexOptions.Singleline)
            .Select(m => System.Net.WebUtility.HtmlDecode(m.Groups["t"].Value)
                .Replace("_x000D_", string.Empty).Replace("_x000A_", "\n"));
        return string.Join(string.Empty, parts).Trim();
    }

    private static string CacheKey(string engine, string module) => engine + "|" + module;

    private async Task<List<ScriptDependency>> CheckPowerShellAsync(string engine, List<ScriptDependency> deps, CancellationToken ct)
    {
        var names = string.Join(", ", deps.Select(d => "'" + d.Name + "'"));
        var ps = $$"""
$ProgressPreference = 'SilentlyContinue'
$out = @(foreach ($n in @({{names}})) {
    $m = Get-Module -ListAvailable -Name $n | Sort-Object Version -Descending | Select-Object -First 1
    [PSCustomObject]@{ name = $n; installed = [bool]$m; version = $(if ($m) { [string]$m.Version } else { $null }) }
})
ConvertTo-Json -InputObject $out -Compress
""";
        var run = await RunPowerShellAsync(engine, ps, 60, ct);
        var json = LastJsonLine(run.Stdout) ?? throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(run.Stderr) ? "Module check returned no result." : run.Stderr.Trim());
        using var doc = JsonDocument.Parse(json);
        var byName = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray() : new[] { doc.RootElement }.AsEnumerable())
        {
            if (el.TryGetProperty("name", out var n)) byName[n.GetString() ?? string.Empty] = el.Clone();
        }
        foreach (var d in deps)
        {
            if (byName.TryGetValue(d.Name, out var el))
            {
                d.Installed = el.TryGetProperty("installed", out var i) && i.ValueKind == JsonValueKind.True;
                d.Version = el.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                _cache[CacheKey(engine, d.Module)] = (Copy(d), DateTime.UtcNow);
            }
        }
        return deps;
    }

    private async Task<List<ScriptDependency>> CheckPythonAsync(List<ScriptDependency> deps, CancellationToken ct)
    {
        const string checker = """
import json, sys, importlib.util, sysconfig
try:
    import importlib.metadata as md
except Exception:
    md = None
items = json.loads(sys.argv[1])
std = set(getattr(sys, "stdlib_module_names", ())) | set(sys.builtin_module_names)
stdpath = (sysconfig.get_paths().get("stdlib") or "").lower()
out = []
for it in items:
    m = it["module"]
    try:
        spec = importlib.util.find_spec(m)
    except Exception:
        spec = None
    origin = (getattr(spec, "origin", None) or "").lower()
    is_std = m in std or (spec is not None and stdpath and origin.startswith(stdpath) and "site-packages" not in origin)
    ver = None
    if spec is not None and not is_std and md is not None:
        try:
            ver = md.version(it["package"])
        except Exception:
            pass
    out.append({"module": m, "stdlib": bool(is_std), "installed": spec is not None, "version": ver})
print(json.dumps(out))
""";
        var arg = JsonSerializer.Serialize(deps.Select(d => new { module = d.Module, package = d.Name }));
        var run = await RunAsync(ScriptExecutionService.ResolvePythonExecutable(), ["-c", checker, arg], null, 60, ct);
        var json = LastJsonLine(run.Stdout) ?? throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(run.Stderr) ? "Python package check returned no result." : run.Stderr.Trim());
        using var doc = JsonDocument.Parse(json);
        var result = new List<ScriptDependency>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var module = el.GetProperty("module").GetString() ?? string.Empty;
            var d = deps.FirstOrDefault(x => x.Module == module);
            if (d is null) continue;
            d.Installed = el.TryGetProperty("installed", out var i) && i.ValueKind == JsonValueKind.True;
            d.Version = el.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var isStd = el.TryGetProperty("stdlib", out var s) && s.ValueKind == JsonValueKind.True;
            var cached = Copy(d);
            if (isStd) cached.Kind = "stdlib";
            _cache[CacheKey("python", d.Module)] = (cached, DateTime.UtcNow);
            if (!isStd) result.Add(d);
        }
        return result;
    }

    private static ScriptDependency Copy(ScriptDependency d) => new()
    {
        Name = d.Name, Module = d.Module, Kind = d.Kind, DetectedBy = d.DetectedBy,
        Installed = d.Installed, Version = d.Version, InstallCommand = d.InstallCommand
    };

    private static string? LastJsonLine(string stdout) =>
        stdout.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('[') || l.StartsWith('{'));

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunPowerShellAsync(string engine, string script, int timeoutSec, CancellationToken ct)
    {
        var prelude = "try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch {}\n";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(prelude + script));
        return RunAsync(ScriptExecutionService.ResolvePowerShellExecutable(engine),
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded], null, timeoutSec, ct);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        string exe, IEnumerable<string> args, string? workDir, int timeoutSec, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workDir ?? Path.GetTempPath()
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PIP_NO_INPUT"] = "1";

        using var process = new Process { StartInfo = psi };
        if (!process.Start()) throw new InvalidOperationException($"Failed to start {exe}.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSec, 5, 900)));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            return (-1, await SafeRead(stdoutTask), $"Timed out after {timeoutSec} s.");
        }
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task<string> SafeRead(Task<string> t)
    {
        try { return await t; } catch { return string.Empty; }
    }
}
