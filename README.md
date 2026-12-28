# Decision Studio

English | [日本語](README.ja.md) · [Download for Windows](https://github.com/yt3trees/DecisionStudio/releases) · [User guide](docs/workflows.md)

Decision Studio checks spreadsheets and documents with AI, then routes each item according to your rules. The app runs on your computer and sends the data needed for live decisions to the AI provider you choose.

## Ask questions about your data

1. Drop an Excel file, CSV, or PDF on Home, or paste text.
2. Write one question per line and select **Get the answers**.
3. Check the provider, columns, and item count before you start. Each question gets its own column so you can compare answers across rows.

![Home with an expense claims CSV and two questions entered on separate lines](docs/images/start.png)

Select **Use every time** to save the questions and routing rules for future runs.

## How decisions work

A **pipeline** takes data from input to output. At the decision step it calls a **profile**, which defines the questions and rules. Multiple pipelines can share a profile.

![An expense pipeline checks receipt totals, combines the results with AI answers, and applies the profile’s rules to route each claim.](docs/images/overview.svg)

| Adjust decision rules in a profile | Edit the steps in a pipeline |
|---|---|
| [![Questions, thresholds, and the selected route](docs/images/screenshot.png)](docs/images/screenshot.png) | [![Pipeline inputs, branches, and follow-up actions](docs/images/pipeline-branches-en.png)](docs/images/pipeline-branches-en.png) |

## Installation and guides

On Windows x64, download the ZIP from [Releases](https://github.com/yt3trees/DecisionStudio/releases), extract it, and run `DecisionStudio.exe`. Press **F1** in the app to open the manual.

- [Connect an AI provider, run from source, and update the app](docs/setup.md)
- [Save questions, test decisions, and review results](docs/workflows.md)
- [Run decisions from the CLI, PowerShell, or MCP](docs/automation.md)

[MIT License](LICENSE) · [Third-party notices](THIRD-PARTY-NOTICES.txt)
