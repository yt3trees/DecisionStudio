using System.Globalization;
using System.Text;

namespace Decision.Core.Portable;

/// <summary>ポータブル出力に同梱する run.cmd・README.txt・CLAUDE.md / AGENTS.md の文面。</summary>
public static class PortableTemplates
{
    /// <summary>ASCII のみのバッチ。文字コードの問題を避けるため日本語は入れない。</summary>
    public static string RunCmd() => string.Join("\n",
    [
        "@echo off",
        "setlocal EnableExtensions",
        "chcp 65001 >nul",
        "rem Detect a double-click start (so a console window does not vanish) BEFORE anything else.",
        "rem Delayed expansion keeps &, quotes and parentheses in the command line from being parsed as syntax.",
        "set \"DS_PAUSE=\"",
        "setlocal EnableDelayedExpansion",
        "set \"DS_CL=!cmdcmdline!\"",
        "if not \"!DS_CL:%~0=!\"==\"!DS_CL!\" set \"DS_PAUSE=1\"",
        "endlocal & set \"DS_PAUSE=%DS_PAUSE%\"",
        "rem Relative input paths (run.cmd data) are relative to where the user ran this, not to this folder.",
        "set \"DECISION_CALLER_DIR=%CD%\"",
        "cd /d \"%~dp0\"",
        "rem Isolate from any installed Decision Studio: use only the profiles/pipelines in this folder.",
        "set \"DECISION_PROFILES_DIR=\"",
        "set \"DECISION_SETTINGS_FILE=%~dp0settings.local.json\"",
        "",
        "set \"EXE=%~dp0bin\\Decision.Cli.exe\"",
        "if exist \"%EXE%\" goto :found",
        "set \"EXE=\"",
        "if defined DECISION_CLI_PATH if exist \"%DECISION_CLI_PATH%\" set \"EXE=%DECISION_CLI_PATH%\"",
        "if defined EXE goto :found",
        "for /f \"delims=\" %%I in ('where Decision.Cli.exe 2^>nul') do if not defined EXE set \"EXE=%%I\"",
        "if defined EXE goto :found",
        "echo [ERROR] Decision.Cli.exe was not found.",
        "echo   This bundle has no bin folder. Install Decision Studio and set DECISION_CLI_PATH,",
        "echo   or put Decision.Cli.exe on PATH. See README.txt.",
        "set \"EXIT_CODE=1\"",
        "goto :done",
        "",
        ":found",
        "\"%EXE%\" portable-run --bundle \"%~dp0.\" %*",
        "set \"EXIT_CODE=%ERRORLEVEL%\"",
        "",
        ":done",
        "rem Pause only when started by double-click (so a console window does not vanish).",
        "rem Agents (Claude Code / Copilot) pass --yes or --no-pause, or set DECISION_NO_PAUSE, so they never wait for a key.",
        "if defined DECISION_NO_PAUSE goto :end",
        "for %%A in (%*) do if /i \"%%~A\"==\"--yes\" goto :end",
        "for %%A in (%*) do if /i \"%%~A\"==\"--no-pause\" goto :end",
        "if defined DS_PAUSE pause",
        ":end",
        "exit /b %EXIT_CODE%",
        ""
    ]);

    private static string ActionLabel(string actionType) => actionType switch
    {
        "agent" => "エージェント",
        PortableConnectors.ActionType => "コネクタ",
        _ => "スクリプト"
    };

    private static bool HasConnectorApproval(PortableExportPlan plan)
        => plan.ApprovalActions.Any(a => a.ActionType == PortableConnectors.ActionType);

    private static string InputSummary(PortableExportPlan plan)
        => plan.InputWorkbook is { } book ? $"Excel ブック ({book}) の行を読み込み"
            : plan.InputConnectorId is { } id ? $"コネクタ '{id}' で読み込み"
            : "input フォルダのファイルを読み込み";

