using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Chat;
using Decision.Core.Connectors;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Xunit;

namespace Decision.Tests;

public sealed class ConnectorTests : IDisposable
{
    private const string Url = "https://hooks.slack.com/services/T0/B0/very-secret-part";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ds-connector-" + Guid.NewGuid().ToString("N"));
    private readonly DecisionProfileStore _profiles;
    private readonly PipelineStore _pipelines;
    private readonly PipelineSecretStore _secrets;
    private readonly DecisionExecutionService _decision;
    private readonly PipelineExecutionService _service;
    private readonly RecordingHandler _http = new();

    public ConnectorTests()
    {
        Directory.CreateDirectory(_dir);
        _profiles = new DecisionProfileStore(Path.Combine(_dir, "profiles"));
        _pipelines = new PipelineStore(Path.Combine(_dir, "pipelines"));
        _secrets = new PipelineSecretStore(Path.Combine(_dir, "secrets.json"));
        var mock = new MockDecisionBackend();
        _decision = new DecisionExecutionService(_profiles, mock, mock);
        _service = new PipelineExecutionService(_profiles, _decision, _pipelines,
            new PipelineRunStore(Path.Combine(_dir, "history", "pipeline-runs")), new ScriptExecutionService(), secretStore: _secrets)
        {
            ConnectorHttp = new HttpClient(_http),
            ConnectorMessageInterval = TimeSpan.Zero
        };
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<(string Url, string Body)> Sent { get; } = [];
        public Queue<HttpStatusCode> Answers { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add((request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken)));
            var res = new HttpResponseMessage(Answers.TryDequeue(out var code) ? code : HttpStatusCode.OK) { Content = new StringContent("ok") };
            res.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return res;
        }
    }

    /// <summary>An AI-skip pipeline, so the tests need no profile.</summary>
    private static PipelineDefinition Flow(PipelineInputConfig input, params PipelinePostActionDef[] actions) => new()
    {
        Id = "flow",
        Name = "flow",
        Input = input,
        Branches = [new() { Id = "all", Label = "All rows", Condition = new() { IsDefault = true } }],
        PostActions = [.. actions]
    };

    private static PipelinePostActionDef Step(string connector, JsonObject settings, string mode = "batch", bool confirm = false) => new()
    {
        Id = connector + "-step", Trigger = "complete", ActionType = "connector", ExecutionMode = mode, RequireConfirmation = confirm,
        Connector = new() { Id = connector, Settings = settings }
    };

    private PipelineInputConfig Items(params string[] names)
    {
        var folder = Path.Combine(_dir, "in");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "items.json"), JsonSerializer.Serialize(names.Select(n => new { name = n })));
        return new() { SourceType = "folder", FolderPath = folder, SearchPattern = "*.json" };
    }

    private PipelineDefinition SlackFlow(JsonObject settings, string mode = "batch", bool confirm = false, params string[] names)
    {
        var flow = Flow(Items(names.Length == 0 ? ["a", "b"] : names), Step("slack", settings, mode, confirm));
        flow.Env = [new() { Name = "SLACK_URL", Secret = true }];
        _pipelines.SavePipeline("flow", flow);
        _secrets.SetSecret("flow", "SLACK_URL", Url);
        return flow;
    }

    private Task<PipelineRunResult> Run(PipelineDefinition flow, string mode = "live", bool allowScripts = false, params string[] approved) =>
        _service.ExecutePipelineAsync(new PipelineRunRequest
        {
            PipelineKey = "flow", Pipeline = flow, Mode = mode, AllowAutoScripts = allowScripts, ApprovedActionIds = [.. approved]
        });

    private string Workbook(string name = "book.xlsx")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, SimpleXlsxExporter.ExportTable("Sheet1", ["ID", "Title", "Amount"], [["A-1", "First", 10], ["A-2", "Second", 20]]));
        return path;
    }

    [Fact]
    public void DescribeWorkbook_GivesTheFormSheetsHeadersAndRows()
    {
        File.WriteAllBytes(Path.Combine(_dir, "titled.xlsx"), SimpleXlsxExporter.ExportTable("Sheet1", ["Monthly report", "", ""],
            [["", "", ""], ["ID", "Title", "Amount"], ["A-1", "First", 10]]));
        var (value, found) = _service.DescribeWorkbook(Path.Combine(_dir, "titled.xlsx"), "Gone", 0);
        Assert.Equal("titled.xlsx", value); // inside the data folder: stored relative
        Assert.Equal(["Sheet1"], found.Sheets);
        Assert.Equal("Sheet1", found.Sheet);
        Assert.Equal(3, found.SuggestedHeaderRow);
        Assert.Equal(["ID", "Title", "Amount"], found.Columns.Select(c => c.Name));
        Assert.Equal(["A-1", "First", "10"], found.Rows.Single(r => r.Number == 4).Cells);
        Assert.Equal(1, _service.DescribeWorkbook("titled.xlsx", null, 1).Overview.HeaderRow);

        Directory.CreateDirectory(Path.Combine(_dir, "in", "deep"));
        Directory.CreateDirectory(Path.Combine(_dir, "history"));
        File.WriteAllText(Path.Combine(_dir, "in", "deep", "b.xlsm"), "");
        File.WriteAllText(Path.Combine(_dir, "in", "~$b.xlsx"), "");
        File.WriteAllText(Path.Combine(_dir, "history", "c.xlsx"), "");
        Assert.Equal(["in/deep/b.xlsm", "titled.xlsx"], _service.FindWorkbooks());
        Assert.Throws<FileNotFoundException>(() => _service.DescribeWorkbook("none.xlsx", null, 0));
    }

    [Fact]
    public async Task Templates_ReadOneAnswerByItsQuestion()
    {
        _profiles.SaveProfile("pick", new DecisionProfile
        {
            Id = "pick", Name = "pick", PrimaryQuestion = "ok",
            Questions = [new() { Kind = "boolean", Name = "ok", Instructions = "ok?" },
                new() { Kind = "choice", Name = "category", Instructions = "which?", Options = [new() { Value = "x", Description = "x" }, new() { Value = "y", Description = "y" }] }],
            Routes = [new() { Id = "all", Label = "All", Color = "info", Condition = new() { IsDefault = true } }]
        });
        var flow = Flow(Items("a"), Step("slack", new() { ["webhookUrl"] = "SLACK_URL", ["item"] = "{{_answer.category}}/{{_answer.ok}}" }));
        flow.Branches = null!;
        flow.ProfileKey = "pick";
        flow.Env = [new() { Name = "SLACK_URL", Secret = true }];
        _pipelines.SavePipeline("flow", flow);
        _secrets.SetSecret("flow", "SLACK_URL", Url);
        var run = await Run(flow, "mock");
        var answers = run.Records[0].Execution!.Answers;
        var probability = answers.Single(a => a.Name == "ok").Probability!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains($"{answers.Single(a => a.Name == "category").Value}/{probability}", Assert.Single(run.PostActionResults).OutputText);
        Assert.Contains("_answer.category", new ChatAuthoring(_profiles, _decision, _pipelines, _service).Guide("all", "pipeline"));
    }

    [Fact]
    public async Task Excel_ReadsRowsJudgesAndWritesBackToACopy()
    {
        var source = Workbook();
        var before = File.ReadAllBytes(source);
        var flow = Flow(new() { SourceType = "connector", Connector = new() { Id = "excel", Settings = new() { ["path"] = "book.xlsx" } } },
            Step("excel", new() { ["path"] = "book.xlsx", ["outputPath"] = "out/result.xlsx", ["columns"] = "Result = done {{ID}}\nCopy = {{Amount}}" }));

        var run = await Run(flow);

        Assert.Equal(2, run.Records.Count);
        Assert.DoesNotContain(run.Columns, c => c.StartsWith("_row"));
        Assert.DoesNotContain("_rowHash", run.Records[0].ContextText);
        var step = Assert.Single(run.PostActionResults);
        Assert.True(step.Status == "ok", step.ErrorMessage);
        Assert.Equal(before, File.ReadAllBytes(source));
        var rows = ExcelWorkbook.ReadRows(Path.Combine(_dir, "out", "result.xlsx"), null, 1, 10);
        Assert.Equal("done A-2", rows[1]["Result"]);
        Assert.Equal(20L, rows[1]["Copy"]);
    }

    [Fact]
    public async Task Excel_MockModeReadsButNeverWrites()
    {
        var source = Workbook();
        var before = File.ReadAllBytes(source);
        var flow = Flow(new() { SourceType = "connector", Connector = new() { Id = "excel", Settings = new() { ["path"] = source } } },
            Step("excel", new() { ["path"] = source, ["overwriteSource"] = true, ["columns"] = "Result = {{ID}}" }));
        var run = await Run(flow, "mock");
        Assert.Equal(2, run.Records.Count);
        Assert.Contains("Result = A-1", Assert.Single(run.PostActionResults).OutputText);
        Assert.Equal(before, File.ReadAllBytes(source));
        Assert.Single(Directory.GetFiles(_dir, "*.xlsx"));
    }

    [Fact]
    public async Task Connector_WaitsForApprovalEvenWhenAScheduleAllowsScripts()
    {
        var flow = SlackFlow(new() { ["webhookUrl"] = "SLACK_URL" }, confirm: true);
        var waiting = await Run(flow, allowScripts: true);
        var step = Assert.Single(waiting.PostActionResults);
        Assert.Equal("pending_approval", step.Status);
        Assert.Contains("SLACK_URL", step.ScriptPreview);
        Assert.DoesNotContain("very-secret-part", step.ScriptPreview);
        Assert.Empty(_http.Sent);

        var approval = Assert.Single(_service.Reviews.Get(waiting.RunId)!.Approvals);
        await _service.ApproveReviewActionAsync(new ReviewApproveRequest { RunId = waiting.RunId, ApprovalId = approval.Id, Approve = true });
        Assert.Equal(Url, Assert.Single(_http.Sent).Url);
    }

    [Fact]
    public async Task Slack_SendsOneEscapedBatchMessage()
    {
        await Run(SlackFlow(new() { ["webhookUrl"] = "SLACK_URL", ["title"] = "T", ["message"] = "{{_count}} rows", ["item"] = "- {{name}}", ["maxItems"] = 1 },
            names: ["<!channel>", "b"]));
        var text = JsonNode.Parse(Assert.Single(_http.Sent).Body)!["text"]!.GetValue<string>();
        Assert.Equal("*T*\n2 rows\n- &lt;!channel&gt;\n… +1", text);
    }

    [Fact]
    public async Task Slack_PerItemReportsHowManyWereSentWhenItFails()
    {
        _http.Answers.Enqueue(HttpStatusCode.OK);
        _http.Answers.Enqueue(HttpStatusCode.Forbidden);
        var run = await Run(SlackFlow(new() { ["webhookUrl"] = "SLACK_URL", ["message"] = "{{name}}" }, "per-item"));
        var step = Assert.Single(run.PostActionResults);
        Assert.Equal("error", step.Status);
        Assert.Contains("1 of 2", step.ErrorMessage);
        Assert.DoesNotContain("very-secret-part", JsonSerializer.Serialize(run));
    }

    [Fact]
    public async Task Slack_RetriesOnceWhenRateLimitedAndRefusesOtherHosts()
    {
        _http.Answers.Enqueue(HttpStatusCode.TooManyRequests);
        Assert.Null(await ChatWebhook.SendAsync(new HttpClient(_http), Url, [], TimeSpan.FromSeconds(5), default));
        Assert.Equal(2, _http.Sent.Count);
        Assert.NotNull(ChatWebhook.CheckUrl("slack", "https://example.com/x"));
        Assert.NotNull(ChatWebhook.CheckUrl("teams", "http://example.com/x"));
        Assert.Null(ChatWebhook.CheckUrl("teams", "https://prod-1.japaneast.logic.azure.com/workflows/x"));
    }

    [Fact]
    public void Teams_PayloadIsAnAdaptiveCardWithOneBlockPerLine()
    {
        var card = ChatWebhook.BuildPayload("teams", "Title", "one\n\ntwo")["attachments"]![0]!["content"]!;
        Assert.Equal("AdaptiveCard", card["type"]!.GetValue<string>());
        Assert.Equal(["Title", "one", "two"], card["body"]!.AsArray().Select(b => b!["text"]!.GetValue<string>()));
    }

    private void WriteCustom(string script, string id = "demo")
    {
        var folder = Path.Combine(_dir, "connectors", id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "run.ps1"), script, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(folder, "connector.json"), """
            {"id":"demo","name":"Demo","kinds":["input","output"],"engine":"powershell","script":"run.ps1",
             "settings":[{"name":"prefix","type":"text","default":"x"},{"name":"token","type":"secret"}],
             "mockRecords":[{"name":"sample"}]}
            """);
    }

    [Fact]
    public async Task Custom_InputGetsSettingsAndSecretsAndUsesMockRecordsInMock()
    {
        WriteCustom("$s = $env:CONNECTOR_SETTINGS | ConvertFrom-Json\nWrite-Host $s.token\n[pscustomobject]@{ name = $s.prefix + '-' + $env:CONNECTOR_KIND; ok = ($s.token -eq 'token-value') }");
        var flow = Flow(new() { SourceType = "connector", Connector = new() { Id = "demo", Settings = new() { ["token"] = "DEMO_TOKEN" } } });
        flow.Env = [new() { Name = "DEMO_TOKEN", Secret = true }];
        _secrets.SetSecret("flow", "DEMO_TOKEN", "token-value");

        var mock = await _service.PreprocessAsync(flow, mode: "mock", pipelineKey: "flow");
        Assert.Equal("sample", Assert.Single(mock.Records).Fields["name"]?.ToString());

        var live = await _service.PreprocessAsync(flow, mode: "live", pipelineKey: "flow");
        Assert.True(live.Success, live.ErrorMessage);
        var fields = Assert.Single(live.Records).Fields;
        Assert.Equal("x-input", fields["name"]?.ToString());
        Assert.Equal("true", RecordTemplateRenderer.FormatValue(fields["ok"]));
        Assert.DoesNotContain("token-value", JsonSerializer.Serialize(live));
    }

    [Fact]
    public async Task Custom_ApprovalStopsWhenTheScriptChanged()
    {
        WriteCustom("Write-Output 'first'");
        var flow = Flow(Items("a"), Step("demo", [], confirm: true));
        _pipelines.SavePipeline("flow", flow);
        var run = await Run(flow);
        var id = Assert.Single(_service.Reviews.Get(run.RunId)!.Approvals).Id;
        WriteCustom("Write-Output 'second'");
        var request = new ReviewApproveRequest { RunId = run.RunId, ApprovalId = id, Approve = true };
        // Repeating the request does not count as having seen the new script.
        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAsync<ReviewConflictException>(() => _service.ApproveReviewActionAsync(request));
        var refreshed = _service.Reviews.Get(run.RunId)!.Approvals.Single().ScriptPreview;
        Assert.Contains("second", refreshed);
        var done = await _service.ApproveReviewActionAsync(new() { RunId = run.RunId, ApprovalId = id, Approve = true, ScriptPreview = refreshed });
        Assert.Contains("second", string.Join(" ", done.Approvals[0].ActionResults[0].Logs));
    }

    [Fact]
    public void Catalog_ReportsBrokenConnectorsAndIgnoresPathsOutsideTheFolder()
    {
        WriteCustom("1", "other");
        var list = _service.Connectors.List();
        Assert.Equal(["excel", "sqlserver", "github", "jira", "outlook", "teams", "slack"], list.Connectors.Select(c => c.Id));
        Assert.Contains("other", Assert.Single(list.Errors));
        Assert.Null(_service.Connectors.Find("../other"));
    }

    [Fact]
    public void Validation_FlagsUnknownNamesMissingSettingsAndInlineSecrets()
    {
        var flow = Flow(new() { SourceType = "connector", Connector = new() { Id = "nope" } },
            Step("slack", new() { ["webhookUrl"] = Url, ["chanel"] = "x" }));
        var text = string.Join("\n", _service.ValidatePipeline(flow));
        Assert.Contains("unknown connector 'nope'", text);
        Assert.Contains("'chanel'", text);
        Assert.Contains("not the value itself", text);
        Assert.Contains("without asking for confirmation", text);
        Assert.NotNull(_service.FindInlineConnectorSecret(flow));
        Assert.DoesNotContain("very-secret-part", text);
    }

    [Fact]
    public async Task Chat_ListsConnectorsExplainsThemAndChecksProposals()
    {
        var authoring = new ChatAuthoring(_profiles, _decision, _pipelines, _service);
        Assert.Contains("list_connectors", ChatToolNames.AllowedChatTools);
        Assert.Contains("list_connectors", ChatAuthoring.DirectRequests);
        Assert.Contains("\"webhookUrl\"", authoring.ReadInbox("list_connectors", []));
        Assert.Contains("CONNECTOR_SETTINGS", authoring.Guide("all", "pipeline"));
        Assert.DoesNotContain("CONNECTOR_SETTINGS", authoring.Guide("all", "profile"));
        Assert.Contains("list_connectors", ChatService.BuildSystemPrompt());
        Assert.Null(authoring.Files(Path.Combine(_dir, "attachments"), []).Scope.CheckWrite(Path.Combine(_dir, "connectors", "demo", "run.ps1")).Error);

        var files = authoring.Files(Path.Combine(_dir, "attachments"), []);
        JsonObject Args(string url) => new()
        {
            ["pipelineKey"] = "new/notify",
            ["summary"] = "s",
            ["pipeline"] = JsonSerializer.SerializeToNode(NotifyFlow(url))
        };
        var good = await authoring.CheckAsync("propose_decision_pipeline", Args("SLACK_URL"), files, default);
        Assert.False(good.IsError, good.Text);
        Assert.DoesNotContain("slack", JsonNode.Parse(good.Text)!["warnings"]!.ToJsonString());
        var bad = await authoring.CheckAsync("propose_decision_pipeline", Args(Url), files, default);
        Assert.True(bad.IsError);
        Assert.Null(_pipelines.GetPipeline("new/notify"));
    }

    [Fact]
    public void Validation_WarnsAboutTemplateFieldsThatDoNotExist()
    {
        string Check(PipelineInputConfig input, string columns, bool script = false)
        {
            var flow = Flow(input, Step("excel", new() { ["path"] = Workbook(), ["columns"] = columns }, confirm: true));
            if (script) flow.Preprocess = new() { Enabled = true, Script = "$InputRecords" };
            return string.Join("\n", _service.ValidatePipeline(flow));
        }
        var excel = new PipelineInputConfig { SourceType = "connector", Connector = new() { Id = "excel", Settings = new() { ["path"] = Workbook() } } };
        Assert.Contains("{{_routeDescription}}, which does not exist", Check(excel, "Reason = {{_routeDescription}}"));
        Assert.DoesNotContain("does not exist", Check(excel, "A = {{_routeLabel}} {{ _answer.area }} {{_row}} {{Title}} {{_chainedRouteLabel}}"));
        // A script or a JSON file may add "_" fields of its own.
        Assert.DoesNotContain("does not exist", Check(excel, "A = {{_mine}}", script: true));
        Assert.DoesNotContain("does not exist", Check(Items("a"), "A = {{_mine}}"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_ProposalWithoutApprovalNeedsTheUsersWords(bool nested)
    {
        var authoring = new ChatAuthoring(_profiles, _decision, _pipelines, _service);
        var files = authoring.Files(Path.Combine(_dir, "attachments"), []);
        PipelineDefinition Pipeline(bool confirm)
        {
            var step = Step("slack", new() { ["webhookUrl"] = "SLACK_URL" }, confirm: confirm);
            var flow = Flow(Items("a"), nested ? new() { Id = "outer", Trigger = "complete", ActionType = "none", PostActions = [step] } : step);
            flow.Env = [new() { Name = "SLACK_URL", Secret = true }];
            return flow;
        }
        async Task<(bool IsError, string Text)> Propose(bool confirm, string? words = null)
        {
            var args = new JsonObject { ["pipelineKey"] = "ops/notify", ["summary"] = "s", ["pipeline"] = JsonSerializer.SerializeToNode(Pipeline(confirm)) };
            if (words is not null) args["userAskedNoApproval"] = words;
            var check = await authoring.CheckAsync("propose_decision_pipeline", args, files, default);
            return (check.IsError, check.Text);
        }

        var refused = await Propose(false);
        Assert.True(refused.IsError);
        Assert.Contains("slack-step", refused.Text);
        Assert.True((await Propose(false, " ")).IsError);
        Assert.False((await Propose(true)).IsError);
        Assert.False((await Propose(false, "承認なしで送って")).IsError);

        // Already saved that way: another change to the pipeline is not held up.
        _pipelines.SavePipeline("ops/notify", Pipeline(false));
        Assert.False((await Propose(false)).IsError);
    }

    [Fact]
    public void Chat_IsToldToKeepConfirmation_AndCopilotCanReadTheWholeGuide()
    {
        Assert.Contains("Keep requireConfirmation true on every connector step", ChatService.BuildSystemPrompt());
        var guide = new ChatAuthoring(_profiles, _decision, _pipelines, _service).Guide("all", "all");
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(guide), 20 * 1024, CopilotChatBackend.MaxToolOutputBytes / 2);
    }

    [Fact]
    public void Chat_SeesTheConnectorsScreen()
    {
        var prompt = ChatService.BuildPrompt(new ChatSendRequest
        {
            Message = "fix it",
            Editor = new ChatEditorContext { View = "connectors", ConnectorContext = "available: excel (built-in); cannot load: broken: id mismatch" }
        });
        Assert.Contains("Active screen: connectors", prompt);
        Assert.Contains("cannot load: broken: id mismatch", prompt);
        Assert.Contains("Connectors screen", ChatService.BuildSystemPrompt());
    }

    [Fact]
    public async Task ShippedExcelSample_ReadsJudgesAndWritesACopy()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DecisionStudio.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        void Copy(string relative)
        {
            var target = Path.Combine(_dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(root!.FullName, relative), target);
        }
        Copy("samples/bug-triage-excel/inbox/bug-reports.xlsx");
        Copy("profiles/Sample/engineering/bug-triage-ja.decision.json");
        Copy("pipelines/Sample/excel/excel-connector-sample.pipeline.json");
        var source = Path.Combine(_dir, "samples/bug-triage-excel/inbox/bug-reports.xlsx");
        var before = File.ReadAllBytes(source);
        var flow = _pipelines.GetPipeline("Sample/excel/excel-connector-sample")!.Pipeline;

        var preview = await _service.PreprocessAsync(flow);
        Assert.Equal(6, preview.Records.Count);
        Assert.Contains("保存ボタンを押すとエラーになる", preview.Records[0].ContextText);
        Assert.DoesNotContain("{{", preview.Records[0].ContextText);

        // The decision backend is a mock, so "live" only makes the write-back real.
        flow.PostActions[0].RequireConfirmation = false;
        var run = await _service.ExecutePipelineAsync(new PipelineRunRequest { Pipeline = flow, Mode = "live" });
        Assert.Equal("ok", Assert.Single(run.PostActionResults).Status);
        Assert.True(File.Exists(Path.Combine(_dir, "samples/bug-triage-excel/output/bug-reports_判定済_connector.xlsx")));
        Assert.Equal(before, File.ReadAllBytes(source));
    }

    private PipelineDefinition NotifyFlow(string url)
    {
        var flow = Flow(Items("a"), Step("slack", new() { ["webhookUrl"] = url }, confirm: true));
        flow.Env = [new() { Name = "SLACK_URL", Secret = true }];
        return flow;
    }

    [Theory]
    [InlineData("bad\ntoken")]
    [InlineData("bad\rtoken")]
    [InlineData("トークン")]
    [InlineData("two words")]
    public void TrackerClient_InvalidBearerToken_ThrowsTrackerExceptionWithoutLeakingToken(string badToken)
    {
        using var http = new HttpClient();
        var ghEx = Assert.Throws<TrackerException>(() => GitHubIssues.Client(http, "https://api.github.com", badToken));
        Assert.DoesNotContain(badToken, ghEx.Message);

        var jiraEx = Assert.Throws<TrackerException>(() => JiraIssues.Client(http, "https://jira.example.com", "", badToken));
        Assert.DoesNotContain(badToken, jiraEx.Message);
    }
}
