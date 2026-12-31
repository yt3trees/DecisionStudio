[README](../README.md) · [Setup](setup.md) · [User guide](workflows.md) · [Automation](automation.md) · [日本語](automation.ja.md)

# CLI, PowerShell, and MCP

## Test profiles from the CLI

On Windows, run these commands in the extracted folder. From the repository root, replace `.\Decision.Cli.exe` with `dotnet run --project src/Decision.Cli --` to run from source.

```powershell
.\Decision.Cli.exe list
.\Decision.Cli.exe test --mode mock
```

On macOS or Linux, use the bundled binary inside the app bundle (on macOS: `/Applications/Decision Studio.app/Contents/Resources/app/Decision.Cli`) or run from source:

```sh
CLI="/Applications/Decision Studio.app/Contents/Resources/app/Decision.Cli"
"$CLI" list
"$CLI" test --mode mock
```

Use `list` to find profile keys. With no key, `test` checks every profile and exits with a nonzero code on failure, suitable for CI.

## Run your own data

The following commands use live decisions. Use `run` for one item or `pipeline-run` for a batch. Review inputs, scripts, and follow-up actions before running a pipeline.

```powershell
$profileKey = Read-Host "Profile key"
.\Decision.Cli.exe run $profileKey --text (Read-Host "Text") --mode live

.\Decision.Cli.exe pipelines
$pipelineKey = Read-Host "Pipeline key"
.\Decision.Cli.exe pipeline-run $pipelineKey --mode live --output .\results.xlsx
```

On macOS or Linux:

```sh
CLI="/Applications/Decision Studio.app/Contents/Resources/app/Decision.Cli"
printf "Profile key: "; read -r profile_key
printf "Text: "; read -r text
"$CLI" run "$profile_key" --text "$text" --mode live

"$CLI" pipelines
printf "Pipeline key: "; read -r pipeline_key
"$CLI" pipeline-run "$pipeline_key" --mode live --output ./results.xlsx
```

From the repository root, the [PowerShell wrapper](../scripts/Invoke-Decision.ps1) returns a result object.

```powershell
$result = .\scripts\Invoke-Decision.ps1 -Profile $profileKey -Text (Read-Host "Text") -Mode live
$result.route
```

## Schedule on macOS or Linux

The GUI's built-in scheduler uses Windows Task Scheduler. On macOS, use `launchd`; on Linux (or macOS), you can also use `cron`. Pass explicit paths (`--profiles`, `--pipelines`) and load any API keys through environment variables.

### macOS (`launchd`)

Save a plist such as `~/Library/LaunchAgents/io.github.yt3trees.decisionstudio.daily.plist`:

```xml
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>io.github.yt3trees.decisionstudio.daily</string>
  <key>ProgramArguments</key>
  <array>
    <string>/Applications/Decision Studio.app/Contents/Resources/app/Decision.Cli</string>
    <string>pipeline-run</string>
    <string>Sample/my-pipeline</string>
    <string>--profiles</string><string>/Users/you/Library/Application Support/DecisionStudio/workspace/profiles</string>
    <string>--pipelines</string><string>/Users/you/Library/Application Support/DecisionStudio/workspace/pipelines</string>
    <string>--mode</string><string>live</string>
  </array>
  <key>StartCalendarInterval</key>
  <dict><key>Hour</key><integer>9</integer><key>Minute</key><integer>0</integer></dict>
  <key>StandardOutPath</key><string>/Users/you/Library/Logs/DecisionStudio/daily.log</string>
  <key>StandardErrorPath</key><string>/Users/you/Library/Logs/DecisionStudio/daily.err.log</string>
</dict>
</plist>
```

Load it with `launchctl load ~/Library/LaunchAgents/io.github.yt3trees.decisionstudio.daily.plist` (or `launchctl bootstrap gui/$(id -u) <plist>`).

### Linux / macOS (`cron`)

```cron
0 9 * * * /path/to/Decision.Cli pipeline-run Sample/my-pipeline --profiles /path/to/profiles --pipelines /path/to/pipelines --mode live >> /tmp/decision-daily.log 2>&1
```

## Connect over MCP

1. Open **MCP / CLI integration** in the sidebar and choose your project folder.
2. Review the change and register the server in `.mcp.json`.
3. Call `list_decision_profiles` from your agent to verify that it can see the intended key.

Use `run_decision_profile` for one decision and `run_decision_tests` for tests. For a folder, preview the input with `run_decision_folder` and `dryRun: true`, then set it to `false` to process the files.

Find pipelines with `list_decision_pipelines` and run them with `run_decision_pipeline`. Set `trial: true` to try up to three items without follow-up actions.

### Least-privilege MCP configuration

In external MCP mode (`Decision.Mcp`), file and folder access is restricted to the workspace roots (`profiles` / `pipelines` and the parent workspace directory) by default, and automatic script execution (`allowScripts: true`) is disabled unless explicitly opted in.

- Add extra allowed folders only when needed via `--allowed-root <path>` or `DECISION_MCP_ALLOWED_PATHS` (separated by `:` on macOS/Linux or `;` on Windows).
- Enable `allowScripts: true` only for trusted pipelines via `--allow-scripts` or `DECISION_MCP_ALLOW_SCRIPTS=1`.
- Dangerous OS/runtime environment variables (`DYLD_*`, `LD_*`, `PYTHON*`, `PATH`, `BASH_ENV`, `NODE_OPTIONS`, `*_PROXY`, etc.) are always rejected in pipeline definitions and secret updates.
