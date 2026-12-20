using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Decision.UiTests.Scenarios;

/// <summary>
/// LLM and AI agent post-actions in the pipeline studio. Everything runs in Mock mode: the engines
/// (Claude Code, GitHub Copilot) are never started, and AppSession blocks any Live request.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class PipelineAiStepTests(BrowserFixture fixture)
{
    private const string LlmSample = "Sample/ai/llm-review-comment-sample";
    private const string AgentSample = "Sample/ai/agent-blocked-report-sample";

    private static async Task OpenPipelineAsync(AppSession s, string key)
    {
        await s.Page.Locator("#viewTabPipeline").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => window.kitPipeline?.state?.initialized && !document.getElementById('pipelineWorkspace').classList.contains('hidden')");
        await s.Page.Locator($"#pipelineTree .tree-item:has(.tree-label[title$=\"{key}\"])").First.ClickAsync();
        await s.Page.WaitForFunctionAsync("k => window.kitPipeline.state.currentKey === k", key);
    }

    /// <summary>Runs the open pipeline in Mock mode, accepting the input script's confirmation.</summary>
    private static async Task RunMockAsync(AppSession s)
    {
        await s.Page.Locator("#pipelineRunBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync(
            "() => !document.getElementById('scriptConfirmModal').classList.contains('hidden') || document.getElementById('pipelineRunBtn').classList.contains('is-busy')",
            null, new() { Timeout = 30_000 });
        if (await s.Page.Locator("#scriptConfirmModal").IsVisibleAsync())
        {
            await s.Page.Locator("#scriptConfirmRunBtn").ClickAsync();
        }

        await s.Page.WaitForFunctionAsync(
            "() => window.kitPipeline.state.runResult?.runId && !document.getElementById('pipelineRunBtn').classList.contains('is-busy')",
            null, new() { Timeout = 60_000 });
    }

    private static string[] WorkspaceFiles(AppSession s)
    {
        var work = Path.Combine(s.Root, "samples", "ai-steps", "workspace");
        return Directory.Exists(work)
            ? Directory.GetFiles(work, "*", SearchOption.AllDirectories).Order().ToArray()
            : [];
    }

    private static Task<string> PostResultJsonAsync(AppSession s, string actionId) =>
        s.EvalAsync<string>($"JSON.stringify((window.kitPipeline.state.runResult.postActionResults || []).find(p => p.actionId === '{actionId}') || null)");

    [UiFact]
    public async Task LlmSample_MockRun_WritesRecordFields_ShowsColumnsAndPostResults()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineAsync(s, LlmSample);
        var filesBefore = WorkspaceFiles(s);

        // The canvas shows the three LLM steps with their engine and mode.
        var llmNodes = s.Page.Locator("#pipeCanvas .pc-node-title", new() { HasTextString = "LLM 文章生成 · Claude Code" });
        await Expect(llmNodes).ToHaveCountAsync(3);
        await Expect(s.Page.Locator("#pipeCanvas")).ToContainTextAsync("レコードごと");
        await Expect(s.Page.Locator("#pipeCanvas")).ToContainTextAsync("全体で 1 回");

        await RunMockAsync(s);
        Assert.Equal(0, await s.EvalAsync<int>("window.kitPipeline.state.runResult.errorCount"));

        // Per-item: each blocked record gets the mock text in saferAlternative.
        var safer = JsonNode.Parse(await PostResultJsonAsync(s, "safer-alternative"))!;
        Assert.Equal("ok", safer["status"]!.GetValue<string>());
        var targets = safer["targetRecordCount"]!.GetValue<int>();
        Assert.True(targets > 0, "the sample input has blocked operations");
        var values = await s.EvalAsync<string[]>(
            "window.kitPipeline.state.runResult.records.map(r => r.fields?.saferAlternative).filter(v => v)");
        Assert.Equal(targets, values.Length);
        Assert.All(values, v => Assert.StartsWith("[mock] ", v));

        // The new field is a result column, and its text is in the table.
        await Expect(s.Page.Locator("#pipeResultsThead")).ToContainTextAsync("saferAlternative");
        await Expect(s.Page.Locator("#batchResultsTbody")).ToContainTextAsync(values[0]);

        // Batch: one call over all records, its text in the post-action result.
        var summary = JsonNode.Parse(await PostResultJsonAsync(s, "batch-summary"))!;
        Assert.Equal("ok", summary["status"]!.GetValue<string>());
        Assert.StartsWith("[mock] ", summary["outputText"]!.GetValue<string>());

        await s.Page.Locator("#pipeDrawer [data-subtab=post]").ClickAsync();
        var list = s.Page.Locator("#pipePostResultsList");
        await Expect(list).ToContainTextAsync("LLM 文章生成 → saferAlternative");
        await Expect(list).ToContainTextAsync(summary["outputText"]!.GetValue<string>()[..20]);

        // A Mock run writes nothing into the sample workspace.
        Assert.Equal(filesBefore, WorkspaceFiles(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AgentSample_MockRun_WaitsForApproval_ThenRunsFromTheAgentDialog()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineAsync(s, AgentSample);
        var filesBefore = WorkspaceFiles(s);
        await Expect(s.Page.Locator("#pipeCanvas .pc-node-title", new() { HasTextString = "AI エージェント · Claude Code" })).ToHaveCountAsync(1);

        await RunMockAsync(s);
        var pending = JsonNode.Parse(await PostResultJsonAsync(s, "blocked-report"))!;
        Assert.Equal("pending_approval", pending["status"]!.GetValue<string>());

        await s.Page.Locator("#pipeDrawer [data-subtab=post]").ClickAsync();
        // The agent and the script that reads its results both wait; approve the agent first.
        var pendingCards = s.Page.Locator("#pipePostResultsList .pipe-post-result-card.is-pending");
        await Expect(pendingCards).ToHaveCountAsync(2);
        var card = pendingCards.Filter(new() { HasTextString = "AI エージェント" });
        await card.Locator("button[onclick^='approvePendingPostAction']").ClickAsync();

        // The confirmation names the agent, its folder, its tools and its task (not a script).
        await s.Page.ExpectModalOpenAsync("scriptConfirmModal");
        await Expect(s.Page.Locator("#scriptConfirmTitle")).ToHaveTextAsync("AI エージェント実行の確認");
        var modal = s.Page.Locator("#scriptConfirmModal");
        await Expect(modal).ToContainTextAsync("Claude Code");
        await Expect(modal).ToContainTextAsync("samples/ai-steps/workspace");
        await Expect(modal).ToContainTextAsync("Write(out/**)");
        await Expect(modal).ToContainTextAsync("{{_recordsFile}}");
        await s.Page.Locator("#scriptConfirmRunBtn").ClickAsync();
        await s.Page.ExpectModalClosedAsync("scriptConfirmModal");

        await s.Page.WaitForFunctionAsync(
            "() => (window.kitPipeline.state.runResult.postActionResults || []).some(p => p.actionId === 'blocked-report' && p.status !== 'pending_approval')",
            null, new() { Timeout = 30_000 });
        var done = JsonNode.Parse(await PostResultJsonAsync(s, "blocked-report"))!;
        Assert.Equal("ok", done["status"]!.GetValue<string>());
        await Expect(s.Page.Locator("#pipePostResultsList")).ToContainTextAsync("[mock]");

        // The agent's JSON answer is now on every blocked record; the next script in the lane reads it.
        var reportPaths = await s.EvalAsync<string[]>("window.kitPipeline.state.runResult.records.map(r => r.fields?.reportPath).filter(v => v)");
        Assert.NotEmpty(reportPaths);
        Assert.All(reportPaths, p => Assert.Equal("out/blocked-operations-report.md", p));
        await s.Page.Locator("#pipePostResultsList .pipe-post-result-card.is-pending button[onclick^='approvePendingPostAction']").ClickAsync();
        await s.Page.ExpectModalOpenAsync("scriptConfirmModal");
        await s.Page.Locator("#scriptConfirmRunBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync(
            "() => (window.kitPipeline.state.runResult.postActionResults || []).some(p => p.actionId === 'print-agent-results' && p.status !== 'pending_approval')",
            null, new() { Timeout = 30_000 });
        var printed = JsonNode.Parse(await PostResultJsonAsync(s, "print-agent-results"))!;
        Assert.Equal("ok", printed["status"]!.GetValue<string>());
        Assert.Contains("out/blocked-operations-report.md", printed["outputPreview"]!.GetValue<string>());
        await Expect(s.Page.Locator("#pipePostResultsList .pipe-post-result-card.is-pending")).ToHaveCountAsync(0);

        // Mock mode never starts the agent, so it writes nothing into the work folder.
        Assert.Equal(filesBefore, WorkspaceFiles(s));
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AddingLlmAndAgentSteps_FromTheInspector_SavesTheirSettings()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineAsync(s, LlmSample);
        await s.EvalAsync<object?>("(window.selectPipelineNode('route', '', 'allow'), null)");

        // + LLM on the allow route: Claude Code / haiku by default.
        var add = s.Page.Locator("#pipeInspector .pipe-insp-add");
        await add.Locator("button[onclick*=\"'llm'\"]").ClickAsync();
        var engine = s.Page.Locator("#pipeInspector select[aria-label='エンジン']");
        await Expect(engine).ToHaveValueAsync("claude");
        var model = s.Page.Locator("#pipeInspector select[data-ai-model='llm']");
        await Expect(model).ToHaveValueAsync("haiku");
        await s.Page.Locator("#pipeInspector input[oninput*=\"'llm', 'outputField'\"]").FillAsync("allowNote");

        // Switching to Copilot drops the Claude-only model alias, so Copilot uses its default model.
        await engine.SelectOptionAsync("copilot");
        await Expect(s.Page.Locator("#pipeInspector select[aria-label='エンジン']")).ToHaveValueAsync("copilot");
        await Expect(s.Page.Locator("#pipeInspector select[data-ai-model='llm']")).ToHaveValueAsync("");
        await Expect(s.Page.Locator("#pipeCanvas .pc-node-title", new() { HasTextString = "LLM 文章生成 · GitHub Copilot" })).ToHaveCountAsync(1);

        // + Agent on the same route: approval on, a work folder required by the pre-run check.
        await s.EvalAsync<object?>("(window.selectPipelineNode('route', '', 'allow'), null)");
        await s.Page.Locator("#pipeInspector .pipe-insp-add button[onclick*=\"'agent'\"]").ClickAsync();
        await Expect(s.Page.Locator("#pipeInspector [data-agent-tools-raw]")).ToHaveTextAsync("Read, Glob, Grep, Write(out/**)");
        await Expect(s.Page.Locator("#pipeInspector input[data-agent-write-pattern]")).ToHaveValueAsync("out/**");
        await s.Page.Locator("#pipeInspector input[data-agent-work-folder]").FillAsync("work");
        await Expect(s.Page.Locator("#pipeInspector [data-agent-folder-status]")).ToContainTextAsync("work");

        await s.Page.Locator("#pipelineSaveBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !window.chatPipelineBridge.getContext().dirty");
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(s.PipelinesDir, "Sample", "ai", "llm-review-comment-sample.pipeline.json")))!;
        var actions = saved["postActions"]!.AsArray().Where(a => a?["routeId"]?.GetValue<string>() == "allow").ToArray();
        var llm = actions.Single(a => a!["actionType"]!.GetValue<string>() == "llm")!;
        Assert.Equal("copilot", llm["llm"]!["engine"]!.GetValue<string>());
        Assert.Null(llm["llm"]!["model"]);
        Assert.Equal("allowNote", llm["llm"]!["outputField"]!.GetValue<string>());
        Assert.Equal("per-item", llm["executionMode"]!.GetValue<string>());
        var agent = actions.Single(a => a!["actionType"]!.GetValue<string>() == "agent")!;
        Assert.True(agent["requireConfirmation"]!.GetValue<bool>());
        Assert.Equal("work", agent["agent"]!["workDirectory"]!.GetValue<string>());
        Assert.Equal("claude", agent["agent"]!["engine"]!.GetValue<string>());
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task ScriptSwitchedToLlmAndBack_StillAsksForConfirmation()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineAsync(s, LlmSample);
        await s.EvalAsync<object?>("(window.selectPipelineNode('route', '', 'allow'), null)");
        await s.Page.Locator("#pipeInspector .pipe-insp-add button[onclick*=\"'script'\"]").ClickAsync();
        var type = s.Page.Locator("#pipeInspector select[data-act-field='actionType']");
        await type.SelectOptionAsync("llm");
        await Expect(s.Page.Locator("#pipeInspector select[aria-label='エンジン']")).ToBeVisibleAsync();
        await s.Page.Locator("#pipeInspector select[data-act-field='actionType']").SelectOptionAsync("script");

        var confirm = await s.EvalAsync<bool?>(
            "(() => { const a = window.kitPipeline.state.pipeline.postActions.filter(x => x.routeId === 'allow').at(-1); return a.actionType === 'script' ? a.requireConfirmation !== false : null; })()");
        Assert.True(confirm, "a script step must keep asking for confirmation after a round trip through llm");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task JsonOutput_FieldEditor_SavesTheSchema_AndMockRunFillsTheFields()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineAsync(s, LlmSample);
        await s.EvalAsync<object?>("(window.selectPipelineNode('action', '1'), null)");

        // The sample already returns JSON; turn it off and on again: one "comment" field to start with, then add a number field.
        await s.Page.Locator("#pipeInspector input[data-ai-json='llm']").UncheckAsync();
        await Expect(s.Page.Locator("#pipeInspector .pipe-ai-schema-row")).ToHaveCountAsync(0);
        await s.Page.Locator("#pipeInspector input[data-ai-json='llm']").CheckAsync();
        var rows = s.Page.Locator("#pipeInspector .pipe-ai-schema-row");
        await Expect(rows).ToHaveCountAsync(1);
        await s.Page.Locator("#pipeInspector .pipe-ai-schema-rows > .btn").ClickAsync();
        await Expect(rows).ToHaveCountAsync(2);
        await rows.Nth(1).Locator("input").First.FillAsync("riskScore");
        await rows.Nth(1).Locator("input").First.PressAsync("Tab");
        await s.Page.Locator("#pipeInspector .pipe-ai-schema-row").Nth(1).Locator("select").SelectOptionAsync("integer");
        await s.Page.Locator("#pipeInspector .pipe-ai-schema-row").Nth(1).Locator("input").Nth(1).FillAsync("0-10");
        // Empty mock output: the mock run answers with placeholder JSON of the declared fields.
        await s.Page.Locator("#pipeInspector input[oninput*=\"'llm', 'mockOutput'\"]").FillAsync("");
        await s.Page.Locator("#pipeInspector input[oninput*=\"'llm', 'outputField'\"]").FillAsync("");

        await s.Page.Locator("#pipelineSaveBtn").ClickAsync();
        await s.Page.WaitForFunctionAsync("() => !window.chatPipelineBridge.getContext().dirty");
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(s.PipelinesDir, "Sample", "ai", "llm-review-comment-sample.pipeline.json")))!;
        var schema = saved["postActions"]![1]!["llm"]!["outputSchema"]!;
        Assert.Equal("object", schema["type"]!.GetValue<string>());
        Assert.Equal("string", schema["properties"]!["comment"]!["type"]!.GetValue<string>());
        Assert.Equal("integer", schema["properties"]!["riskScore"]!["type"]!.GetValue<string>());
        Assert.Equal("0-10", schema["properties"]!["riskScore"]!["description"]!.GetValue<string>());
        Assert.Equal(["comment", "riskScore"], schema["required"]!.AsArray().Select(x => x!.GetValue<string>()));

        await RunMockAsync(s);
        var comments = await s.EvalAsync<string[]>("window.kitPipeline.state.runResult.records.map(r => r.fields?.comment).filter(v => v)");
        Assert.NotEmpty(comments);
        Assert.All(comments, c => Assert.Equal("[mock] comment", c));
        await Expect(s.Page.Locator("#pipeResultsThead")).ToContainTextAsync("riskScore");
        await s.AssertNoProblemsAsync();
    }

    [UiFact]
    public async Task AgentTools_AllCheckbox_AndThePromptPopup_WithVariableCompletion()
    {
        await using var s = await AppSession.StartAsync(fixture);
        await s.OpenAsync();
        await OpenPipelineAsync(s, AgentSample);
        await s.EvalAsync<object?>("(window.selectPipelineNode('action', '0'), null)");

        // "All" replaces the list and locks the single tools; unticking it falls back to the read tools when none are left.
        await s.Page.Locator("#pipeInspector input[data-agent-tool='all']").CheckAsync();
        await Expect(s.Page.Locator("#pipeInspector [data-agent-tools-raw]")).ToHaveTextAsync("all");
        await Expect(s.Page.Locator("#pipeInspector input[data-agent-tool='Read']")).ToBeDisabledAsync();
        await s.Page.Locator("#pipeInspector input[data-agent-tool='all']").UncheckAsync();
        await Expect(s.Page.Locator("#pipeInspector [data-agent-tools-raw]")).ToHaveTextAsync("Read, Glob, Grep");

        // The task opens in the large editor, with the agent variables and {{ completion.
        await s.Page.Locator("#pipeInspector [data-ai-expand='agent-task']").ClickAsync();
        await s.Page.ExpectModalOpenAsync("pipeCodeEditorModal");
        await Expect(s.Page.Locator("#pipeCodeEditorTitle")).ToHaveTextAsync("エージェントのタスクを編集");
        await Expect(s.Page.Locator("#pipeCodeEditorVars")).ToContainTextAsync("{{_resultsFile}}");
        var ta = s.Page.Locator("#pipeCodeEditorTextarea");
        await ta.PressAsync("Control+End");
        await ta.PressSequentiallyAsync(" {{_res");
        await Expect(s.Page.Locator("#pipeTplSuggest .pipe-tpl-opt")).ToHaveTextAsync(["{{_resultsFile}}"]);
        await ta.PressAsync("Enter");
        await s.Page.Locator("#pipeCodeEditorVars .pipe-field-chip", new() { HasTextString = "{{_count}}" }).ClickAsync();
        var task = await s.EvalAsync<string>("window.kitPipeline.state.pipeline.postActions[0].agent.task");
        Assert.EndsWith(" {{_resultsFile}}{{_count}}", task);
        await s.Page.Keyboard.PressAsync("Escape");
        await Expect(s.Page.Locator("#pipeInspector textarea[data-ai-tpl-field='agent.task']")).ToHaveValueAsync(task);
        await s.AssertNoProblemsAsync();
    }
}
