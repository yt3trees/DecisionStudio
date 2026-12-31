# Decision Studio

English | [日本語](README.ja.md) · [Download (Windows / macOS)](https://github.com/yt3trees/DecisionStudio/releases) · [User guide](docs/workflows.md)

Decision Studio checks spreadsheets and documents with AI, then routes each item according to your rules. For expense claims, it can compare receipt totals and use AI to assess the stated business purpose, then route each claim for approval, review, or return.

![An expense pipeline checks receipt totals, combines the results with AI answers, and applies the profile’s rules to route each claim.](docs/images/overview.svg)

A **pipeline** defines the steps from input to output. A **profile** defines the questions and decision rules. You can test a profile independently and reuse it across pipelines.

## Ask questions about your data

The app runs on your computer and sends the data needed for live decisions to the AI provider you choose.

1. Drop an Excel file, CSV, or PDF on Home, or paste text.
2. Write one question per line and select **Get the answers**.
3. Check the provider, columns, and item count before you start. Each question gets its own column so you can compare answers across rows.

![Home with an expense claims CSV and two questions entered on separate lines](docs/images/start.png)

Select **Use every time** to save the questions and routing rules for future runs.

## Edit rules and workflows

| Adjust decision rules in a profile | Edit the steps in a pipeline |
|---|---|
| [![Questions, thresholds, and the selected route](docs/images/profile-inquiry-en.png)](docs/images/profile-inquiry-en.png) | [![Pipeline inputs, branches, and follow-up actions](docs/images/pipeline-expenses-en.png)](docs/images/pipeline-expenses-en.png) |

## Installation and guides

On Windows x64, download the ZIP from [Releases](https://github.com/yt3trees/DecisionStudio/releases), extract it, and run `DecisionStudio.exe`. On a Mac (macOS 14 or later), open the DMG from the same page and drag the app to Applications; see [Setup](docs/setup.md#mac) for the first start. Press **F1** in the app to open the manual.

- [Connect an AI provider, run from source, and update the app](docs/setup.md)
- [Save questions, test decisions, and review results](docs/workflows.md)
- [Run decisions from the CLI, PowerShell, or MCP](docs/automation.md)

[GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.txt)
