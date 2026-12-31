[README](../README.md) · [Setup](setup.md) · [User guide](workflows.md) · [Automation](automation.md) · [日本語](setup.ja.md)

# Setup and AI providers

## Windows

Extract the Windows x64 ZIP from [Releases](https://github.com/yt3trees/DecisionStudio/releases) and run `DecisionStudio.exe`. Keep the extracted folder together if you move the app.

## Mac

Requires macOS 14 or later. From [Releases](https://github.com/yt3trees/DecisionStudio/releases), download `DecisionStudio-osx-arm64.dmg` for Apple silicon or `DecisionStudio-osx-x64.dmg` for an Intel Mac, open it, and drag Decision Studio to Applications.

macOS blocks the first start of a build that Apple has not notarized. Close the warning, then choose Open Anyway in System Settings → Privacy & Security.

- Profiles, pipelines, samples, and history are kept in `~/Library/Application Support/DecisionStudio/workspace`. Open it with File → Open Data Folder. Replacing the app does not touch it.
- PowerShell scripts need PowerShell 7 (`brew install powershell`).
- The built-in SQL Server and Outlook connectors, scripts that use Excel or Outlook COM, Windows OCR, scheduling through Windows Task Scheduler, and portable export work on Windows only.
- There are no automatic updates. Choose Decision Studio → Get the Latest Version and replace the app with the new one.
- If the app does not start, see `~/Library/Logs/DecisionStudio/server.log`.

### Uninstalling on macOS

Quit Decision Studio and remove the following paths for a clean uninstall:

- `/Applications/Decision Studio.app`
- `~/Library/Application Support/DecisionStudio/` (workspace, `settings.json`, `pipeline-secrets.json`, `guard-endpoint.json`)
- `~/.local/share/DecisionStudio/` (legacy settings/secrets from earlier builds, if present)
- `~/Library/Logs/DecisionStudio/`
- `~/Library/Preferences/io.github.yt3trees.decisionstudio.plist`

## Connect a provider

Choose a provider under **Settings → Decision engine** and check the connection. A model specified in a profile overrides the default.

| Provider | What you need |
|---|---|
| GitHub Copilot | Sign in with an account that has Copilot access |
| Jev | API key (`TYPESAFE_API_KEY`) |
| OpenAI | API key (`OPENAI_API_KEY`) and optionally a custom `OPENAI_BASE_URL` |
| Microsoft Foundry | Endpoint (`AZURE_OPENAI_ENDPOINT`), API key (`AZURE_OPENAI_API_KEY`), and deployment name |

API keys and pipeline secrets entered in Settings are encrypted per-user with Windows DPAPI on Windows (`%LOCALAPPDATA%\DecisionStudio\`), and stored as plaintext with owner-only (`0600`) file permissions on macOS (`~/Library/Application Support/DecisionStudio/`) and Linux (`~/.local/share/DecisionStudio/`). To keep API keys out of the settings file, leave the key fields blank and set the environment variables before launch.

Batch questions and the **Use** view of a pipeline run live decisions. To check rules before connecting a provider, run profile tests in Mock mode.

## Run from source

Install the .NET 10 SDK and run this from the repository root.

```sh
dotnet run --project src/Decision.Web
```

Open [localhost:5000](http://localhost:5000). Keep the web UI and API local because they have no authentication. On Windows, run `dotnet run --project src/Decision.Desktop` for the desktop app.

Change the profiles folder in Settings. The app checks `--profiles` first, then `DECISION_PROFILES_DIR`, then the saved setting, and finally `profiles/`.

## Updates and development

In signed Windows builds, **Help → Updates** lets you choose Stable, Latest (main), or manual checks. Save your edits and finish pipeline, CLI, and MCP runs before updating. Older unsigned installations need a one-time manual upgrade to a signed ZIP.

- Run `dotnet test DecisionStudio.slnx` for the test suite. UI tests use Microsoft Edge by default. Set `DECISION_SKIP_UI_TESTS=1` to skip them.
- Run `.\publish.cmd -Zip` to build a Windows ZIP in `dist/`. See [release signing and updates](updates.md).
- On a Mac, run `scripts/publish-mac.sh` to build a DMG in `dist/`. It needs the .NET 10 SDK and the Xcode command line tools.
