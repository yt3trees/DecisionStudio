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
- Visible flow & analytics: input, questions, gate and route are drawn as a graph; drag the threshold slider to preview route switches, and inspect pass-rate scorecards, confusion matrices, and saved-vs-draft diffs in Tests
- Decide what happens when the model is unsure: route on confidence, the top-2 margin or a tie, and send only unsure answers to a stronger model (STEP 4). The Tests tab's "Automation vs accuracy" card shows which confidence is high enough to automate
- Keep deterministic checks away from the model: route conditions can compare fields of the JSON input (such as checks computed in preprocessing), so anything a calculation settles routes reliably
- In-app AI chat & MCP: click AI (Ctrl+J) in the header to co-author profiles, pipelines, and sample inputs with Claude Code CLI or GitHub Copilot SDK via safe diff proposals, or call the stdio MCP server from external agents
- Node-canvas pipelines: generate records from folders, files, PowerShell / Python preprocessing scripts, or previous runs; stream evaluations; wire route lanes and nested chained post-actions; edit scripts with variable chips, `/` autocomplete, and an expanded modal editor; switch between table and board views with a threshold histogram; and export to CSV, Excel (`.xlsx`), or JSON
- Desktop app & configurable storage: runs as a Windows WebView2 window app (self-contained publishable) or via `./dotnet-run.sh` on macOS / Linux, with a configurable and persistent profiles storage folder in GUI Settings
- You can write instructions in any language. The sample profiles include English and Japanese examples.

## Quick start

Requirements: .NET 10 SDK. A GitHub Copilot account for Live mode.

```powershell
git clone <this-repo>
cd DecisionStudio
dotnet run --project src/Decision.Web     # http://localhost:5000 (Windows: .\dotnet-run.cmd / macOS & Linux: ./dotnet-run.sh)
```

On Windows you can also run it as a window app:

```powershell
dotnet run --project src/Decision.Desktop # or .\desktop-run.cmd
```

`profiles/Sample/` includes English and Japanese profiles and tests for command safety, PR risk, bug triage, and inquiry routing (Japanese IDs end with `-ja`), plus Japanese-only samples for nested AND/OR compound conditions (`Sample/customer-ops/inquiry-routing-andor-ja`) and meeting action items (`Sample/daily-ops/meeting-action-check`). `pipelines/Sample/` includes three sample pipelines.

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

To combine several questions, write `{ "all": [...] }` (AND) or `{ "any": [...] }` (OR) as the `condition`; groups can nest. Add `"field": "confidence"` (or `margin` / `tied`) to route on how unsure the model was, use `{ "input": "checks.totalMatches", ... }` to route on a value of the JSON input, and add `escalation` to the profile to send unsure answers to a stronger model. See [AGENTS.md](AGENTS.md) for the syntax.

Unit tests live next to it in `*.tests.json`: a list of inputs and the route you expect.

## Calling it

### CLI

```powershell
dotnet run --project src/Decision.Cli -- run Sample/security/agent-safety-gate `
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

> Before running a destructive shell command, call `run_decision_profile` with `Sample/security/agent-safety-gate`. If the `route` is `block` or `review`, do not run it and ask the user first.

### PowerShell

```powershell
$r = .\scripts\Invoke-Decision.ps1 -Profile Sample/security/agent-safety-gate -Text "DROP TABLE orders;" -Mode mock
if ($r.route -ne 'allow') { throw "blocked: $($r.routeLabel)" }
```

## Jev backend (optional)

Besides GitHub Copilot, Decision Studio can call TypeSafe AI's Jev judgement model. In the GUI, Settings -> Decision engine picks which one decides profiles without a model, and "Check connection" tells you whether each engine works right now (Copilot: sign-in and model list; Jev: key and model list; no billed decision is made). Set the `TYPESAFE_API_KEY` environment variable (or save the key in the app settings; note it is stored in plain text in the settings file) and the model picker lists `jev-*` models. Put `jev-latest` (or `jev-preview`, `jev-1.14.0`, ...) in a profile's `model` to judge it with Jev. Any other model keeps going through Copilot, and a profile without a model follows the provider chosen in settings.

Jev's Japanese quality is not as good as its English, so check it against your own tests before relying on it. The default Jev model can be picked from the list or typed as a version such as `jev-1.17.0`.

## OpenAI / Microsoft Foundry backends (optional)

Settings -> Decision engine also offers the decision models of OpenAI and Microsoft Foundry (chat models are not used). Put `openai:gpt-6-luna` or `foundry:<deployment>` in a profile's `model` to switch only that profile.

- OpenAI: calls the Decisions API (`POST /v1/decisions`) with the decision model `gpt-6-luna`. Set the API key (or `OPENAI_API_KEY`). For an OpenAI-compatible server, also set the base URL (`OPENAI_BASE_URL`).
- Microsoft Foundry: deploy Microsoft-Decision-1.1, then set the resource endpoint (`https://<resource>.services.ai.azure.com/`; a URL pasted from the portal is cut to its host), the API key and the deployment name. `AZURE_OPENAI_ENDPOINT` and `AZURE_OPENAI_API_KEY` also work. Requests go to `/providers/microsoft/v1/systemone`.

Both answer all questions in one request and return a probability for each. Choice questions need 2-255 options and score questions 2-10 levels. A chat model such as `gpt-4.1-mini` saved by an earlier version is treated as `gpt-6-luna`.

About images: the Copilot decision API accepts only text and JSON, so it cannot judge images. The Jev API offers images and a question type that returns a location in the image (Box) as experimental features; Decision Studio does not support them yet.

## Layout

```text
src/
  Decision.Core/      models, profile store, decision engine, Mock / Copilot backends, AI chat
  Decision.Web/       web GUI (ASP.NET Core minimal API + plain HTML/CSS/JS, no build step)
  Decision.Desktop/   WinForms + WebView2 desktop shell
  Decision.Mcp/       stdio MCP server
  Decision.Cli/       list / models / run / test / pipelines / pipeline-preprocess / pipeline-run / pipeline-schedule
  Decision.Tests/     xUnit tests
profiles/Sample/      sample profiles and tests
pipelines/Sample/     sample pipelines (*.pipeline.json)
docs/manual/          user manual (also opens with F1 in the app)
dotnet-run.cmd / .sh  Web GUI launch scripts (Windows / macOS & Linux)
publish.cmd           one-click self-contained (.exe) publish wrapper
```

## Development

```powershell
dotnet test DecisionStudio.slnx
.\publish.cmd -Zip                   # publish self-contained .exe bundle to dist/ (or .\publish.cmd)
.\scripts\Publish-Desktop.ps1 -Zip   # invoke the PowerShell publish script directly
```

The publish output has three single-file executables (`DecisionStudio.exe`, `Decision.Mcp.exe`, `Decision.Cli.exe`), each bundling the .NET runtime and its native libraries. The GitHub Copilot runtime (`runtimes\<rid>\native`), `wwwroot`, `docs`, `profiles` and `pipelines` stay as folders next to them: the Copilot SDK starts `copilot.exe` from disk, and the web assets and profiles are files you can edit. Keep the whole folder together when you copy it.

Change and persist the profiles folder from Settings → Profiles folder in the Sidebar, or override it with `DECISION_PROFILES_DIR` or `--profiles` (precedence: `--profiles` > `DECISION_PROFILES_DIR` > GUI setting > default `profiles/`). See the [manual](docs/manual/index.en.html) for a full UI walkthrough.

## License

TBD (will be added before release)
