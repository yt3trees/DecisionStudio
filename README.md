# Decision Studio

English | [日本語](README.ja.md)

Treat AI judgement calls as testable config files, not prompts.

A **pipeline** defines the steps from reading data to exporting results. At the decision step, it uses a **profile** that defines the questions and rules. You can reuse the same profile across multiple pipelines.

![An expense pipeline reads a CSV file. The profile combines receipt checks and AI answers to route each claim for return, review, or approval. The pipeline then exports the results.](docs/images/overview.svg)

Profiles are stored as JSON. Tune them in the visual flow editor, verify their behavior with unit tests, and call them directly from Claude Code / GitHub Copilot (MCP), the CLI, or PowerShell.

## Why

Ask an agent to "stop if this looks dangerous" in free text and both the criteria and the output format drift from run to run.

The AI answers a fixed set of questions about the input in parallel. Decision Studio checks the answers against your rules in order and selects the first matching route.

- Three question kinds: `boolean` (yes/no probability), `choice` (classification), `score` (ordered levels)
- Routes such as `block` / `review` / `allow` are picked by a threshold plus a "review zone" just below it (`warnBand`)
- Answers come from the GitHub Copilot SDK `decisions.ask` API as structured probabilities, not prose

Test cases that pass only barely are reported as `WARN`, so you notice decisions that work by luck.

![Decision Studio](docs/images/screenshot.png)

## Features

- Start from a goal: Home asks what you want to sort or check, the AI interviews you one question at a time and builds the profile and pipeline, and you try up to 3 records before running everything
- Use or edit: a saved pipeline opens on a plain screen to run it and read each result with its reason. Say a result is wrong and the AI proposes the fix; switch to Edit for the flow and settings
- One profile, every surface: the GUI, MCP tools, CLI and unit tests all read the same `*.decision.json`, which diffs cleanly in Git
- Mock and Live modes: Mock runs offline, for free, in milliseconds, so you can design questions and routes and run tests in CI. Switch to Live to check real model accuracy
- Visible flow & analytics: input, questions, gate and route are drawn as a graph; drag the threshold slider to preview route switches, and inspect pass-rate scorecards, confusion matrices, and saved-vs-draft diffs in Tests
- Decide what happens when the model is unsure: route on confidence, the top-2 margin or a tie, and send only unsure answers to a stronger model (STEP 4). The Tests tab's "Automation vs accuracy" card shows which confidence is high enough to automate
- Keep deterministic checks away from the model: route conditions can compare fields of the JSON input (such as checks computed in preprocessing), so anything a calculation settles routes reliably
- In-app AI chat & MCP: click AI (Ctrl+J) in the header to co-author profiles, pipelines, and sample inputs with Claude Code CLI or GitHub Copilot SDK via safe diff proposals, or call the stdio MCP server from external agents
- Node-canvas pipelines: generate records from folders, files, PowerShell / Python preprocessing scripts, or previous runs; branch records deterministically after preprocessing (without calling AI) into multiple decision profiles or AI-skip direct post-actions; stream evaluations; wire route lanes and nested chained post-actions; edit scripts with variable chips, `/` autocomplete, and an expanded modal editor; switch between table and board views with a threshold histogram; and export to CSV, Excel (`.xlsx`), or JSON
- LLMs and agents around the decision: extract JSON fields from unstructured text with a light LLM in preprocessing (`preprocess.llm`), and after the decision write comments, reports or files with Claude Code / GitHub Copilot (`actionType: "llm"` / `"agent"`). Agents run only after approval, and only file tools inside their work folder are allowed
- Connectors: read and write Excel, SQL Server, GitHub, Jira and Outlook, and notify Teams / Slack without writing scripts, or add your own under `connectors/` ([sample](samples/connectors/README.md))
- Built for agents: each route can return `agentAction` (`proceed` / `ask_human` / `stop`), and JSON profiles declare their input shape with `inputSchema`, so an agent calling over MCP builds the input without guessing and knows what to do next
- Scheduled runs & portable bundles: run a pipeline at an interval while the app is open, or register / update / remove a Windows scheduled task from the pipeline editor. Export one pipeline with only what it needs so people without the app can run it with `run.cmd`
- Desktop app & configurable storage: runs as a Windows WebView2 window app (self-contained publishable) or via `./dotnet-run.sh` on macOS / Linux, with a configurable and persistent profiles storage folder in GUI Settings
- You can write instructions in any language. The sample profiles include English and Japanese examples.

