[README](../README.md) · [Setup](setup.md) · [User guide](workflows.md) · [Automation](automation.md) · [日本語](workflows.ja.md)

# Using Decision Studio

## Check a list or a set of documents

1. Drop files on Home or paste text. Enter one question per line and select **Get the answers** to open **Ask in bulk**.
2. Check the answer format for each question. For yes/no questions, specify what counts as a yes.
3. Review the provider, item count, and columns above the table. Likely names and contact details are excluded by default. Check free text for information you want to keep private before starting.
4. Compare answers with the source material. Editing a question resets that column. Changing the columns sent to the AI resets all answers.

## Repeat the check

Select **Use every time**, choose which answers need human review, and set the input location for future runs. The profile stores your questions and routing rules. The pipeline stores the input location and processing steps.

Open **Use** and try up to three items. Trials send data to the selected AI provider but skip follow-up actions and leave the review queue unchanged. Check the results, input scope, and actions before running the full set.

## Review a decision

Select a row to compare the reason with the original input. For pending decisions, accept the AI result or select and confirm another outcome. Actions that require approval still need separate approval in the review queue.

## Change decision rules

Edit the questions, thresholds, and route order in the profile. The first matching route wins. Save inputs and expected routes as tests to catch unintended changes.

- **Mock** checks the rules against answers stored in your tests.
- **Live** checks whether real AI answers lead to the expected routes.

## Change inputs and follow-up actions

Open **Edit** on the pipeline. Preprocessing can extract fields or calculate totals. If those results already determine an outcome, a branch can skip AI. Each route can write files or call another profile.

![Pipeline editor with conditional branches](images/pipeline-expenses-en.png)

Press **F1** in the app to open the [manual](manual/index.en.html).