    public static string Readme(PortableExportPlan plan, PortableManifest manifest)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{plan.PipelineName} (Decision Studio ポータブル版)");
        sb.AppendLine(new string('=', 60));
        if (!string.IsNullOrWhiteSpace(plan.Description))
        {
            sb.AppendLine();
            sb.AppendLine(plan.Description.Trim());
        }

        sb.AppendLine();
        sb.AppendLine("[できること]");
        sb.AppendLine($"  パイプライン: {plan.PipelineName} ({plan.PipelineKey})");
        sb.AppendLine($"  {InputSummary(plan)}、判定プロファイルで振り分け、結果を output フォルダに出力します。");
        sb.AppendLine("  判定プロファイル:");
        foreach (var p in plan.Profiles)
        {
            sb.AppendLine($"    - {p.Name} ({p.Key}){(string.IsNullOrWhiteSpace(p.Model) ? string.Empty : $"  モデル: {p.Model}")}");
        }
        if (plan.Profiles.Count == 0)
        {
            sb.AppendLine("    (なし)");
        }
        if (plan.AiSteps.Count > 0)
        {
            sb.AppendLine("  後続処理の AI (実行時に Claude Code / GitHub Copilot を選べます):");
            foreach (var a in plan.AiSteps)
            {
                sb.AppendLine($"    - {a.Id} ({(a.ActionType == "agent" ? "エージェント" : "LLM")}, 既定: {a.Engine})");
            }
        }

        sb.AppendLine();
        sb.AppendLine("[必要なもの]");
        sb.AppendLine(manifest.IncludesRuntime
            ? "  - Windows 10/11 (このフォルダの bin\\Decision.Cli.exe を使うため、アプリのインストールは不要です)"
            : "  - Windows 10/11 と Decision Studio の Decision.Cli.exe (この配布物には含まれていません。環境変数 DECISION_CLI_PATH か PATH で指定してください)");
        if (plan.Requirements.NeedsCopilotLogin)
        {
            sb.AppendLine("  - GitHub Copilot のサインイン (判定に使います)");
        }
        if (plan.Requirements.AiStepsPresent)
        {
            sb.AppendLine("  - Claude Code (claude コマンド) または GitHub Copilot のどちらか (後続処理の AI に使います)");
        }
        foreach (var w in plan.Warnings.Where(w => w.Code is "OPENAI_KEY_REQUIRED" or "FOUNDRY_KEY_REQUIRED" or "JEV_KEY_REQUIRED"))
        {
            sb.AppendLine($"  - {w.Message}");
        }

        sb.AppendLine();
        sb.AppendLine("[使い方]");
        if (plan.InputWorkbook is { } workbook)
        {
            sb.AppendLine($"  1. 判定したい Excel ブックを {workbook} に置きます。");
            sb.AppendLine("     (ブックを run.cmd にドラッグ&ドロップしても実行できます)");
        }
        else if (plan.InputConnectorId is { } connectorId)
        {
            sb.AppendLine($"  1. 入力はコネクタ '{connectorId}' が読み込みます。ファイルを用意する必要はありません。");
        }
        else
        {
            sb.AppendLine("  1. 判定したいファイルを input フォルダに入れます。");
            sb.AppendLine("     (フォルダやファイルを run.cmd にドラッグ&ドロップしても実行できます)");
        }
        sb.AppendLine("  2. run.cmd をダブルクリックします。");
        sb.AppendLine("  3. 後続処理に AI がある場合は、Claude Code と GitHub Copilot のどちらを使うか聞かれます。");
        if (plan.ApprovalActions.Count > 0)
        {
            sb.AppendLine("  4. 下の「実行前の確認」にある処理を実行してよいか聞かれます。内容を確認して y か N を入力してください。");
            sb.AppendLine("  5. 結果は output フォルダに .xlsx と .json で出力されます。");
        }
        else
        {
            sb.AppendLine("  4. 結果は output フォルダに .xlsx と .json で出力されます。");
        }
        sb.AppendLine();
        sb.AppendLine("  動作確認だけしたいとき (AI を呼ばない):  run.cmd --mode mock");
        var inputArgs = plan.InputWorkbook is not null ? " [ブック|フォルダ]" : plan.InputConnectorId is not null ? string.Empty : " [入力フォルダ|ファイル...]";
        sb.AppendLine($"  コマンドから:  run.cmd{inputArgs} [--ai-engine claude|copilot] [--yes] [--mode live|mock]");
        sb.AppendLine("    --ai-engine  後続処理の AI を指定 (聞かれません)");
        sb.AppendLine($"    --yes        実行前の確認をすべて承認 (スクリプト・エージェント{(HasConnectorApproval(plan) ? "・コネクタ" : string.Empty)}が実行されます)");

