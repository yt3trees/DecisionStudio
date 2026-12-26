using System.Text;
using Decision.Core.Engine;
using Decision.Core.Portable;
using Decision.Core.Storage;

/// <summary>export-pipeline と portable-run コマンド。メッセージは日本語 (UTF-8 で出力)。</summary>
internal static class PortableCli
{
    private static void UseUtf8Console()
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = utf8;
        Console.InputEncoding = utf8;
    }

    public static async Task<int> ExportAsync(
        DecisionProfileStore profiles,
        PipelineStore pipelines,
        string pipelineKey,
        string? outDir,
        bool definitionsOnly,
        bool noTests,
        bool includeInputSamples,
        bool noZip)
    {
        UseUtf8Console();
        var exporter = new PipelinePortableExporter(profiles, pipelines);
        var options = new PortableExportOptions
        {
            OutputDirectory = outDir,
            IncludeRuntime = !definitionsOnly,
            IncludeTests = !noTests,
            IncludeSampleInput = includeInputSamples,
            CreateZip = !noZip
        };

        var seenPhases = new HashSet<string>();
        var progress = new Progress<PortableExportProgress>(p =>
        {
            if (!seenPhases.Add(p.Phase)) return;
            var label = p.Phase switch
            {
                "definitions" => "定義をコピーしています...",
                "files" => "ファイルをコピーしています...",
                "runtime" => $"ランタイムをコピーしています ({p.TotalBytes / (1024 * 1024)} MB)...",
                "docs" => "説明書を作成しています...",
                "zip" => "zip を作成しています...",
                _ => null
            };
            if (label is not null) Console.WriteLine(label);
        });

        try
        {
            var result = await exporter.ExportAsync(pipelineKey, options, progress);
            foreach (var w in result.Plan.Warnings)
            {
                Console.WriteLine($"[注意] {w.Message}");
            }

            Console.WriteLine($"出力しました: {result.OutputDirectory}");
            if (result.ZipPath is not null) Console.WriteLine($"zip: {result.ZipPath}");
            if (result.Plan.ApprovalActions.Count > 0)
            {
                Console.WriteLine($"実行前の確認が要る後続処理: {string.Join(", ", result.Plan.ApprovalActions.Select(a => a.Id))}");
            }
            return 0;
        }
        catch (Exception ex) when (ex is PortableExportException or FileNotFoundException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"エラー: {ex.Message}");
            return 1;
        }
    }

    public static async Task<int> RunAsync(
        string? bundleArg,
        List<string> positionals,
        string? inputArg,
        string? aiEngineArg,
        bool assumeYes,
        string modeArg,
        bool recheckAll = false)
    {
        UseUtf8Console();
        if (string.IsNullOrWhiteSpace(bundleArg))
        {
            Console.Error.WriteLine("エラー: --bundle にポータブル出力したフォルダを指定してください。");
            return 2;
        }

        var bundle = Path.GetFullPath(bundleArg.Trim().Trim('"'));
        if (!Directory.Exists(bundle))
        {
            Console.Error.WriteLine($"エラー: フォルダが見つかりません: {bundle}");
            return 1;
        }

        // インストール済みのアプリの設定は使わず、このフォルダの定義だけで動かす。相対パスもこのフォルダ基準にする
        Environment.SetEnvironmentVariable("DECISION_PROFILES_DIR", null);
        // 入力の相対パスは bundle ではなく呼び出した側のフォルダ基準。run.cmd は bundle へ移動する前に DECISION_CALLER_DIR へ控える
        var callerDir = ResolveCallerDirectory(Environment.GetEnvironmentVariable(CallerDirVariable), Directory.GetCurrentDirectory());
        Directory.SetCurrentDirectory(bundle);

        var mode = string.Equals(modeArg, "mock", StringComparison.OrdinalIgnoreCase) ? "mock" : "live";
        if (!string.Equals(modeArg, "mock", StringComparison.OrdinalIgnoreCase) && !string.Equals(modeArg, "live", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"エラー: --mode には live か mock を指定してください: {modeArg}");
            return 2;
        }

        if (!string.IsNullOrWhiteSpace(aiEngineArg) && !PipelineAiEngines.IsKnown(aiEngineArg))
        {
            Console.Error.WriteLine($"エラー: --ai-engine には claude か copilot を指定してください: {aiEngineArg}");
            return 2;
        }

        PortableRunner runner;
        try
        {
            runner = new PortableRunner(bundle);
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine($"エラー: {ex.Message}");
            return 1;
        }

        await using var _ = runner;
        var manifest = runner.Manifest;
        var interactive = !Console.IsInputRedirected;
        var inputs = new List<string>();
        if (!string.IsNullOrWhiteSpace(inputArg)) inputs.Add(inputArg);
        inputs.AddRange(positionals);

        Console.WriteLine($"{manifest.PipelineName} を実行します ({(mode == "mock" ? "モックモード: AI は呼びません" : "ライブモード")})");

        // 同梱した参照ファイル (取引先マスタなど) は、スクリプトが「input フォルダの隣」として探す。
        // 外部のフォルダやファイルを渡すとその隣を探すため見つからない
        var bundleInput = Path.GetFullPath(Path.Combine(runner.BundleDirectory, PipelinePortableExporter.InputFolderName));
        var bundleInputPrefix = bundleInput.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var external = inputs.Any(p =>
        {
            var full = PortableRunner.ResolveInputPath(p, callerDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return !string.Equals(full, bundleInputPrefix.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                && !full.StartsWith(bundleInputPrefix, StringComparison.OrdinalIgnoreCase);
        });
        if (external && manifest.Warnings.Any(w => w.Code == "REFERENCED_FILES_INCLUDED"))
        {
            Console.WriteLine("[注意] このパイプラインのスクリプトは input フォルダの隣にある同梱ファイル (マスタ等) を参照します。");
            Console.WriteLine("       外部のフォルダ・ファイルを指定すると見つからず、判定が変わることがあります。確実なのは input フォルダに入れて実行する方法です。");
        }

        // 後続処理の AI (Claude Code / GitHub Copilot) は実行時に選ぶ。モックでは呼ばないので聞かない
        var aiEngine = string.IsNullOrWhiteSpace(aiEngineArg) ? null : aiEngineArg.Trim().ToLowerInvariant();
        if (aiEngine is null && manifest.AiSteps.Count > 0 && mode == "live")
        {
            if (interactive)
            {
                aiEngine = AskAiEngine();
            }
            else
            {
                Console.WriteLine("[注意] --ai-engine が指定されていないため、パイプラインに設定されたエンジンをそのまま使います。");
            }
        }

        // スクリプト・エージェントの実行は利用者の確認が要る
        var approveAll = assumeYes;
        if (!approveAll && manifest.ApprovalActions.Count > 0)
        {
            if (interactive)
            {
                approveAll = AskApproval(manifest);
            }
            else
            {
                Console.WriteLine("[注意] 実行前の確認が要る後続処理があります。--yes を付けると承認して実行します (今回は実行しません)。");
            }
        }

        var outcome = await runner.RunAsync(new PortableRunOptions
        {
            Mode = mode,
            InputPaths = inputs,
            AiEngine = aiEngine,
            ApproveAll = approveAll,
            RecheckAll = recheckAll,
            BaseDirectory = callerDir
        });

        foreach (var line in PortableRunner.BuildSummaryLines(outcome))
        {
            if (outcome.Result is null) Console.Error.WriteLine(line);
            else Console.WriteLine(line);
        }
        return outcome.ExitCode;
    }

    internal const string CallerDirVariable = "DECISION_CALLER_DIR";

    /// <summary>run.cmd が渡した呼び出し元フォルダ (存在するときだけ)。なければ起動時のカレントディレクトリ。</summary>
    internal static string ResolveCallerDirectory(string? fromEnvironment, string currentDirectory)
        => !string.IsNullOrWhiteSpace(fromEnvironment) && Directory.Exists(fromEnvironment.Trim().Trim('"'))
            ? Path.GetFullPath(fromEnvironment.Trim().Trim('"'))
            : currentDirectory;

    private static string? AskAiEngine()
    {
        var claude = PortableRunner.FindClaudeExecutable();
        var copilot = PortableRunner.HasCopilotRuntime();
        Console.WriteLine("後続処理の AI を選んでください:");
        Console.WriteLine($"  1) Claude Code    {(claude is null ? "(claude コマンドが見つかりません)" : $"(利用可能: {claude})")}");
        Console.WriteLine($"  2) GitHub Copilot {(copilot ? "(利用可能)" : "(ランタイムが見つかりません)")}");

        var defaultChoice = claude is not null ? "1" : copilot ? "2" : null;
        while (true)
        {
            Console.Write(defaultChoice is null ? "番号を入力 [1/2]: " : $"番号を入力 [1/2] (Enter で {defaultChoice}): ");
            var line = Console.ReadLine();
            if (line is null) return null;
            var answer = line.Trim();
            if (answer.Length == 0 && defaultChoice is not null) answer = defaultChoice;
            if (answer == "1") return PipelineAiEngines.Claude;
            if (answer == "2") return PipelineAiEngines.Copilot;
            Console.WriteLine("1 か 2 を入力してください。");
        }
    }

    private static bool AskApproval(PortableManifest manifest)
    {
        var connectors = manifest.ApprovalActions.Any(a => a.ActionType == PortableConnectors.ActionType);
        Console.WriteLine($"次の後続処理は、この PC 上でスクリプトやエージェント{(connectors ? "、コネクタ" : string.Empty)}を実行します:");
        foreach (var a in manifest.ApprovalActions)
        {
            Console.WriteLine($"  - {a.Id} ({a.ActionType switch { "agent" => "エージェント", PortableConnectors.ActionType => "コネクタ", _ => "スクリプト" }}): {a.Description}");
        }
        Console.Write("実行してよいですか? [y/N]: ");
        var line = Console.ReadLine();
        var yes = line is not null && line.Trim().ToLowerInvariant() is "y" or "yes" or "はい";
        if (!yes)
        {
            Console.WriteLine("承認しなかったため、これらの処理は実行しません (判定結果だけ出力します)。");
        }
        return yes;
    }
}