## Quick start

Prebuilt Windows (win-x64) zips are on GitHub Releases: `Latest Build` is rebuilt from every push to `main`, and `v*` tags get their own release. Unzip and start `DecisionStudio.exe`.

Signed builds check for updates at startup and every six hours and download them in the background. **Help → Updates** offers Stable, Latest (main), or Off (manual checks only). The default matches your installed release. Older or unsigned installations require a one-time manual upgrade to a signed ZIP.

Choose **Restart to update** to restore the previous files if the new window fails to load. Optional **Apply on exit** skips startup verification and is off by default. Save edits and finish pipeline, CLI, and MCP work first. Updates leave your own definitions, samples you edited, and `history` alone. The first start after an update adds new bundled samples and refreshes the ones you have not edited; samples you deleted stay deleted. See [release signing](docs/updates.md).

To run from source you need the .NET 10 SDK. Live mode needs a GitHub Copilot account (or a Jev / OpenAI / Foundry key, see below).

```powershell
git clone <this-repo>
cd DecisionStudio
dotnet run --project src/Decision.Web     # http://localhost:5000 (Windows: .\dotnet-run.cmd / macOS & Linux: ./dotnet-run.sh)
```

The Web GUI and API answer only when opened from this PC as localhost or 127.0.0.1 (requests for any other host name get 400). To serve another host name, start it with `--AllowedHosts "localhost;<host>"`. There is no authentication, so do this only on a trusted network.

On Windows you can also run it as a window app:

```powershell
dotnet run --project src/Decision.Desktop # or .\desktop-run.cmd
```

`profiles/Sample/` includes English and Japanese profiles and tests for command safety, PR risk, bug triage, inquiry routing, finance checks, and more (Japanese IDs end with `-ja`). `pipelines/Sample/` includes ready-to-run sample pipelines covering multi-stage chaining, invoice/expense preprocessing checks, deterministic branching with AI-skip (`Sample/multi-branch-triage-sample`), LLM / agent steps (`Sample/ai/`), and Japanese ERP design-review workflows over Excel (`Sample/erp/`).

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

Profiles that agents call can also carry:

- `agentAction` on every route (`proceed` / `ask_human` / `stop`) and `onErrorAction` on the profile, returned in the result so the agent knows its next step
- `contextKind: "json"` with an `inputSchema` (a JSON Schema subset). Inputs that do not match are still judged and reported in `inputWarnings`
- `note` on questions and routes: memos for editors that never reach the model or the result

Unit tests live next to it in `*.tests.json`: a list of inputs and the route you expect.

## Pipelines (preprocessing, mechanical branching, AI decisions & post-actions)

Pipelines separate reusable decision rules (`profiles/**/*.decision.json`) from data ingestion, preprocessing, and follow-up actions (`pipelines/**/*.pipeline.json`). Instead of judging one file at a time, you can expand folders, CSV/Excel rows, log blocks, or previous run results into records and wire the entire batch workflow on a visual node canvas.

```text
STEP 1 Input (Folder / Files / Script / Previous result)
  │
  ▼
STEP 2 Preprocess & AI input (PowerShell / Python deterministic checks, optional LLM extraction + template)
  │
  ├── Single profile ────────────────────────────────────────────┐
  │                                                              ▼
  └── STEP 2.5 Conditional branches (0 AI calls)            STEP 3 Decision (AI)
        ├── Settled mechanically (dupes, missing, small) ──> Skip AI (0 API cost) ──┐
        └── Route by category ──> Specialized AI profile A / B / ...                │
                                    │                                               │
                                    ▼                                               ▼
                              STEP 4 Post-actions (per-route scripts / LLM / agents / chained profiles / global summary)
```

