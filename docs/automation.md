[README](../README.md) · [Setup](setup.md) · [User guide](workflows.md) · [Automation](automation.md) · [日本語](automation.ja.md)

# CLI, PowerShell, and MCP

## Test profiles from the CLI

Run these commands in the extracted Windows folder. From the repository root, replace `.\Decision.Cli.exe` with `dotnet run --project src/Decision.Cli --` to run from source.

```powershell
.\Decision.Cli.exe list
.\Decision.Cli.exe test --mode mock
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

From the repository root, the [PowerShell wrapper](../scripts/Invoke-Decision.ps1) returns a result object.

```powershell
$result = .\scripts\Invoke-Decision.ps1 -Profile $profileKey -Text (Read-Host "Text") -Mode live
$result.route
```

## Connect over MCP

1. Open **MCP / CLI integration** in the sidebar and choose your project folder.
2. Review the change and register the server in `.mcp.json`.
3. Call `list_decision_profiles` from your agent to verify that it can see the intended key.

Use `run_decision_profile` for one decision and `run_decision_tests` for tests. For a folder, preview the input with `run_decision_folder` and `dryRun: true`, then set it to `false` to process the files.

Find pipelines with `list_decision_pipelines` and run them with `run_decision_pipeline`. Set `trial: true` to try up to three items without follow-up actions.
