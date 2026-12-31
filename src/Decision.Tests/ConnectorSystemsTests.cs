using System.Diagnostics;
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

/// <summary>SQL Server (against LocalDB when it is installed), GitHub, Jira and Outlook.</summary>
public sealed class ConnectorSystemsTests : IDisposable
{
    private const string Token = "secret-token-value";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ds-systems-" + Guid.NewGuid().ToString("N"));
    private readonly DecisionProfileStore _profiles;
    private readonly DecisionExecutionService _decision;
    private readonly PipelineStore _pipelines;
    private readonly PipelineSecretStore _secrets;
    private readonly PipelineExecutionService _service;
    private readonly FakeApi _api = new();

    public ConnectorSystemsTests()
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
            ConnectorHttp = new HttpClient(_api),
            ConnectorMessageInterval = TimeSpan.Zero
        };
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public List<(string Method, string Url, string Body, string? Auth)> Calls { get; } = [];
        public Func<string, string, (HttpStatusCode, string)> Answer { get; set; } = (_, _) => (HttpStatusCode.OK, "{}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Calls.Add((request.Method.Method, url, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken), request.Headers.Authorization?.ToString()));
            var (code, body) = Answer(request.Method.Method, url);
            return new HttpResponseMessage(code) { Content = new StringContent(body) };
        }
    }

    private static PipelineInputConfig Input(string id, JsonObject settings) => new() { SourceType = "connector", Connector = new() { Id = id, Settings = settings } };

    private static PipelinePostActionDef Step(string id, JsonObject settings, bool confirm = false) => new()
    {
        Id = id + "-step", Trigger = "complete", ActionType = "connector", RequireConfirmation = confirm, Connector = new() { Id = id, Settings = settings }
    };

    private PipelineDefinition Flow(PipelineInputConfig input, params PipelinePostActionDef[] actions)
    {
        var flow = new PipelineDefinition
        {
            Id = "flow", Name = "flow", Input = input, PostActions = [.. actions],
            Branches = [new() { Id = "all", Label = "All rows", Condition = new() { IsDefault = true } }],
            Env = [new() { Name = "API_TOKEN", Secret = true }]
        };
        _pipelines.SavePipeline("flow", flow);
        _secrets.SetSecret("flow", "API_TOKEN", Token);
        return flow;
    }

    private Task<PipelineRunResult> Run(PipelineDefinition flow, string mode = "live") =>
        _service.ExecutePipelineAsync(new PipelineRunRequest { PipelineKey = "flow", Pipeline = flow, Mode = mode });

    private static JsonObject GitHub(params (string, JsonNode)[] more)
    {
        var o = new JsonObject { ["repository"] = "acme/app", ["token"] = "API_TOKEN" };
        foreach (var (k, v) in more) o[k] = v;
        return o;
    }

    private static JsonObject Jira(params (string, JsonNode)[] more)
    {
        var o = new JsonObject { ["baseUrl"] = "https://acme.atlassian.net", ["email"] = "bot@example.com", ["token"] = "API_TOKEN" };
        foreach (var (k, v) in more) o[k] = v;
        return o;
    }

    [Fact]
    public async Task GitHub_ReadsPullRequestsWithDiffsAndWritesLabelsAndComments()
    {
        _api.Answer = (method, url) => (HttpStatusCode.OK, method == "POST" ? """{"html_url":"https://github.com/acme/app/issues/7#c1"}"""
            : url.Contains("/pulls/") ? "diff --git a b"
            : """[{"number":7,"title":"Fix","body":null,"state":"open","user":{"login":"ann"},"labels":[{"name":"bug"}],"comments":2,"pull_request":{},"html_url":"u"},{"number":8,"title":"Issue"}]""");
        var flow = Flow(Input("github", GitHub(("kind", "pulls"), ("includeDiff", true), ("labels", "bug, a&b"))),
            Step("github", GitHub(("body", "Seen: {{title}}"), ("labels", "triaged, {{author}}"))));

        var run = await Run(flow);

        var record = Assert.Single(run.Records);
        Assert.Contains("diff --git", record.ContextText);
        var step = Assert.Single(run.PostActionResults);
        Assert.True(step.Status == "ok", step.ErrorMessage);
        Assert.Contains("labels=bug%2Ca%26b", _api.Calls[0].Url);
        Assert.Equal(["https://api.github.com/repos/acme/app/issues/7/labels", "https://api.github.com/repos/acme/app/issues/7/comments"],
            _api.Calls.Where(c => c.Method == "POST").Select(c => c.Url));
        Assert.Contains("\"triaged\",\"ann\"", _api.Calls.First(c => c.Method == "POST").Body);
        Assert.Contains("Seen: Fix", _api.Calls.Last().Body);
        Assert.All(_api.Calls, c => Assert.Equal("Bearer " + Token, c.Auth));
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(run));
    }

    [Fact]
    public async Task GitHub_ReadsMorePagesUpToTheLimit()
    {
        _api.Answer = (_, url) => (HttpStatusCode.OK, new JsonArray([.. Enumerable.Range(url.EndsWith("&page=2") ? 101 : 1, 100)
            .Select(n => (JsonNode)new JsonObject { ["number"] = n, ["title"] = "t" })]).ToJsonString());
        var pre = await _service.PreprocessAsync(Flow(Input("github", GitHub(("maxItems", 150)))), mode: "live", pipelineKey: "flow");
        Assert.True(pre.Success, pre.ErrorMessage);
        Assert.Equal(150, pre.Records.Count);
        Assert.Equal(2, _api.Calls.Count);
    }

    [Fact]
    public async Task GitHub_ReportsErrorsWithoutTheTokenAndHowManyWereWritten()
    {
        var posts = 0;
        _api.Answer = (method, _) => method == "GET" ? (HttpStatusCode.OK, """[{"number":1,"title":"a"},{"number":2,"title":"b"}]""")
            : ++posts == 1 ? (HttpStatusCode.Created, "{}") : (HttpStatusCode.NotFound, """{"message":"Not Found"}""");
        var run = await Run(Flow(Input("github", GitHub()), Step("github", GitHub(("body", "x")))));
        var step = Assert.Single(run.PostActionResults);
        Assert.Equal("error", step.Status);
        Assert.Contains("404. Not Found", step.ErrorMessage);
        Assert.True(step.ErrorMessage!.Contains("1 of 2"), step.ErrorMessage + " / " + string.Join(" / ", _api.Calls.Select(c => c.Method + " " + c.Url)));
    }

    [Fact]
    public async Task GitHub_ChecksEveryTargetBeforeWritingAnything()
    {
        _api.Answer = (_, _) => (HttpStatusCode.OK, """[{"number":1,"title":"5"},{"number":2,"title":"../../x"}]""");
        var run = await Run(Flow(Input("github", GitHub()), Step("github", GitHub(("number", "{{title}}"), ("body", "x")))));
        Assert.Contains("Nothing was written", Assert.Single(run.PostActionResults).ErrorMessage);
        Assert.DoesNotContain(_api.Calls, c => c.Method == "POST");
    }

    [Fact]
    public async Task Jira_ReadsWithPagesAndCommentsAndMovesTheStatus()
    {
        _api.Answer = (method, url) => (HttpStatusCode.OK,
            url.EndsWith("/transitions") && method == "GET" ? """{"transitions":[{"id":"31","name":"Start","to":{"name":"In Progress"}}]}"""
            : url.Contains("nextPageToken=n1") ? """{"issues":[{"key":"SUP-2","fields":{"summary":"two"}}]}"""
            : url.Contains("search/jql") ? """{"issues":[{"key":"SUP-1","fields":{"summary":"one","status":{"name":"To Do"},"labels":["a","b"],"customfield_1":5}}],"nextPageToken":"n1"}"""
            : "");
        var flow = Flow(Input("jira", Jira(("jql", "project = SUP"), ("extraFields", "customfield_1"))),
            Step("jira", Jira(("body", "{{summary}}"), ("transition", "in progress"))));
        var run = await Run(flow);
        Assert.Equal(2, run.Records.Count);
        Assert.Contains("a, b", run.Records[0].ContextText);
        var step = Assert.Single(run.PostActionResults);
        Assert.True(step.Status == "ok", step.ErrorMessage);
        Assert.Contains(_api.Calls, c => c.Url.EndsWith("/rest/api/2/issue/SUP-2/transitions") && c.Body.Contains("\"31\""));
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("bot@example.com:" + Token)), _api.Calls[0].Auth);
        Assert.Contains("https://acme.atlassian.net/browse/SUP-1", step.OutputText);
    }

    [Fact]
    public async Task Jira_UnknownStatusChangesNothing()
    {
        _api.Answer = (_, url) => (HttpStatusCode.OK, url.EndsWith("/transitions") ? """{"transitions":[{"id":"1","name":"Close"}]}""" : """{"issues":[{"key":"SUP-1","fields":{}}]}""");
        var run = await Run(Flow(Input("jira", Jira(("jql", "x"))), Step("jira", Jira(("body", "c"), ("transition", "Nope")))));
        Assert.Contains("Available: Close", Assert.Single(run.PostActionResults).ErrorMessage);
        Assert.All(_api.Calls, c => Assert.Equal("GET", c.Method));
    }

    [Fact]
    public async Task Jira_CreatesIssuesOnDataCenterWithABearerToken()
    {
        _api.Answer = (method, _) => (HttpStatusCode.OK, method == "POST" ? """{"key":"OPS-9"}""" : """{"total":1,"issues":[{"key":"SUP-1","fields":{"summary":"s"}}]}""");
        JsonObject Server(params (string, JsonNode)[] more) { var o = Jira(more); o.Remove("email"); o["baseUrl"] = "https://jira.example.com/jira"; return o; }
        var run = await Run(Flow(Input("jira", Server(("jql", "x"))), Step("jira", Server(("action", "create-issue"), ("project", "OPS"), ("title", "From {{key}}")))));
        Assert.Equal("ok", Assert.Single(run.PostActionResults).Status);
        Assert.StartsWith("https://jira.example.com/jira/rest/api/2/search?", _api.Calls[0].Url);
        Assert.Equal("Bearer " + Token, _api.Calls[0].Auth);
        Assert.Contains("From SUP-1", _api.Calls[1].Body);
        Assert.Contains("https://jira.example.com/jira/browse/OPS-9", run.PostActionResults[0].OutputText);
    }

    [Fact]
    public async Task Mock_UsesSamplesAndConnectsNowhere()
    {
        foreach (var (input, output) in new[]
        {
            (Input("github", GitHub()), Step("github", GitHub(("body", "Hello {{title}}")))),
            (Input("jira", Jira(("jql", "x"))), Step("jira", Jira(("body", "Hello {{summary}}")))),
            (Input("outlook", []), Step("outlook", new() { ["reply"] = "Hello {{fromName}}", ["category"] = "AI" })),
            (Input("sqlserver", Sql(("query", "SELECT 1"), ("mockRecords", """[{"Id":1,"Name":"n1"}]"""))),
                Step("sqlserver", Sql(("statement", "UPDATE t SET a=@a"), ("parameters", "a = Hello {{Name}}"))))
        })
        {
            var run = await Run(Flow(input, output), "mock");
            Assert.NotEmpty(run.Records);
            Assert.Contains("Hello ", Assert.Single(run.PostActionResults).OutputText);
        }
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task ShippedGitHubSample_RunsInMockMode()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DecisionStudio.slnx"))) root = root.Parent;
        foreach (var relative in new[] { "profiles/Sample/engineering/bug-triage-ja.decision.json", "pipelines/Sample/connectors/github-issue-triage-sample.pipeline.json" })
        {
            var target = Path.Combine(_dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(root!.FullName, relative), target);
        }
        var flow = _pipelines.GetPipeline("Sample/connectors/github-issue-triage-sample")!.Pipeline;
        Assert.DoesNotContain(_service.ValidatePipeline(flow), w => w.Contains("connector"));
        flow.PostActions[0].RequireConfirmation = false;
        var run = await _service.ExecutePipelineAsync(new PipelineRunRequest { Pipeline = flow, Mode = "mock" });
        Assert.Equal(2, run.Records.Count);
        Assert.Contains("#12", Assert.Single(run.PostActionResults).OutputText);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public void Validation_CatchesWhatCannotWork()
    {
        string Check(string id, JsonObject settings) => string.Join("\n", _service.ValidatePipeline(Flow(Input("github", GitHub()), Step(id, settings))));
        Assert.Contains("must not contain {{fields}}", Check("sqlserver", Sql(("statement", "DELETE t WHERE a={{x}}"), ("parameters", "a = 1"))));
        Assert.Contains("does not use @b", Check("sqlserver", Sql(("statement", "UPDATE t SET a=@bc"), ("parameters", "b = 1"))));
        Assert.Contains("Nothing to do", Check("outlook", []));
        Assert.Contains("'project' is needed", Check("jira", Jira(("action", "create-issue"), ("title", "t"))));
        Assert.Contains("owner/name", Check("github", new() { ["repository"] = "https://github.com/a/b", ["token"] = "API_TOKEN", ["body"] = "x" }));
        Assert.DoesNotContain("connector 'github'", Check("github", GitHub(("body", "x"))));
    }

    [Fact]
    public void Guide_ExplainsTheNewConnectors()
    {
        var guide = new ChatAuthoring(_profiles, _decision, _pipelines, _service).Guide("all", "pipeline");
        foreach (var word in new[] { "sqlserver", "github", "jira", "outlook", "mockRecords", "_entryId", "create-issue" }) Assert.Contains(word, guide);
    }

    [Fact]
    public void SqlServer_IsMarkedWindowsOnlyAndGuardsNonWindows()
    {
        var manifest = _service.Connectors.Find("sqlserver")!;
        Assert.Contains("Windows only", manifest.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Windows 専用", manifest.DescriptionJa);
        var script = ConnectorCatalog.BuiltInScript(manifest)!;
        Assert.Contains("$IsMacOS -or $IsLinux", script);
        Assert.Contains("Windows-only", script, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Outlook_RefusesRecordsThatAreNotMails()
    {
        _api.Answer = (_, _) => (HttpStatusCode.OK, """[{"number":1,"title":"a"}]""");
        var run = await Run(Flow(Input("github", GitHub()), Step("outlook", new() { ["category"] = "x" })));
        Assert.Contains("no _entryId", Assert.Single(run.PostActionResults).ErrorMessage);
    }

    /// <summary>Runs the real script against objects that look like Outlook's, since a test must not open a mailbox.</summary>
    [Fact]
    public async Task Outlook_ScriptReadsMailsAndSavesDraftsWithoutSending()
    {
        const string Fake = """
            $script:mail = [pscustomobject]@{ Class = 43; Subject = 'Quote'; SenderEmailAddress = 'a@example.com'; SenderEmailType = 'SMTP'; SenderName = 'Ann'; To = 'me'; CC = ''
                ReceivedTime = [datetime]'2026-01-10 09:00'; Body = 'Hello'; Attachments = @([pscustomobject]@{ FileName = 'q.pdf' }); UnRead = $true; EntryID = 'E1'; Categories = 'Old' }
            $script:draft = [pscustomobject]@{ HTMLBody = '<html><body class="x">quoted</body></html>' }
            $draft | Add-Member ScriptMethod Save { Write-Host "DRAFT $($this.HTMLBody)" }
            $draft | Add-Member ScriptMethod Send { throw 'must not send' }
            $mail | Add-Member ScriptMethod Reply { $script:draft }
            $mail | Add-Member ScriptMethod Save { Write-Host "SAVED $($this.Categories) unread=$($this.UnRead)" }
            $mail | Add-Member ScriptMethod Move { param($to) Write-Host "MOVED $($to.Name)"; $this }
            $meeting = [pscustomobject]@{ Class = 53 }
            $script:queue = New-Object System.Collections.Queue
            $queue.Enqueue($meeting); $queue.Enqueue($mail)
            $items = [pscustomobject]@{}
            $items | Add-Member ScriptMethod Restrict { param($f) Write-Host "FILTER $f"; $this }
            $items | Add-Member ScriptMethod Sort { }
            $next = { if ($script:queue.Count) { $script:queue.Dequeue() } }
            $items | Add-Member ScriptMethod GetFirst $next
            $items | Add-Member ScriptMethod GetNext $next
            $done = [pscustomobject]@{ Name = 'Done'; Folders = @(); Items = $items; StoreID = 'S1' }
            $script:inbox = [pscustomobject]@{ Name = 'Inbox'; Folders = @($done); Items = $items; StoreID = 'S1' }
            $script:ns = [pscustomobject]@{ Stores = @() }
            $ns | Add-Member ScriptMethod GetDefaultFolder { param($n) $script:inbox }
            $ns | Add-Member ScriptMethod GetItemFromID { param($id, $store) if ($id -ne 'E1' -or $store -ne 'S1') { throw 'gone' }; $script:mail }
            function New-Object { param([string]$ComObject) $o = [pscustomobject]@{}; $o | Add-Member ScriptMethod GetNamespace { param($n) $script:ns }; $o }

            """;
        var script = Fake + ConnectorCatalog.BuiltInScript(_service.Connectors.Find("outlook")!);
        var scripts = new ScriptExecutionService();
        Dictionary<string, string> Env(string kind, string settings) => new() { ["CONNECTOR_KIND"] = kind, ["CONNECTOR_SETTINGS"] = settings, ["CONNECTOR_MAX_RECORDS"] = "10" };

        var read = await scripts.RunPreprocessAsync("powershell", script,
            environmentVariables: Env("input", """{"folder":"Inbox/Done","unreadOnly":true,"days":7,"subjectContains":"it's","maxItems":5}"""));
        Assert.True(read.Success, read.ErrorMessage);
        var mail = Assert.Single(read.Records);
        Assert.Equal("a@example.com", mail["from"]?.ToString());
        Assert.Equal("q.pdf", mail["attachments"]?.ToString());
        Assert.Contains("like '%it''s%'", string.Join("\n", read.Logs));

        var write = await scripts.RunPostActionAsync("powershell", script,
            [new() { ["_entryId"] = "E1", ["_storeId"] = "S1", ["reply"] = "a < b\nc", ["category"] = "AI", ["__source"] = "Quote" }],
            environmentVariables: Env("output", """{"markRead":true,"moveTo":"Inbox/Done"}"""));
        var log = string.Join("\n", write.Logs);
        Assert.True(write.Success, write.ErrorMessage + log);
        Assert.Contains("DRAFT <html><body class=\"x\"><div>a &lt; b<br>c</div><br>quoted", log);
        Assert.Contains("SAVED Old, AI unread=False", log);
        Assert.Contains("MOVED Done", log);

        var gone = await scripts.RunPostActionAsync("powershell", script,
            [new() { ["_entryId"] = "E9", ["_storeId"] = "S1", ["category"] = "AI", ["__source"] = "Lost" }], environmentVariables: Env("output", "{}"));
        Assert.False(gone.Success);
        Assert.Contains("Lost: ", gone.ErrorMessage);
    }

    // ---------------------------------------------------------------- SQL Server

    private static JsonObject Sql(params (string, JsonNode)[] more)
    {
        var o = new JsonObject { ["server"] = @"(localdb)\MSSQLLocalDB", ["database"] = "tempdb", ["trustServerCertificate"] = true };
        foreach (var (k, v) in more) o[k] = v;
        return o;
    }

    private static bool HasLocalDb()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("sqllocaldb", "info MSSQLLocalDB") { RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit(20_000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Shown as skipped on a PC without LocalDB.</summary>
    private sealed class LocalDbFactAttribute : FactAttribute
    {
        public LocalDbFactAttribute()
        {
            if (!HasLocalDb()) Skip = "SQL Server LocalDB is not installed.";
        }
    }

    private static async Task LocalDb(params string[] batches)
    {
        var ps = "$ErrorActionPreference = 'Stop'; $c = New-Object System.Data.SqlClient.SqlConnection 'Data Source=(localdb)\\MSSQLLocalDB;Initial Catalog=master;Integrated Security=true;Connect Timeout=60'; $c.Open(); $q = $c.CreateCommand(); "
            + string.Concat(batches.Select(b => $"$q.CommandText = '{b.Replace("'", "''")}'; [void]$q.ExecuteNonQuery(); "))
            + "'ok'";
        using var p = Process.Start(new ProcessStartInfo("powershell.exe", ["-NoProfile", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(ps))])
        { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var error = p.StandardError.ReadToEndAsync();
        var output = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        Assert.True(output.Trim() == "ok", await error);
    }

    [LocalDbFact]
    public async Task SqlServer_ReadsNeverChangesDataOnInputAndWritesAllOrNothing()
    {
        // A database of its own. A global temp table goes away with the connection that made it, which failed now and then on CI.
        var db = "ds_" + Guid.NewGuid().ToString("N");
        var table = $"{db}.dbo.items";
        try
        {
            await LocalDb(
                $"CREATE DATABASE {db} ON (NAME = {db}, FILENAME = '{Path.Combine(_dir, db + ".mdf")}')",
                $"CREATE TABLE {table} (Id int, Name nvarchar(50), Amount decimal(9,2), At datetime, Result nvarchar(20)); INSERT {table} VALUES (1, N'山田''s', 10.5, '2026-01-02', NULL), (2, N'x', NULL, '2026-01-02 03:04:05', NULL)");
            var select = $"SELECT Id, Name, Amount, At, Result FROM {table} ORDER BY Id";
            async Task<List<PipelineRecord>> Read(string query)
            {
                var pre = await _service.PreprocessAsync(Flow(Input("sqlserver", Sql(("query", query)))), mode: "live", pipelineKey: "flow");
                Assert.True(pre.Success, pre.ErrorMessage);
                return pre.Records;
            }

            var rows = await Read($"UPDATE {table} SET Name = N'changed'; {select}");
            Assert.Equal("changed", rows[0].Fields["Name"]?.ToString());
            rows = await Read(select);
            Assert.Equal("山田's", rows[0].Fields["Name"]?.ToString());
            Assert.Equal("2026-01-02", rows[0].Fields["At"]?.ToString());
            Assert.Equal("2026-01-02 03:04:05", rows[1].Fields["At"]?.ToString());
            Assert.Equal("10.5", RecordTemplateRenderer.FormatValue(rows[0].Fields["Amount"]).TrimEnd('0'));

            PipelineDefinition Write(string parameters) => Flow(Input("sqlserver", Sql(("query", select))),
                Step("sqlserver", Sql(("statement", $"UPDATE {table} SET Result = @result WHERE Id = @id"), ("parameters", parameters))));

            // The second row's value is too long, so the first one must be undone as well.
            var failed = Assert.Single((await Run(Write("id = {{Id}}\nresult = {{At}} {{At}}"))).PostActionResults);
            Assert.Equal("error", failed.Status);
            Assert.Contains("Nothing was written", failed.ErrorMessage);
            Assert.Null((await Read(select))[0].Fields["Result"]);

            var ok = Assert.Single((await Run(Write("id = {{Id}}\nresult = '); DROP {{Name}}"))).PostActionResults);
            Assert.True(ok.Status == "ok", ok.ErrorMessage);
            Assert.Contains("Wrote 2 row(s)", ok.OutputPreview);
            Assert.Equal("'); DROP 山田's", (await Read(select))[0].Fields["Result"]?.ToString());

            var wrong = await _service.PreprocessAsync(Flow(Input("sqlserver", Sql(("query", "SELECT * FROM no_such_table")))), mode: "live", pipelineKey: "flow");
            Assert.False(wrong.Success);
            Assert.Contains("no_such_table", wrong.ErrorMessage);
            Assert.DoesNotContain("run.ps1", wrong.ErrorMessage);
        }
        finally
        {
            // Dropping the database also deletes its files.
            await LocalDb($"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE {db} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {db}; END");
        }
    }
}