- STEP 1 Input: gather records from a folder, selected files, a generator script, or a previous run, with automatic CSV/JSON array expansion and exclude/keyword/size/limit filters
- STEP 2 Preprocess & AI input: run PowerShell or Python scripts for deterministic checks (totals, tax math, date order, duplicates, master lookups) and pass structured JSON (`checks`) so the AI only handles semantic judgement. For free-form text such as emails, turn on LLM structured extraction (`preprocess.llm` with an `outputSchema`) to pull fields out with a light model before the decision
- STEP 3 Decision (Single profile / Conditional branches): judge every record with one profile, or switch to Conditional branches to route records mechanically without AI into multiple specialized profiles. Mark mechanically settled branches as Skip AI (direct post-actions) to bypass the model at zero API cost
- STEP 4 Post-actions & chaining: attach PowerShell / Python scripts (batch `$Records` or per-item `$Record`, with approval prompts enabled by default) or chain into another decision profile per route, plus global completion actions across all branches. `llm` steps write text per record or once per batch, and `agent` steps let Claude Code / GitHub Copilot read and write files in a work folder (approval required). With `outputSchema`, their answers become record fields that later steps can read. Mock mode never calls the engines
- Scheduling: "Run on a schedule while Decision Studio is open" (`schedule.enabled`) runs the pipeline every `intervalMinutes`. From the editor you can also register, update, or remove a Windows scheduled task after confirming it, or copy the registration PowerShell / save the task XML. Do not enable both at once
- Results & analysis: watch records stream live, switch between Table and Board views, filter by branch chips, preview threshold shifts on the histogram, inspect each record's trail, and export to CSV, Excel (`.xlsx`), or JSON

![Conditional branching and AI-skip on the Pipeline canvas](docs/images/pipeline-branches-en.png)

### Sample pipelines (`pipelines/Sample/`)

| Pipeline key | What it demonstrates |
|---|---|
| `Sample/multi-branch-triage-sample` | Mechanical preprocessing + 5-way deterministic routing: 2 AI-skip branches and 3 specialized AI profiles with global summary aggregation (self-contained, ready to run) |
| `Sample/invoice-risk-batch` | Deterministic invoice math, duplicate & vendor master checks in preprocessing, followed by AI semantic check |
| `Sample/expense-claim-batch` | Row-by-row expense CSV checks with hold/review exports and ground-truth comparison |
| `Sample/pr-to-security-chain-sample` | Multi-stage chaining from PR risk routes into security and bug-triage profiles with nested post-actions |
| `Sample/log-triage-sample` | Script-generated log records triaged in batch |
| `Sample/design-review-sample` | Batch review of design documents and change summaries |
| `Sample/excel/excel-to-excel-*` | Three Excel read/write templates (`ImportExcel`, Excel COM, Python) |
| `Sample/ai/llm-preprocess-extract-sample` | STEP 2 LLM structured extraction from free-form inquiry emails, then routing |
| `Sample/ai/llm-review-comment-sample` | LLM post-actions: review comments, safer alternatives for blocked commands, and an overall summary |
| `Sample/ai/agent-blocked-report-sample` | An agent reads the operations policy in its work folder and writes a Markdown report on blocked commands |
| `Sample/ai/triage-agent-redecide-sample` | Triage -> Enrich -> Re-decide: only `review` records get an agent investigation, followed by a second decision |
| `Sample/erp/erp-*` | Japanese ERP design reviews over Excel (Fit & Gap add-on gate, field mapping check, interface / batch resilience) that write verdict columns and colors back to a copy of the workbook |

### Distributing a pipeline as a portable bundle

For people who do not want to install the app, export one pipeline with only the profiles it needs. The recipient unzips it, puts files in `input/`, and runs `run.cmd`; results go to `output/` as `.xlsx` / `.json`. Recipients are assumed to have Claude Code or GitHub Copilot.

```powershell
Decision.Cli.exe export-pipeline Sample/invoice-risk-batch [--out <dir>] [--definitions-only] [--no-tests] [--include-input-samples] [--no-zip]
```

The same export is available in the GUI via the pipeline screen's "Export portable bundle" button, and to agents through the MCP tools `preview_pipeline_export` (read-only check of what is included and what to fix first) and `export_pipeline_portable`. Choose between bundling the executable (about 430 MB, nothing to install) or definitions only (a few KB). For pipelines with LLM / agent post-actions, the recipient picks Claude Code or GitHub Copilot at run time. See "Distributing a pipeline as a portable bundle" in the manual for details.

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

Pipelines can also be previewed and executed from the CLI with Excel export:

