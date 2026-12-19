using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>
/// The code editor's Format button (and Shift+Alt+F) for PowerShell and Python scripts
/// (code-format.js), and the sample pipelines' scripts staying formatted.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class PipelineFormatTests(BrowserFixture fixture)
{
    private const string Key = "Sample/design-review-sample";

    private const string MessyPowerShell = """
        $items=Get-ChildItem $InputFolder -File|Where-Object{$_.Length -gt 0}
        foreach($f in $items){
        if($f.Extension -eq '.txt'){
        $r=@{name=$f.Name;size=$f.Length}
        [PSCustomObject]$r
        }else{
        Write-Warning "skip $($f.Name)"
        }
        }
        git describe --abbrev=0
        """;

    // Command arguments such as --abbrev=0 are not assignments and keep their spelling.
    private const string FormattedPowerShell = """
        $items = Get-ChildItem $InputFolder -File | Where-Object { $_.Length -gt 0 }
        foreach ($f in $items) {
            if ($f.Extension -eq '.txt') {
                $r = @{ name = $f.Name; size = $f.Length }
                [PSCustomObject]$r
            } else {
                Write-Warning "skip $($f.Name)"
            }
        }
        git describe --abbrev=0
        """;

    private const string MessyPython = """
        import os,sys
        def load(path,mode='r'):
            with open(path,mode) as f :
                return f.read()   #raw text
        x=load( 'a.txt' )
        if x=='':
            print("empty",end='')
        """;

    // Keyword arguments (mode='r', end='') stay as they are; PEP 8 blank lines around the top-level def.
    private const string FormattedPython = """
        import os, sys


        def load(path, mode='r'):
            with open(path, mode) as f:
                return f.read()  # raw text


        x = load('a.txt')
        if x == '':
            print("empty", end='')
        """;

    // The same pipeline, broken across lines in two different ways by hand.
    private const string PipelineOnOneLine = """
        $Records | Sort-Object source | ForEach-Object { [PSCustomObject]@{ 申請ID = $_.source; 申請者 = $_.employee; 区分 = $_.category; 金額 = $_.amountYen } } | Export-Csv -Path $path -NoTypeInformation -Encoding UTF8
        if ($Records.Count -eq 0) { return }
        """;

    private const string PipelineBrokenByHand = """
        $Records |
          Sort-Object source | ForEach-Object { [PSCustomObject]@{ 申請ID = $_.source;
        申請者 = $_.employee; 区分 = $_.category
              金額 = $_.amountYen }
        } | Export-Csv -Path $path `
          -NoTypeInformation -Encoding UTF8
        if ($Records.Count -eq 0)
        {
        return }
        """;

    // One canonical layout, whatever the original line breaks were (like Prettier or black).
    private const string PipelineCanonical = """
        $Records | Sort-Object source | ForEach-Object {
            [PSCustomObject]@{ 申請ID = $_.source; 申請者 = $_.employee; 区分 = $_.category; 金額 = $_.amountYen }
        } | Export-Csv -Path $path -NoTypeInformation -Encoding UTF8
        if ($Records.Count -eq 0) {
            return
        }
        """;

    private static async Task<AppSession> OpenPreprocessEditorAsync(BrowserFixture fixture)
    {
        var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
        await s.Page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{Key}\"])").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", Key);
        await s.EvalAsync<object?>("(openCodeEditorModal('preprocess'), null)");
        await s.Page.ExpectModalOpenAsync("pipeCodeEditorModal");
        return s;
    }

    private static ILocator Editor(AppSession s) => s.Page.Locator("#pipeCodeEditorTextarea");

    private static string Lf(string text) => text.Replace("\r\n", "\n");

    [UiFact]
    public async Task FormatButton_FormatsPowerShell_AndCanBeUndone()
    {
        await using var s = await OpenPreprocessEditorAsync(fixture);
        await Expect(s.Page.Locator("#pipeCodeEditorEngine")).ToHaveValueAsync("powershell");
        await Editor(s).FillAsync(Lf(MessyPowerShell));

        await s.Page.Locator("#pipeCodeEditorFormatBtn").ClickAsync();
        Assert.Equal(Lf(FormattedPowerShell), await Editor(s).InputValueAsync());
        await Expect(s.Page.Locator("#toast")).ToContainTextAsync("コードを整形しました");

        // Formatting is idempotent: a second run reports that nothing changed.
        await Editor(s).FocusAsync();
        await s.Page.Keyboard.PressAsync("Shift+Alt+F");
        Assert.Equal(Lf(FormattedPowerShell), await Editor(s).InputValueAsync());
        await Expect(s.Page.Locator("#toast")).ToContainTextAsync("すでに整形済みです");

        // The format is one edit in the textarea's own undo history.
        await Editor(s).FocusAsync();
        await s.Page.Keyboard.PressAsync("Control+z");
        Assert.Equal(Lf(MessyPowerShell), await Editor(s).InputValueAsync());
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task FormatPowerShell_GivesOneLayout_WhateverTheOriginalLineBreaks()
    {
        await using var s = await OpenPreprocessEditorAsync(fixture);
        foreach (var source in new[] { PipelineOnOneLine, PipelineBrokenByHand })
        {
            await Editor(s).FillAsync(Lf(source));
            await s.Page.Locator("#pipeCodeEditorFormatBtn").ClickAsync();
            Assert.Equal(Lf(PipelineCanonical), await Editor(s).InputValueAsync());
        }
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ShiftAltF_FormatsPython_WhenTheEngineIsPython()
    {
        await using var s = await OpenPreprocessEditorAsync(fixture);
        await s.Page.Locator("#pipeCodeEditorEngine").SelectOptionAsync("python");
        await Editor(s).FillAsync(Lf(MessyPython));

        await Editor(s).FocusAsync();
        await s.Page.Keyboard.PressAsync("Shift+Alt+F");
        Assert.Equal(Lf(FormattedPython), await Editor(s).InputValueAsync());
        await Expect(s.Page.Locator("#toast")).ToContainTextAsync("コードを整形しました");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task SamplePipelineScripts_AreAlreadyFormatted()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();

        var scripts = new List<(string Where, string Engine, string Script)>();
        foreach (var file in Directory.EnumerateFiles(s.PipelinesDir, "*.pipeline.json", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(s.PipelinesDir, file);
            CollectScripts(JsonNode.Parse(File.ReadAllText(file)), name, scripts);
        }
        Assert.NotEmpty(scripts);

        var unformatted = new List<string>();
        foreach (var (where, engine, script) in scripts)
        {
            var fn = engine.Contains("python", StringComparison.OrdinalIgnoreCase) ? "formatPython" : "formatPowerShell";
            var formatted = await s.Page.EvaluateAsync<string>($"src => window.DsCodeFormat.{fn}(src)", script);
            if (formatted != Lf(script)) unformatted.Add($"{where} ({engine})");
        }
        Assert.True(unformatted.Count == 0, "Sample scripts that the Format button would change:\n" + string.Join("\n", unformatted));
        await s.AssertNoProblemsAsync();
    }

    private static void CollectScripts(JsonNode? node, string where, List<(string, string, string)> into)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["script"] is JsonValue v && v.GetValueKind() == JsonValueKind.String)
                {
                    var engine = obj["engine"]?.GetValue<string>() ?? obj["scriptEngine"]?.GetValue<string>() ?? "powershell";
                    into.Add((where + (obj["id"] is JsonValue id ? $" #{id}" : ""), engine, v.GetValue<string>()));
                }
                foreach (var (_, child) in obj) CollectScripts(child, where, into);
                break;
            case JsonArray arr:
                foreach (var child in arr) CollectScripts(child, where, into);
                break;
        }
    }
}
