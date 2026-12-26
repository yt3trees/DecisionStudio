using System.Text.Json;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Storage;
using Decision.Mcp;
using Xunit;

namespace Decision.Tests;

public sealed class ScriptDependencyTests : IDisposable
{
    private readonly string _tempDirectory = Path.Combine(Path.GetTempPath(), "decision-deps-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDirectory)) Directory.Delete(_tempDirectory, recursive: true); } catch { }
    }

    [Fact]
    public void Detect_PowerShell_FindsImportModuleRequiresAndGalleryCmdlets()
    {
        const string script = """
#Requires -Modules SqlServer, Microsoft.PowerShell.Utility
# Install-Module NotThis -Scope CurrentUser (comment, not an import)
Import-Module -Name 'Pester'
Import-Module Microsoft.PowerShell.Management
$rows = Import-Excel -Path $p -WorksheetName 'x'
$pkg = Open-ExcelPackage -Path $p
""";
        var deps = ScriptDependencyService.Detect("powershell", script);
        var names = deps.Select(d => d.Name).ToList();

        Assert.Equal(["SqlServer", "Pester", "ImportExcel"], names);
        Assert.All(deps, d => Assert.Equal(ScriptDependencyService.PowerShellModuleKind, d.Kind));
        var excel = deps.Single(d => d.Name == "ImportExcel");
        Assert.Equal("Import-Excel", excel.DetectedBy);
        Assert.Equal("Install-Module ImportExcel -Scope CurrentUser", excel.InstallCommand);
    }

    [Fact]
    public void Detect_Python_MapsImportNamesToPipPackages()
    {
        const string script = """
import os, json as j
import openpyxl.styles
from yaml import safe_load
from . import local_helper
    from PIL import Image
x = "import notamodule"
""";
        var deps = ScriptDependencyService.Detect("python", script);

        Assert.Equal(["os", "json", "openpyxl", "PyYAML", "Pillow"], deps.Select(d => d.Name).ToList());
        var yaml = deps.Single(d => d.Name == "PyYAML");
        Assert.Equal("yaml", yaml.Module);
        Assert.Equal("python -m pip install PyYAML", yaml.InstallCommand);
    }

    [Fact]
    public void Detect_IgnoresEngineMismatchAndEmptyScript()
    {
        Assert.Empty(ScriptDependencyService.Detect("python", "Import-Excel -Path x"));
        Assert.Empty(ScriptDependencyService.Detect("powershell", "import openpyxl"));
        Assert.Empty(ScriptDependencyService.Detect("pwsh", null));
    }

    [Fact]
    public async Task Install_RejectsUnsafeNameWithoutRunningAnything()
    {
        var service = new ScriptDependencyService();
        var res = await service.InstallAsync("powershell", "ImportExcel; Remove-Item C:\\x");
        Assert.False(res.Success);
        Assert.Contains("Invalid", res.ErrorMessage);
        Assert.Null(res.Dependency);
    }

    [Fact]
    public void ReadableStderr_DecodesClixml()
    {
        const string clixml = "#< CLIXML\r\n<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><S S=\"Error\">No match was found &amp; stop_x000D__x000A_</S><S S=\"Error\">second line_x000D__x000A_</S></Objs>";
        Assert.Equal("No match was found & stop\nsecond line", ScriptDependencyService.ReadableStderr(clixml));
        Assert.Equal("plain", ScriptDependencyService.ReadableStderr(" plain "));
    }

    [Fact]
    public async Task Check_Python_HidesStdlibAndReportsMissingPackage()
    {
        var service = new ScriptDependencyService();
        var res = await service.CheckAsync("python", "import json\nimport zz_decision_no_such_pkg_42\n");
        if (res.ErrorMessage is { } err && err.Contains("start", StringComparison.OrdinalIgnoreCase)) return; // no Python on this machine

        Assert.Null(res.ErrorMessage);
        var dep = Assert.Single(res.Dependencies);
        Assert.Equal("zz_decision_no_such_pkg_42", dep.Name);
        Assert.False(dep.Installed);
        Assert.Equal(1, res.MissingCount);
    }

    [Fact]
    public async Task ChatTool_CheckScriptDependencies_IsAllowedAndReadOnly()
    {
        Assert.Contains("check_script_dependencies", ChatToolNames.AllowedChatTools);
        if (!OperatingSystem.IsWindows()) return;

        var store = new DecisionProfileStore(Path.Combine(_tempDirectory, "profiles"));
        var backend = new MockDecisionBackend();
        var host = new McpServerHost(store, new DecisionExecutionService(store, backend, backend), defaultMode: "mock", chatMode: true);
        var raw = await host.HandleMessageAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "tools/call",
            @params = new { name = "check_script_dependencies", arguments = new { engine = "powershell", script = "Import-Module ZzDecisionNoSuchModule42" } }
        }));
        Assert.NotNull(raw);
        var result = JsonDocument.Parse(raw).RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        using var payload = JsonDocument.Parse(text);
        var script = payload.RootElement.GetProperty("scripts")[0];
        Assert.Equal(1, script.GetProperty("missingCount").GetInt32());
        Assert.Equal("ZzDecisionNoSuchModule42", script.GetProperty("dependencies")[0].GetProperty("name").GetString());
        Assert.Contains("Install button", payload.RootElement.GetProperty("note").GetString());
    }

    [Fact]
    public void Prompt_IncludesScriptEditorLibraries()
    {
        var prompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "why does it fail?",
            Editor = new ChatEditorContext
            {
                View = "pipeline",
                PipelineKey = "Sample/excel/excel-to-excel-importexcel",
                PipelineScriptDependencies = "preprocess script (powershell): ImportExcel (powershell-module, NOT installed)",
                PipelineInputCheck = "branch expense-ai -> finance/expense: does NOT match: checks.overLimit missing"
            }
        });
        Assert.Contains("Script editor libraries: preprocess script (powershell): ImportExcel (powershell-module, NOT installed)", prompt);
        Assert.Contains("branch expense-ai -> finance/expense: does NOT match: checks.overLimit missing", prompt);
        Assert.Contains("check_script_dependencies", ChatService.BuildSystemPrompt());
    }
}
