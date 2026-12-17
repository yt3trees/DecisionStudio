using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Decision.Core.Engine;

public sealed class ScriptRunOutput
{
    public bool Success { get; init; }
    public int ExitCode { get; init; }
    public List<Dictionary<string, object?>> Records { get; init; } = [];
    public List<string> Logs { get; init; } = [];
    public long DurationMs { get; init; }
    public string? Stdout { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed class ScriptExecutionService
{
    private const int DefaultTimeoutSec = 60;

    public async Task<ScriptRunOutput> RunPreprocessAsync(
        string engine,
        string script,
        string? inputFolder = null,
        IReadOnlyList<string>? inputFiles = null,
        IReadOnlyList<Dictionary<string, object?>>? inputRecords = null,
        int timeoutSec = DefaultTimeoutSec,
        CancellationToken cancellationToken = default)
    {
        return await RunScriptAsync(
            engine,
            script,
            inputFolder,
            inputFiles,
            inputRecords,
            expectRecords: true,
            timeoutSec,
            cancellationToken);
    }

    public async Task<ScriptRunOutput> RunPostActionAsync(
        string engine,
        string script,
        IReadOnlyList<Dictionary<string, object?>> records,
        int timeoutSec = DefaultTimeoutSec,
        CancellationToken cancellationToken = default)
    {
        return await RunScriptAsync(
            engine,
            script,
            inputFolder: null,
            inputFiles: null,
            inputRecords: records,
            expectRecords: false,
            timeoutSec,
            cancellationToken);
    }

    private static async Task<ScriptRunOutput> RunScriptAsync(
        string engine,
        string script,
        string? inputFolder,
        IReadOnlyList<string>? inputFiles,
        IReadOnlyList<Dictionary<string, object?>>? inputRecords,
        bool expectRecords,
        int timeoutSec,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var clampedTimeout = Math.Clamp(timeoutSec <= 0 ? DefaultTimeoutSec : timeoutSec, 5, 300);
        var normalizedEngine = (engine ?? "powershell").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(script))
        {
            return new ScriptRunOutput
            {
                Success = false,
                ExitCode = -1,
                ErrorMessage = "Script content is empty.",
                DurationMs = 0
            };
        }

        var workDir = Path.Combine(Path.GetTempPath(), "decision-script-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            var outJsonPath = Path.Combine(workDir, "out.json");
            var inputFilesJsonPath = Path.Combine(workDir, "input-files.json");
            var inputRecordsJsonPath = Path.Combine(workDir, "input-records.json");

            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            await File.WriteAllTextAsync(
                inputFilesJsonPath,
                JsonSerializer.Serialize(inputFiles ?? []),
                utf8NoBom,
                cancellationToken);
            await File.WriteAllTextAsync(
                inputRecordsJsonPath,
                JsonSerializer.Serialize(inputRecords ?? []),
                utf8NoBom,
                cancellationToken);

            var (executable, arguments) = await PrepareCommandAsync(
                normalizedEngine,
                script,
                workDir,
                inputFolder,
                inputFilesJsonPath,
                inputRecordsJsonPath,
                outJsonPath,
                expectRecords,
                cancellationToken);

            var psi = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                WorkingDirectory = !string.IsNullOrWhiteSpace(inputFolder) && Directory.Exists(inputFolder)
                    ? inputFolder
                    : workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            psi.Environment["DECISION_INPUT_FOLDER"] = inputFolder ?? string.Empty;
            psi.Environment["DECISION_INPUT_FILES_JSON"] = inputFilesJsonPath;
            psi.Environment["DECISION_INPUT_RECORDS_JSON"] = inputRecordsJsonPath;
            psi.Environment["DECISION_OUT_JSON"] = outJsonPath;
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            using var process = new Process { StartInfo = psi };
            var stdoutBuilder = new StringBuilder();
            var stderrBuilder = new StringBuilder();
            var logs = new List<string>();
            var logLock = new object();

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (logLock)
                {
                    stdoutBuilder.AppendLine(e.Data);
                    if (logs.Count < 300)
                    {
                        logs.Add(e.Data);
                    }
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (logLock)
                {
                    stderrBuilder.AppendLine(e.Data);
                    if (logs.Count < 300)
                    {
                        logs.Add("[stderr] " + e.Data);
                    }
                }
            };

            if (!process.Start())
            {
                return new ScriptRunOutput
                {
                    Success = false,
                    ExitCode = -1,
                    ErrorMessage = $"Failed to start {executable}.",
                    DurationMs = sw.ElapsedMilliseconds
                };
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(clampedTimeout));

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                sw.Stop();
                var reason = cancellationToken.IsCancellationRequested
                    ? "Script execution cancelled."
                    : $"Script timed out after {clampedTimeout} seconds.";
                return new ScriptRunOutput
                {
                    Success = false,
                    ExitCode = -1,
                    Logs = logs,
                    DurationMs = sw.ElapsedMilliseconds,
                    ErrorMessage = reason
                };
            }

            // Ensure async stdout/stderr event handlers finish flushing
            process.WaitForExit();
            sw.Stop();

            var stdoutText = stdoutBuilder.ToString().Trim();
            var stderrText = stderrBuilder.ToString().Trim();
            if (process.ExitCode != 0)
            {
                var errMsg = !string.IsNullOrWhiteSpace(stderrText)
                    ? stderrText
                    : $"Script exited with code {process.ExitCode}.";
                return new ScriptRunOutput
                {
                    Success = false,
                    ExitCode = process.ExitCode,
                    Logs = logs,
                    Stdout = stdoutText,
                    DurationMs = sw.ElapsedMilliseconds,
                    ErrorMessage = errMsg
                };
            }

            List<Dictionary<string, object?>> parsedRecords = [];
            if (File.Exists(outJsonPath))
            {
                var jsonText = (await File.ReadAllTextAsync(outJsonPath, Encoding.UTF8)).Trim();
                if (!string.IsNullOrWhiteSpace(jsonText))
                {
                    parsedRecords = ParseRecordsFromJson(jsonText);
                }
            }
            else if (expectRecords && !string.IsNullOrWhiteSpace(stdoutText))
            {
                if (TryParseRecordsFromJson(stdoutText, out var stdoutRecords))
                {
                    parsedRecords = stdoutRecords;
                }
            }

            return new ScriptRunOutput
            {
                Success = true,
                ExitCode = 0,
                Records = parsedRecords,
                Logs = logs,
                Stdout = stdoutText,
                DurationMs = sw.ElapsedMilliseconds
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ScriptRunOutput
            {
                Success = false,
                ExitCode = -1,
                DurationMs = sw.ElapsedMilliseconds,
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }
    }

    private static async Task<(string Executable, string Arguments)> PrepareCommandAsync(
        string engine,
        string script,
        string workDir,
        string? inputFolder,
        string inputFilesJsonPath,
        string inputRecordsJsonPath,
        string outJsonPath,
        bool expectRecords,
        CancellationToken cancellationToken)
    {
        if (engine == "python")
        {
            var pyPath = Path.Combine(workDir, "run.py");
            var userPyPath = Path.Combine(workDir, "user_script.py");
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            await File.WriteAllTextAsync(userPyPath, script, utf8NoBom, cancellationToken);

            var wrapperPy = $$"""
import json, os, sys
InputFolder = os.environ.get("DECISION_INPUT_FOLDER", "")
with open(os.environ["DECISION_INPUT_FILES_JSON"], "r", encoding="utf-8") as _f:
    InputFiles = json.load(_f)
with open(os.environ["DECISION_INPUT_RECORDS_JSON"], "r", encoding="utf-8") as _f:
    InputRecords = json.load(_f)
Records = InputRecords
Record = InputRecords[0] if len(InputRecords) > 0 else {}
output_records = None
_ns = {
    "__name__": "__main__",
    "InputFolder": InputFolder,
    "InputFiles": InputFiles,
    "InputRecords": InputRecords,
    "Records": Records,
    "Record": Record,
    "output_records": None,
}
with open(r"{{userPyPath.Replace("\\", "\\\\")}}", "r", encoding="utf-8") as _uf:
    _code = _uf.read()
exec(compile(_code, "user_script.py", "exec"), _ns)
_res = _ns.get("output_records")
if _res is not None:
    with open(os.environ["DECISION_OUT_JSON"], "w", encoding="utf-8") as _of:
        json.dump(_res, _of, ensure_ascii=False)
""";
            await File.WriteAllTextAsync(pyPath, wrapperPy, utf8NoBom, cancellationToken);
            var pyExe = ResolvePythonExecutable();
            return (pyExe, $"\"{pyPath}\"");
        }

        // PowerShell / pwsh: write UTF-8 WITH BOM so Windows PowerShell 5.1 reads Japanese literals properly.
        var psPath = Path.Combine(workDir, "run.ps1");
        var psUtf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var escapedFolder = (inputFolder ?? string.Empty).Replace("'", "''");
        var escapedFilesJson = inputFilesJsonPath.Replace("'", "''");
        var escapedRecordsJson = inputRecordsJsonPath.Replace("'", "''");
        var escapedOutJson = outJsonPath.Replace("'", "''");

        var captureBlock = expectRecords
            ? $$"""
$__decision_output = @(& {
{{script}}
})
if ($null -eq $__decision_output) { $__decision_output = @() }
$__decision_json = ConvertTo-Json -InputObject $__decision_output -Depth 10 -Compress
[System.IO.File]::WriteAllText('{{escapedOutJson}}', $__decision_json, [System.Text.UTF8Encoding]::new($false))
"""
            : $$"""
& {
{{script}}
}
""";

        var wrapperPs = $$"""
$ErrorActionPreference = 'Stop'
try {
    [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
} catch {}

$InputFolder = '{{escapedFolder}}'
$InputFiles = @()
if (Test-Path '{{escapedFilesJson}}') {
    $__fRaw = [System.IO.File]::ReadAllText('{{escapedFilesJson}}', [System.Text.UTF8Encoding]::new($false))
    if ($__fRaw -and $__fRaw.Trim() -ne '[]') {
        $__fParsed = $__fRaw | ConvertFrom-Json
        if ($__fParsed -is [System.Array]) { $InputFiles = $__fParsed }
        elseif ($null -ne $__fParsed) { $InputFiles = @($__fParsed) }
    }
}
$InputRecords = @()
if (Test-Path '{{escapedRecordsJson}}') {
    $__rRaw = [System.IO.File]::ReadAllText('{{escapedRecordsJson}}', [System.Text.UTF8Encoding]::new($false))
    if ($__rRaw -and $__rRaw.Trim() -ne '[]') {
        $__rParsed = $__rRaw | ConvertFrom-Json
        if ($__rParsed -is [System.Array]) { $InputRecords = $__rParsed }
        elseif ($null -ne $__rParsed) { $InputRecords = @($__rParsed) }
    }
}
$Records = $InputRecords
$Record = if ($InputRecords.Count -gt 0) { $InputRecords[0] } else { $null }

{{captureBlock}}
""";

        await File.WriteAllTextAsync(psPath, wrapperPs, psUtf8Bom, cancellationToken);
        var psExe = ResolvePowerShellExecutable(engine);
        return (psExe, $"-NoProfile -ExecutionPolicy Bypass -File \"{psPath}\"");
    }

    private static string ResolvePowerShellExecutable(string engine)
    {
        if (engine == "pwsh")
        {
            return FindExecutableOnPath(["pwsh.exe", "pwsh", "powershell.exe"]) ?? "pwsh";
        }

        if (OperatingSystem.IsWindows())
        {
            return FindExecutableOnPath(["powershell.exe", "pwsh.exe", "pwsh"]) ?? "powershell.exe";
        }

        return FindExecutableOnPath(["pwsh", "powershell"]) ?? "pwsh";
    }

    private static string ResolvePythonExecutable()
    {
        return FindExecutableOnPath(["python.exe", "python", "python3.exe", "python3", "py.exe"]) ?? "python";
    }

    private static string? FindExecutableOnPath(string[] candidates)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var candidate in candidates)
        {
            foreach (var dir in dirs)
            {
                try
                {
                    var full = Path.Combine(dir.Trim('"'), candidate);
                    if (File.Exists(full))
                    {
                        return full;
                    }
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }

        return null;
    }

    public static bool TryParseRecordsFromJson(string jsonText, out List<Dictionary<string, object?>> records)
    {
        try
        {
            records = ParseRecordsFromJson(jsonText);
            return true;
        }
        catch
        {
            records = [];
            return false;
        }
    }

    public static List<Dictionary<string, object?>> ParseRecordsFromJson(string jsonText)
    {
        using var doc = JsonDocument.Parse(jsonText);
        return ExtractRecordsFromElement(doc.RootElement);
    }

    private static List<Dictionary<string, object?>> ExtractRecordsFromElement(JsonElement root)
    {
        var records = new List<Dictionary<string, object?>>();

        if (root.ValueKind == JsonValueKind.Array)
        {
            var arr = root.EnumerateArray().ToList();
            if (arr.Count == 1 && arr[0].ValueKind == JsonValueKind.String)
            {
                var maybeJson = arr[0].GetString()?.Trim();
                if (!string.IsNullOrEmpty(maybeJson) && (maybeJson.StartsWith('[') || maybeJson.StartsWith('{')))
                {
                    try
                    {
                        using var inner = JsonDocument.Parse(maybeJson);
                        return ExtractRecordsFromElement(inner.RootElement);
                    }
                    catch
                    {
                        // Not JSON, treat as primitive string record below.
                    }
                }
            }

            foreach (var item in arr)
            {
                AppendItem(records, item);
            }

            return records;
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            AppendItem(records, root);
            return records;
        }

        if (root.ValueKind == JsonValueKind.String)
        {
            var maybeJson = root.GetString()?.Trim();
            if (!string.IsNullOrEmpty(maybeJson) && (maybeJson.StartsWith('[') || maybeJson.StartsWith('{')))
            {
                try
                {
                    using var inner = JsonDocument.Parse(maybeJson);
                    return ExtractRecordsFromElement(inner.RootElement);
                }
                catch
                {
                    // Fall through.
                }
            }
        }

        if (root.ValueKind != JsonValueKind.Null && root.ValueKind != JsonValueKind.Undefined)
        {
            records.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["value"] = RecordTemplateRenderer.UnwrapJsonElement(root)
            });
        }

        return records;
    }

    private static void AppendItem(List<Dictionary<string, object?>> records, JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Object)
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in item.EnumerateObject())
            {
                dict[prop.Name] = RecordTemplateRenderer.UnwrapJsonElement(prop.Value);
            }

            records.Add(dict);
        }
        else if (item.ValueKind != JsonValueKind.Null && item.ValueKind != JsonValueKind.Undefined)
        {
            records.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["value"] = RecordTemplateRenderer.UnwrapJsonElement(item)
            });
        }
    }
}