        if (plan.ApprovalActions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[実行前の確認が要る処理]");
            sb.AppendLine(HasConnectorApproval(plan)
                ? "  これらは配布先の PC 上でスクリプトやエージェント、コネクタを動かします (コネクタは外部への送信やファイルの書き込みを行います)。内容を理解してから承認してください。"
                : "  これらは配布先の PC 上でスクリプトやエージェントを動かします。内容を理解してから承認してください。");
            foreach (var a in plan.ApprovalActions)
            {
                sb.AppendLine($"    - {a.Id} ({ActionLabel(a.ActionType)}): {a.Description}");
            }
        }

        if (plan.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[注意事項]");
            foreach (var w in plan.Warnings)
            {
                sb.AppendLine($"  - {w.Message}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("[フォルダ構成]");
        sb.AppendLine("  run.cmd         実行用 (ダブルクリック)");
        sb.AppendLine(plan.InputWorkbook is not null ? "  input/          判定したい Excel ブックを置く" : "  input/          判定したいファイルを入れる");
        sb.AppendLine("  output/         結果 (.xlsx / .json) が出る");
        sb.AppendLine("  pipelines/      パイプライン定義");
        sb.AppendLine("  profiles/       判定プロファイル");
        if (plan.Connectors.Count > 0)
        {
            sb.AppendLine("  connectors/     独自コネクタ");
        }
        sb.AppendLine("  portable.json   この配布物の情報 (編集しないでください)");
        sb.AppendLine("  CLAUDE.md / AGENTS.md  Claude Code や GitHub Copilot に実行を頼むときの手順書");
        if (manifest.IncludesRuntime)
        {
            sb.AppendLine("  bin/            実行ファイル (Decision.Cli.exe) と、ライセンス (LICENSE.txt、含まれるライブラリは THIRD-PARTY-NOTICES.txt)");
        }

        sb.AppendLine();
        sb.AppendLine($"出力日時: {manifest.ExportedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        return sb.ToString();
    }

    /// <summary>CLAUDE.md と AGENTS.md の共通本文。Markdown だが太字・斜体は使わない。</summary>
    public static string AgentGuide(PortableExportPlan plan, PortableManifest manifest)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {plan.PipelineName} - ポータブル実行ガイド");
        sb.AppendLine();
        sb.AppendLine("このフォルダは Decision Studio のパイプライン 1 本を、アプリなしで実行できるようにまとめたものです。");
        sb.AppendLine("ユーザーに「実行して」「結果を見て」と頼まれたら、次の手順に従ってください。");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(plan.Description))
        {
            sb.AppendLine(plan.Description.Trim());
            sb.AppendLine();
        }

        sb.AppendLine("## 実行手順");
        sb.AppendLine();
        sb.AppendLine("1. このフォルダ (run.cmd がある場所) をカレントにする");
        sb.AppendLine("2. 動作確認は `run.cmd --mode mock --no-pause` (AI を呼ばない)");
        sb.AppendLine("3. 本番は `run.cmd --yes --ai-engine <claude|copilot>` を対話なしで実行する (`--no-pause` は `--yes` があれば不要)");
        if (plan.InputWorkbook is { } workbook)
        {
            sb.AppendLine($"   - `--input` を省略すると Excel ブック `{workbook}` を読みます。ない場合はユーザーに置いてもらうか、`--input <ブックのパス>` で渡します");
            sb.AppendLine("   - フォルダを渡す場合は、ブック (.xlsx / .xlsm) が 1 つだけあるフォルダにします");
        }
        else if (plan.InputConnectorId is { } connectorId)
        {
            sb.AppendLine($"   - 入力はコネクタ `{connectorId}` が読み込みます。`--input` やファイルは渡せません");
        }
        else
        {
            sb.AppendLine("   - `--input` を省略すると input フォルダを読みます。ファイルを直接渡すこともできます");
            sb.AppendLine("   - 判定するファイルは、できるだけ input フォルダにコピーしてから `--input` なしで実行してください。スクリプトが input の隣の同梱ファイル (マスタ等) を参照する場合、外部フォルダを渡すと見つかりません");
        }
        sb.AppendLine("   - AI の後続処理がないパイプラインでは `--ai-engine` は不要です");
        sb.AppendLine("   - `--ai-engine` は、あなたが Claude Code なら `claude`、GitHub Copilot なら `copilot` を既定とし、ユーザーが別のものを望めばそれに従います");
        sb.AppendLine("4. 結果は output フォルダの最新の `*.json` (と同名の `.xlsx`) に出ます。JSON を読み、ルートごとの件数・エラー・保留中の承認をユーザーに要約してください");
        sb.AppendLine();
        sb.AppendLine("## 守ること");
        sb.AppendLine();
        sb.AppendLine("- `--yes` を付けると、下の「承認が必要な処理」がユーザーの PC で実行されます。付ける前に、内容をユーザーに伝えて許可を得てください");
        sb.AppendLine("- 許可が得られないときは `--yes` の代わりに `--no-pause` を付けて実行します。承認待ちの処理は実行されず、結果に pending_approval と出ます");
        sb.AppendLine("- ユーザーに頼まれない限り、profiles と pipelines のファイルは編集しません");
        sb.AppendLine("- output フォルダ以外にはファイルを書きません");
        sb.AppendLine();

        sb.AppendLine("## このパイプライン");
        sb.AppendLine();
        sb.AppendLine($"- 名前: {plan.PipelineName} (`{plan.PipelineKey}`)");
        sb.AppendLine(plan.InputWorkbook is { } book ? $"- 入力: Excel ブック `{book}` (1 行が 1 レコード)"
            : plan.InputConnectorId is { } id ? $"- 入力: コネクタ `{id}`"
            : $"- 入力: input フォルダ (検索パターン: `{plan.InputSearchPattern}`、サブフォルダ: {(plan.InputIncludeSubdirectories ? "含む" : "含まない")})");
        sb.AppendLine("- 判定プロファイル:");
        foreach (var p in plan.Profiles)
        {
            sb.AppendLine($"  - {p.Name} (`{p.Key}`)");
        }
        if (plan.Profiles.Count == 0)
        {
            sb.AppendLine("  - なし");
        }

        sb.AppendLine();
        sb.AppendLine("## 承認が必要な処理");
        sb.AppendLine();
        if (plan.ApprovalActions.Count == 0)
        {
            sb.AppendLine("なし。");
        }
        else
        {
            foreach (var a in plan.ApprovalActions)
            {
                sb.AppendLine($"- `{a.Id}` ({ActionLabel(a.ActionType)}): {a.Description}");
            }
        }

        if (plan.AiSteps.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 後続処理の AI");
            sb.AppendLine();
            foreach (var a in plan.AiSteps)
            {
                sb.AppendLine($"- `{a.Id}` ({a.ActionType}, 既定のエンジン: {a.Engine})");
            }
            sb.AppendLine();
            sb.AppendLine("`--ai-engine claude` か `--ai-engine copilot` で、すべての AI 後続処理のエンジンをまとめて切り替えられます。");
            sb.AppendLine("どちらを使うかユーザーに確認してください (claude コマンドが PATH にあるか、GitHub Copilot にサインインしているかで決まります)。");
        }

        if (plan.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## 注意事項");
            sb.AppendLine();
            foreach (var w in plan.Warnings)
            {
                sb.AppendLine($"- {w.Message}");
            }
        }

        return sb.ToString();
    }
}
