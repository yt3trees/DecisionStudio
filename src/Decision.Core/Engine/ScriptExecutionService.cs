using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Decision.Core.Models;

namespace Decision.Core.Engine;

public sealed record ScriptSyntaxError(int Line, int Column, string Message);

public sealed class ScriptSyntaxCheckResult
{
    public bool Valid { get; init; }
    public List<ScriptSyntaxError> Errors { get; init; } = [];
    public long DurationMs { get; init; }
    public string? ErrorMessage { get; init; }
}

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

    /// <summary>
    /// Escapes text for a PowerShell single-quoted string. PowerShell also ends such a string at the typographic
    /// quotes U+2018 to U+201B (e.g. a folder named "O’Brien"), so each of them is doubled as well.
    /// </summary>
    internal static string PsQuoteEscape(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            if (ch == '\'' || (ch >= (char)0x2018 && ch <= (char)0x201B)) sb.Append(ch);
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Set around a run to see each line a script prints while it is still running (the streamed run shows them).
    /// Called from the process's output threads.
    /// </summary>
    public static readonly AsyncLocal<Action<string>?> LiveOutput = new();

    public async Task<ScriptRunOutput> RunPreprocessAsync(
        string engine,
        string script,
        string? inputFolder = null,
        IReadOnlyList<string>? inputFiles = null,
        IReadOnlyList<Dictionary<string, object?>>? inputRecords = null,
        int timeoutSec = DefaultTimeoutSec,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        IReadOnlyCollection<string>? secretValues = null)
    {
        return await RunScriptAsync(
            engine,
            script,
            inputFolder,
            inputFiles,
            inputRecords,
            expectRecords: true,
            timeoutSec,
            cancellationToken,
            environmentVariables,
            secretValues);
    }

    public async Task<ScriptRunOutput> RunPostActionAsync(
        string engine,
        string script,
        IReadOnlyList<Dictionary<string, object?>> records,
        int timeoutSec = DefaultTimeoutSec,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        IReadOnlyCollection<string>? secretValues = null)
    {
        return await RunScriptAsync(
            engine,
            script,
            inputFolder: null,
            inputFiles: null,
            inputRecords: records,
            expectRecords: false,
            timeoutSec,
            cancellationToken,
            environmentVariables,
            secretValues);
    }

    public async Task<ScriptSyntaxCheckResult> CheckSyntaxAsync(
        string engine,
        string script,
        int timeoutSec = 15,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var normalizedEngine = (engine ?? "powershell").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(script))
        {
            return new ScriptSyntaxCheckResult
            {
                Valid = false,
                Errors = [new ScriptSyntaxError(1, 1, "Script content is empty.")],
                DurationMs = 0,
                ErrorMessage = "Script content is empty."
            };
        }

        var workDir = Path.Combine(Path.GetTempPath(), "decision-syntax-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var executable = string.Empty;
        try
        {
            var outJsonPath = Path.Combine(workDir, "errors.json");
            string arguments;

            if (normalizedEngine == "python")
            {
                var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                var targetPath = Path.Combine(workDir, "target.py");
                var checkerPath = Path.Combine(workDir, "check.py");
                await File.WriteAllTextAsync(targetPath, script, utf8NoBom, cancellationToken);
                var pyChecker = $$"""
import ast, json
errs = []
with open(r"{{targetPath.Replace("\\", "\\\\")}}", "r", encoding="utf-8") as _f:
    _src = _f.read()
try:
    ast.parse(_src, filename="script.py")
except SyntaxError as e:
    errs.append({"line": int(e.lineno or 1), "column": int(e.offset or 1), "message": str(e.msg or e)})
with open(r"{{outJsonPath.Replace("\\", "\\\\")}}", "w", encoding="utf-8") as _of:
    json.dump(errs, _of, ensure_ascii=False)
""";
                await File.WriteAllTextAsync(checkerPath, pyChecker, utf8NoBom, cancellationToken);
                executable = ResolvePythonExecutable();
                arguments = $"\"{checkerPath}\"";
            }
            else
            {
                var psUtf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
                var targetPath = Path.Combine(workDir, "target.ps1");
                var checkerPath = Path.Combine(workDir, "check.ps1");
                await File.WriteAllTextAsync(targetPath, script, psUtf8Bom, cancellationToken);
                var escapedTarget = PsQuoteEscape(targetPath);
                var escapedOut = PsQuoteEscape(outJsonPath);
                var psChecker = $$"""
$ErrorActionPreference = 'Stop'
try {
    [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
} catch {}
$tokens = $null
$parseErrors = $null
[void][System.Management.Automation.Language.Parser]::ParseFile('{{escapedTarget}}', [ref]$tokens, [ref]$parseErrors)
$list = @()
if ($parseErrors) {
    foreach ($e in $parseErrors) {
        $list += [PSCustomObject]@{
            line = [int]$e.Extent.StartLineNumber
            column = [int]$e.Extent.StartColumnNumber
            message = [string]$e.Message
        }
    }
}
$json = ConvertTo-Json -InputObject $list -Depth 4 -Compress
[System.IO.File]::WriteAllText('{{escapedOut}}', $json, [System.Text.UTF8Encoding]::new($false))
""";
                await File.WriteAllTextAsync(checkerPath, psChecker, psUtf8Bom, cancellationToken);
                executable = ResolvePowerShellExecutable(normalizedEngine);
                arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{checkerPath}\"";
            }

            var psi = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            using var process = new Process { StartInfo = psi };
            var stderrBuilder = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderrBuilder.AppendLine(e.Data); };
            if (!process.Start())
            {
                sw.Stop();
                return new ScriptSyntaxCheckResult
                {
                    Valid = false,
                    DurationMs = sw.ElapsedMilliseconds,
                    ErrorMessage = FormatStartError(executable, normalizedEngine)
                };
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSec, 5, 60)));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                sw.Stop();
                return new ScriptSyntaxCheckResult
                {
                    Valid = false,
                    DurationMs = sw.ElapsedMilliseconds,
                    ErrorMessage = "Syntax check timed out."
                };
            }
            process.WaitForExit();
            sw.Stop();

            if (!File.Exists(outJsonPath))
            {
                var err = stderrBuilder.ToString().Trim();
                return new ScriptSyntaxCheckResult
                {
                    Valid = false,
                    DurationMs = sw.ElapsedMilliseconds,
                    ErrorMessage = string.IsNullOrWhiteSpace(err) ? $"Syntax checker exited with code {process.ExitCode}." : err
                };
            }

            var jsonText = (await File.ReadAllTextAsync(outJsonPath, Encoding.UTF8)).Trim();
            var errors = new List<ScriptSyntaxError>();
            if (!string.IsNullOrWhiteSpace(jsonText) && jsonText != "null")
            {
                using var doc = JsonDocument.Parse(jsonText);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        errors.Add(ParseSyntaxErrorElement(el));
                    }
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    errors.Add(ParseSyntaxErrorElement(doc.RootElement));
                }
            }

            return new ScriptSyntaxCheckResult
            {
                Valid = errors.Count == 0,
                Errors = errors,
                DurationMs = sw.ElapsedMilliseconds
            };
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            sw.Stop();
            return new ScriptSyntaxCheckResult
            {
                Valid = false,
                DurationMs = sw.ElapsedMilliseconds,
                ErrorMessage = FormatStartError(executable, normalizedEngine, ex)
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ScriptSyntaxCheckResult
            {
                Valid = false,
                DurationMs = sw.ElapsedMilliseconds,
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
            }
            catch { /* ignore */ }
        }
    }

    private static ScriptSyntaxError ParseSyntaxErrorElement(JsonElement el)
    {
        var line = el.TryGetProperty("line", out var lEl) && lEl.TryGetInt32(out var l) ? Math.Max(1, l) : 1;
        var col = el.TryGetProperty("column", out var cEl) && cEl.TryGetInt32(out var c) ? Math.Max(1, c) : 1;
        var msg = el.TryGetProperty("message", out var mEl) ? (mEl.GetString() ?? "Syntax error") : "Syntax error";
        return new ScriptSyntaxError(line, col, msg);
    }

    public static int ResolveTimeoutSec(int timeoutSec) =>
        Math.Clamp(timeoutSec <= 0 ? DefaultTimeoutSec : timeoutSec, 5, 3600);

    private static async Task<ScriptRunOutput> RunScriptAsync(
        string engine,
        string script,
        string? inputFolder,
        IReadOnlyList<string>? inputFiles,
        IReadOnlyList<Dictionary<string, object?>>? inputRecords,
        bool expectRecords,
        int timeoutSec,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        IReadOnlyCollection<string>? secretValues = null)
    {
        var sw = Stopwatch.StartNew();
        var clampedTimeout = ResolveTimeoutSec(timeoutSec);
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
        Decision.Core.Storage.OwnerOnlyStorage.EnsurePrivateDirectory(workDir);
        var executable = string.Empty;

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
            Decision.Core.Storage.OwnerOnlyStorage.SetPrivateFile(inputFilesJsonPath);
            await File.WriteAllTextAsync(
                inputRecordsJsonPath,
                JsonSerializer.Serialize(inputRecords ?? []),
                utf8NoBom,
                cancellationToken);
            Decision.Core.Storage.OwnerOnlyStorage.SetPrivateFile(inputRecordsJsonPath);

            string arguments;
            (executable, arguments) = await PrepareCommandAsync(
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
                // Closed right after start: a script (or az / git / Read-Host inside it) that waits for keyboard
                // input gets end-of-input and fails at once instead of hanging until the timeout.
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            if (environmentVariables is { Count: > 0 })
            {
                foreach (var (envKey, envVal) in environmentVariables)
                {
                    if (PipelineEnvHelper.IsValidName(envKey) && !PipelineEnvHelper.IsReservedName(envKey))
                    {
                        psi.Environment[envKey.Trim()] = envVal ?? string.Empty;
                    }
                }
            }

            psi.Environment["DECISION_INPUT_FOLDER"] = inputFolder ?? string.Empty;
            psi.Environment["DECISION_INPUT_FILES_JSON"] = inputFilesJsonPath;
            psi.Environment["DECISION_INPUT_RECORDS_JSON"] = inputRecordsJsonPath;
            psi.Environment["DECISION_OUT_JSON"] = outJsonPath;
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            var maskPatterns = BuildSecretMaskPatterns(secretValues);

            string Mask(string text) => MaskSecrets(text, maskPatterns);

            using var process = new Process { StartInfo = psi };
            var stdoutBuilder = new StringBuilder();
            var stderrBuilder = new StringBuilder();
            var logs = new List<string>();
            var logLock = new object();

            var live = LiveOutput.Value;
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                var line = Mask(e.Data);
                live?.Invoke(line);
                lock (logLock)
                {
                    stdoutBuilder.AppendLine(line);
                    if (logs.Count < 300)
                    {
                        logs.Add(line);
                    }
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                var line = Mask(e.Data);
                live?.Invoke("[stderr] " + line);
                lock (logLock)
                {
                    stderrBuilder.AppendLine(line);
                    if (logs.Count < 300)
                    {
                        logs.Add("[stderr] " + line);
                    }
                }
            };

            if (!process.Start())
            {
                return new ScriptRunOutput
                {
                    Success = false,
                    ExitCode = -1,
                    ErrorMessage = FormatStartError(executable, normalizedEngine),
                    DurationMs = sw.ElapsedMilliseconds
                };
            }

            ChildProcessJob.Add(process);
            try { process.StandardInput.Close(); } catch (IOException) { /* already exited */ }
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
                try { process.WaitForExit(1000); } catch { /* ignore */ }
                sw.Stop();
                List<string> logsSnapshot;
                lock (logLock)
                {
                    logsSnapshot = [.. logs];
                }
                var reason = cancellationToken.IsCancellationRequested
                    ? "Script execution cancelled."
                    : $"Script timed out after {clampedTimeout} seconds.";
                return new ScriptRunOutput
                {
                    Success = false,
                    ExitCode = -1,
                    Logs = logsSnapshot,
                    DurationMs = sw.ElapsedMilliseconds,
                    ErrorMessage = reason
                };
            }

            // Ensure async stdout/stderr event handlers finish flushing
            process.WaitForExit();
            sw.Stop();

            var stdoutText = Mask(stdoutBuilder.ToString().Trim());
            var stderrText = Mask(stderrBuilder.ToString().Trim());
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

            MaskRecords(parsedRecords, maskPatterns);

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
        catch (System.ComponentModel.Win32Exception ex)
        {
            sw.Stop();
            return new ScriptRunOutput
            {
                Success = false,
                ExitCode = -1,
                DurationMs = sw.ElapsedMilliseconds,
                ErrorMessage = MaskSecrets(FormatStartError(executable, normalizedEngine, ex), BuildSecretMaskPatterns(secretValues))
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
                ErrorMessage = MaskSecrets(ex.Message, BuildSecretMaskPatterns(secretValues))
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

    internal static List<string> BuildSecretMaskPatterns(IEnumerable<string>? secretValues)
    {
        if (secretValues is null) return [];
        var patterns = new HashSet<string>(StringComparer.Ordinal);
        void AddVariants(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 3) return;
            patterns.Add(value);
            var defaultJson = JsonEncodedText.Encode(value).ToString();
            if (defaultJson.Length >= 3) patterns.Add(defaultJson);
            var relaxedJson = JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
            if (relaxedJson.Length >= 3) patterns.Add(relaxedJson);
        }

        foreach (var raw in secretValues)
        {
            if (string.IsNullOrEmpty(raw) || raw.Length < 3) continue;
            AddVariants(raw);
            var lf = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            if (lf != raw) AddVariants(lf);
            if (lf.Contains('\n'))
            {
                foreach (var line in lf.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    AddVariants(line);
                    var trimmed = line.Trim();
                    if (trimmed != line) AddVariants(trimmed);
                }
            }
        }

        return patterns.OrderByDescending(s => s.Length).ThenBy(s => s, StringComparer.Ordinal).ToList();
    }

    internal static string MaskSecrets(string text, IReadOnlyList<string> patterns)
    {
        if (patterns.Count == 0 || string.IsNullOrEmpty(text)) return text;
        var masked = text;
        foreach (var pattern in patterns)
        {
            if (masked.Contains(pattern, StringComparison.Ordinal))
            {
                masked = masked.Replace(pattern, "***", StringComparison.Ordinal);
            }
        }

        return masked;
    }

    internal static void MaskRecords(List<Dictionary<string, object?>> records, IReadOnlyList<string> patterns)
    {
        if (patterns.Count == 0 || records.Count == 0) return;
        foreach (var record in records)
        {
            MaskDictionary(record, patterns);
        }
    }

    private static void MaskDictionary(IDictionary<string, object?> dict, IReadOnlyList<string> patterns)
    {
        var keys = dict.Keys.ToList();
        foreach (var key in keys)
        {
            var maskedVal = MaskValue(dict[key], patterns);
            var maskedKey = MaskSecrets(key, patterns);
            if (!string.Equals(maskedKey, key, StringComparison.Ordinal))
            {
                dict.Remove(key);
                dict[maskedKey] = maskedVal;
            }
            else
            {
                dict[key] = maskedVal;
            }
        }
    }

    private static object? MaskValue(object? value, IReadOnlyList<string> patterns) => value switch
    {
        string s => MaskSecrets(s, patterns),
        IDictionary<string, object?> dict => MaskAndReturn(dict, patterns),
        IList<object?> list => MaskList(list, patterns),
        JsonElement el => MaskValue(RecordTemplateRenderer.UnwrapJsonElement(el), patterns),
        _ => value
    };

    private static IDictionary<string, object?> MaskAndReturn(IDictionary<string, object?> dict, IReadOnlyList<string> patterns)
    {
        MaskDictionary(dict, patterns);
        return dict;
    }

    private static IList<object?> MaskList(IList<object?> list, IReadOnlyList<string> patterns)
    {
        for (var i = 0; i < list.Count; i++)
        {
            list[i] = MaskValue(list[i], patterns);
        }

        return list;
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
        var escapedFolder = PsQuoteEscape(inputFolder ?? string.Empty);
        var escapedFilesJson = PsQuoteEscape(inputFilesJsonPath);
        var escapedRecordsJson = PsQuoteEscape(inputRecordsJsonPath);
        var escapedOutJson = PsQuoteEscape(outJsonPath);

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

    internal static string ResolvePowerShellExecutable(string engine)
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

    internal static string FormatStartError(string executable, string engine, Exception? ex = null)
    {
        var isPowerShell = engine is "powershell" or "pwsh"
            || executable.Contains("pwsh", StringComparison.OrdinalIgnoreCase)
            || executable.Contains("powershell", StringComparison.OrdinalIgnoreCase);
        if (isPowerShell && OperatingSystem.IsMacOS())
        {
            return "PowerShell (pwsh) is not installed. On macOS, install it with: brew install --cask powershell (PowerShell (pwsh) が見つかりません。macOS では brew install --cask powershell でインストールしてください。)";
        }
        return ex?.Message ?? $"Failed to start {executable}.";
    }

    internal static string ResolvePythonExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            return FindExecutableOnPath(["python.exe", "python", "python3.exe", "python3", "py.exe"]) ?? "python";
        }

        return FindExecutableOnPath(["python3", "python"]) ?? "python3";
    }

    private static string? FindExecutableOnPath(string[] candidates)
    {
        var dirs = new List<string>();
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            dirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        }

        if (!OperatingSystem.IsWindows())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var extra in new[] { "/opt/homebrew/bin", "/usr/local/bin", string.IsNullOrWhiteSpace(home) ? string.Empty : Path.Combine(home, ".local", "bin") })
            {
                if (!string.IsNullOrWhiteSpace(extra) && !dirs.Contains(extra, StringComparer.Ordinal))
                {
                    dirs.Add(extra);
                }
            }
        }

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