```powershell
dotnet run --project src/Decision.Cli -- pipelines
dotnet run --project src/Decision.Cli -- pipeline-preprocess Sample/multi-branch-triage-sample
dotnet run --project src/Decision.Cli -- pipeline-run Sample/multi-branch-triage-sample --mode mock --output .\out\result.xlsx
```

Other pipeline options and commands:

- `pipeline-run`: `--input <dir>` reads another folder, `--ai-engine claude|copilot` runs every LLM / agent step on one engine, `--approve <id,...>` / `--approve-all` approve steps that need confirmation, `--allow-scripts` runs scripts unattended
- `pipeline-schedule <key> [--interval-minutes 1..10080]`: prints PowerShell that registers a repeating Windows task (daily at 09:00 when the interval is omitted)
- `export-pipeline` / `portable-run`: export a portable bundle, and run one (used by the bundle's `run.cmd`)

### MCP (Claude Code / GitHub Copilot)

Open "MCP / CLI integration" in the sidebar, enter your project folder, review the change and register it in `.mcp.json`. Other servers in the file stay. To write it by hand:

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
| `run_decision_folder` | Judge every file under a folder (supports `dryRun`; `detail: "full"` returns everything) |
| `get_authoring_guide` / `get_decision_profile` / `save_decision_profile` | Read and write profiles. `view: "contract"` returns only what a caller needs, and `edits` saves only what changes |
| `list_decision_profiles` / `ask_decision_adhoc` | List profiles, ask unregistered questions directly |
| `list_decision_pipelines` / `get_decision_pipeline` / `save_decision_pipeline` / `run_decision_pipeline` / `list_pipeline_runs` | Read, write, run, and inspect saved pipelines and runs. `inputFiles` / `inputText` hand over files or text for one run; `trial` judges up to 3 records |
| `list_pending_reviews` / `list_definition_versions` / `get_definition_version` | Read items that wait for a person, and earlier versions of definitions (read-only) |
| `check_script_dependencies` | Check which PowerShell modules / Python packages a pipeline script needs and whether they are installed (never installs) |
| `preview_pipeline_export` / `export_pipeline_portable` | Preview and write a portable bundle of a pipeline |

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
  Decision.Cli/       list / models / run / test / pipelines / pipeline-preprocess / pipeline-run / pipeline-schedule / export-pipeline / portable-run
  Decision.Tests/     xUnit tests
  Decision.UiTests/   browser UI tests (Playwright)
profiles/Sample/      sample profiles and tests
pipelines/Sample/     sample pipelines (*.pipeline.json)
docs/manual/          user manual (also opens with F1 in the app)
scripts/              Invoke-Decision.ps1, Publish-Desktop.ps1, sample daily workflow
.github/workflows/    publish.yml (tests + win-x64 zip to GitHub Releases)
dotnet-run.cmd / .sh  Web GUI launch scripts (Windows / macOS & Linux)
publish.cmd           one-click self-contained (.exe) publish wrapper
```

## Development

```powershell
dotnet test DecisionStudio.slnx
.\publish.cmd -Zip                   # publish self-contained .exe bundle to dist/ (or .\publish.cmd)
.\scripts\Publish-Desktop.ps1 -Zip   # invoke the PowerShell publish script directly
```

`Decision.UiTests` drives the GUI in an installed Microsoft Edge by default (`DECISION_UI_CHANNEL` picks another browser, `DECISION_UI_HEADED=1` shows it). Set `DECISION_SKIP_UI_TESTS=1` to skip them.

The publish output has three single-file executables (`DecisionStudio.exe`, `Decision.Mcp.exe`, `Decision.Cli.exe`), each bundling the .NET runtime and its native libraries. The GitHub Copilot runtime (`runtimes\<rid>\native`), `wwwroot`, `docs`, `profiles` and `pipelines` stay as folders next to them: the Copilot SDK starts `copilot.exe` from disk, and the web assets and profiles are files you can edit. Keep the whole folder together when you copy it.

Change and persist the profiles folder from Settings → Profiles folder in the Sidebar, or override it with `DECISION_PROFILES_DIR` or `--profiles` (precedence: `--profiles` > `DECISION_PROFILES_DIR` > GUI setting > default `profiles/`). See the [manual](docs/manual/index.en.html) for a full UI walkthrough.

## License

[MIT License](LICENSE)

Licenses of the bundled libraries are in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt), which is also in the distributed ZIP.
