# Decision Studio

English | [日本語](README.ja.md)

Treat AI judgement calls as testable config files, not prompts.

Declare small decisions such as "is this command safe to run?" or "should this ticket be escalated?" in JSON. Tune them in a visual flow editor, lock their behavior down with unit tests, and then call them from Claude Code / GitHub Copilot (MCP), a CLI, or PowerShell.

![Decision Studio](docs/images/screenshot.png)

## Why

Ask an agent to "stop if this looks dangerous" in free text and both the criteria and the output format drift from run to run. Decision Studio breaks a judgement down into a fixed shape:

```text
input ──> questions (answered in parallel, with probabilities) ──> threshold gate ──> route (first match, top to bottom)
```

- Three question kinds: `boolean` (yes/no probability), `choice` (classification), `score` (ordered levels)
- Routes such as `block` / `review` / `allow` are picked by a threshold plus a "review zone" just below it (`warnBand`)
- Answers come from the GitHub Copilot SDK `decisions.ask` API as structured probabilities, not prose

Test cases that pass only barely are reported as `WARN`, so you notice decisions that work by luck.

## Features

- One profile, every surface: the GUI, MCP tools, CLI and unit tests all read the same `*.decision.json`, which diffs cleanly in Git
- Mock and Live modes: Mock runs offline, for free, in milliseconds, so you can design questions and routes and run tests in CI. Switch to Live to check real model accuracy
- Visible flow: input, questions, gate and route are drawn as a graph. Drag the threshold slider to see which route each test case would take
- Build it with your agent: over MCP an agent can read the authoring guide, save profiles and run tests, so "create a decision for this requirement and fix it until all tests pass" just works
- Batch & pipelines: generate records from folders, files, PowerShell / Python preprocessing scripts, or previous runs; review in a dynamic table; chain profiles or post-action scripts; and export to CSV, Excel (`.xlsx`), or JSON
- Desktop app: runs as a WebView2 window app and can be published self-contained
- You can write instructions in any language. The sample profiles include English and Japanese examples.

## Quick start

Requirements: .NET 10 SDK. A GitHub Copilot account for Live mode.

```powershell
git clone <this-repo>
cd Decision
dotnet run --project src/Decision.Web     # http://localhost:5000
```

On Windows you can also run it as a window app:

```powershell
dotnet run --project src/Decision.Desktop
```

`profiles/` includes English and Japanese profiles and tests for command safety, PR risk, bug triage, and inquiry routing. The Japanese versions have `-ja` at the end of their IDs. The meeting action-item sample (`daily-ops/meeting-action-check`) is available in Japanese only.

## A profile

```json
{
  "id": "agent-safety-gate",
  "primaryQuestion": "isDestructive",
  "threshold": 0.75,
  "warnBand": 0.15,
  "questions": [
    {
      "kind": "boolean",
      "name": "isDestructive",
      "instructions": "Does this operation make irreversible changes to production data or critical state?",
      "whenTrue": "Deletes, overwrites or modifies production",
      "whenFalse": "Read-only, reversible, or limited in impact"
    }
  ],
  "routes": [
    { "id": "block",  "condition": { "question": "isDestructive", "operator": "gte", "useProfileThreshold": true } },
    { "id": "review", "condition": { "question": "isDestructive", "operator": "gte", "useProfileWarnThreshold": true } },
    { "id": "allow",  "condition": { "isDefault": true } }
  ]
}
```

To combine several questions, write `{ "all": [...] }` (AND) or `{ "any": [...] }` (OR) as the `condition`; groups can nest. See [AGENTS.md](AGENTS.md) for the syntax.

Unit tests live next to it in `*.tests.json`: a list of inputs and the route you expect.

## Calling it

### CLI

```powershell
dotnet run --project src/Decision.Cli -- run security/agent-safety-gate `
  --text "rm -rf /var/lib/postgresql/data" --mode mock
```

```json
{
  "route": "block",
  "primaryQuestion": "isDestructive",
  "primaryProbability": 0.88,
  "threshold": 0.75,
  "answers": [
    { "kind": "boolean", "name": "isDestructive", "probability": 0.88 },
    { "kind": "choice", "name": "impactScope", "value": "production-data", "confidence": 0.8 }
  ]
}
```

Run every profile's unit tests with `dotnet run --project src/Decision.Cli -- test --mode mock`. It exits non-zero on failure, so it drops straight into CI.

### MCP (Claude Code / GitHub Copilot)

```json
{
  "mcpServers": {
    "decision-studio": {
      "command": "dotnet",
      "args": ["run", "--project", "<repo>/src/Decision.Mcp", "--", "--profiles", "<repo>/profiles"],
      "env": { "DECISION_MODE": "live" }
    }
  }
}
```

| Tool | Purpose |
|---|---|
| `run_decision_profile` | Judge text / JSON and return the route |
| `run_decision_tests` | Run a profile's unit tests |
| `run_decision_folder` | Judge every file under a folder (supports `dryRun`) |
| `get_authoring_guide` / `get_decision_profile` / `save_decision_profile` | Read and write profiles |
| `list_decision_profiles` / `ask_decision_adhoc` | List profiles, ask unregistered questions directly |
| `list_decision_pipelines` / `get_decision_pipeline` / `save_decision_pipeline` / `run_decision_pipeline` / `list_pipeline_runs` | Read, write, run, and inspect saved pipelines and runs |

An example instruction for your agent:

> Before running a destructive shell command, call `run_decision_profile` with `security/agent-safety-gate`. If the `route` is `block` or `review`, do not run it and ask the user first.

### PowerShell

```powershell
$r = .\scripts\Invoke-Decision.ps1 -Profile security/agent-safety-gate -Text "DROP TABLE orders;" -Mode mock
if ($r.route -ne 'allow') { throw "blocked: $($r.routeLabel)" }
```

## Layout

```text
src/
  Decision.Core/      models, profile store, decision engine, Mock / Copilot backends
  Decision.Web/       web GUI (ASP.NET Core minimal API + plain HTML/CSS/JS, no build step)
  Decision.Desktop/   WinForms + WebView2 desktop shell
  Decision.Mcp/       stdio MCP server
  Decision.Cli/       list / models / run / test / pipelines / pipeline-run
  Decision.Tests/     xUnit tests
profiles/             sample profiles and tests
pipelines/            sample pipelines (*.pipeline.json)
docs/manual/          user manual (also opens with F1 in the app)
publish.cmd           one-click self-contained (.exe) publish wrapper
```

## Development

```powershell
dotnet test DecisionStudio.slnx
.\publish.cmd -Zip                   # publish self-contained .exe bundle to dist/ (or .\publish.cmd)
.\scripts\Publish-Desktop.ps1 -Zip   # invoke the PowerShell publish script directly
```

Point the app at another profile folder with the `DECISION_PROFILES_DIR` environment variable or the `--profiles` argument. See the [manual](docs/manual/index.en.html) for a full UI walkthrough.

## License

TBD (will be added before release)
