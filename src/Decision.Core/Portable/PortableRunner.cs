using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Decision.Core.Chat;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;

namespace Decision.Core.Portable;

public sealed class PortableRunOptions
{
    /// <summary>"live" (AI を呼ぶ) か "mock" (呼ばない)。</summary>
    public string Mode { get; set; } = "live";

    /// <summary>入力として渡されたパス。フォルダ 1 つ、またはファイル 1 つ以上。空なら bundle/input。</summary>
    public List<string> InputPaths { get; set; } = [];

    /// <summary>"claude" / "copilot"。空ならパイプラインに設定されたエンジンのまま。</summary>
    public string? AiEngine { get; set; }

    /// <summary>true で承認が要る後続処理 (スクリプト・エージェント) をすべて承認して実行する。</summary>
    public bool ApproveAll { get; set; }

    /// <summary>新着だけのパイプラインで、前に判定したものもやり直す。</summary>
    public bool RecheckAll { get; set; }

    /// <summary>相対パスの入力を解決する基準フォルダ (run.cmd を呼んだ側のカレントディレクトリ)。空なら現在のカレントディレクトリ。</summary>
    public string? BaseDirectory { get; set; }
}

public sealed class PortableRunOutcome
{
    public PipelineRunResult? Result { get; set; }
    public string? JsonPath { get; set; }
    public string? XlsxPath { get; set; }

    /// <summary>実行前に失敗したときの理由 (入力なし・パイプライン不明など)。</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>承認待ちで実行されなかった後続処理。</summary>
    public List<PipelinePostActionRunResult> PendingApprovals { get; set; } = [];

    public int ExitCode { get; set; }
}

/// <summary>
/// ポータブル版のフォルダ (portable.json がある場所) でパイプラインを実行する。
/// プロファイル・パイプラインは bundle 内のものだけを使う。カレントディレクトリは変更しない
/// (相対パスはこのクラスが bundle 基準の絶対パスにするので、CLI 側で bundle に移動しておくと前処理スクリプトの相対パスも合う)。
/// </summary>
public sealed class PortableRunner : IAsyncDisposable
{
    private static readonly JsonSerializerOptions OutputJson = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions ManifestRead = new() { PropertyNameCaseInsensitive = true };

    private readonly IAsyncDisposable? _ownedBackend;
    private readonly PipelineExecutionService _pipelineService;

    public string BundleDirectory { get; }
    public PortableManifest Manifest { get; }

    /// <param name="liveBackend">判定の本番用バックエンド。null なら bundle 内の settings.local.json を使う既定の構成。</param>
    /// <param name="aiRunner">llm / agent の実行器。null なら既定 (Claude Code CLI / Copilot SDK)。</param>
    public PortableRunner(string bundleDirectory, IDecisionBackend? liveBackend = null, IPipelineAiRunner? aiRunner = null)
    {
        BundleDirectory = Path.GetFullPath(bundleDirectory.Trim().Trim('"'));
        Manifest = LoadManifest(BundleDirectory);

        var profileStore = new DecisionProfileStore(Path.Combine(BundleDirectory, "profiles"));
        var pipelineStore = new PipelineStore(Path.Combine(BundleDirectory, "pipelines"));
        var runStore = new PipelineRunStore(PipelineRunStore.DefaultDirectoryFor(profileStore.RootDirectory));
        if (liveBackend is null)
        {
            // 設定ファイルは bundle 内のもの (通常は存在しない) だけ。インストール済みアプリの設定 (API キー) は読まない
            var settings = new UserSettingsStore(Path.Combine(BundleDirectory, "settings.local.json"));
            var routing = RoutingDecisionBackend.CreateDefault(settings);
            _ownedBackend = routing;
            liveBackend = routing;
        }

        var decision = new DecisionExecutionService(profileStore, liveBackend);
        _pipelineService = new PipelineExecutionService(profileStore, decision, pipelineStore, runStore, new ScriptExecutionService(), aiRunner: aiRunner)
        {
            ReviewsEnabled = false
        };
        ProfileStore = profileStore;
        PipelineStore = pipelineStore;
    }

    public DecisionProfileStore ProfileStore { get; }
    public PipelineStore PipelineStore { get; }

    public static PortableManifest LoadManifest(string bundleDirectory)
    {
        var path = Path.Combine(bundleDirectory, PipelinePortableExporter.ManifestFileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"portable.json が見つかりません。ポータブル出力したフォルダを指定してください: {bundleDirectory}");
        }

        return JsonSerializer.Deserialize<PortableManifest>(File.ReadAllText(path, Encoding.UTF8), ManifestRead)
            ?? throw new InvalidDataException("portable.json を読み取れません。");
    }

    /// <summary>Claude Code (claude コマンド) の場所。見つからなければ null。</summary>
    public static string? FindClaudeExecutable() => new ClaudeCliChatBackend().ResolveExecutable();

    /// <summary>Copilot ランタイム (runtimes フォルダ) が実行ファイルの隣にあるか。サインイン状態までは見ない。</summary>
    public static bool HasCopilotRuntime() => Directory.Exists(Path.Combine(AppContext.BaseDirectory, "runtimes"));

    public async Task<PortableRunOutcome> RunAsync(PortableRunOptions options, CancellationToken cancellationToken = default)
    {
        var outcome = new PortableRunOutcome { ExitCode = 1 };

        var doc = PipelineStore.GetPipeline(Manifest.PipelineKey);
        if (doc is null)
        {
            outcome.ErrorMessage = $"パイプライン定義が見つかりません: pipelines/{Manifest.PipelineKey}{PipelineStore.PipelineSuffix}";
            return outcome;
        }

        if (!string.IsNullOrWhiteSpace(options.AiEngine) && !PipelineAiEngines.IsKnown(options.AiEngine))
        {
            outcome.ErrorMessage = $"--ai-engine には claude か copilot を指定してください: {options.AiEngine}";
            return outcome;
        }

        var pipeline = PipelineStore.CloneDefinition(doc.Pipeline);
        var inputError = ApplyInput(pipeline, options.InputPaths, options.BaseDirectory);
        if (inputError is not null)
        {
            outcome.ErrorMessage = inputError;
            return outcome;
        }

        var request = new PipelineRunRequest
        {
            PipelineKey = Manifest.PipelineKey,
            Pipeline = pipeline,
            Mode = string.Equals(options.Mode, "mock", StringComparison.OrdinalIgnoreCase) ? "mock" : "live",
            AutoRunPostActions = true,
            RecheckAll = options.RecheckAll,
            AiEngineOverride = string.IsNullOrWhiteSpace(options.AiEngine) ? null : options.AiEngine.Trim().ToLowerInvariant()
        };
        if (options.ApproveAll)
        {
            // 承認は後続処理の id 単位。スクリプトもエージェントもこの一覧に入れば確認なしで実行される
            request.ApprovedActionIds = PortablePipelineWalker.AllActions(pipeline).Select(a => a.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        else
        {
            // 未承認実行では、エクスポート済み定義で requireConfirmation=false のエージェントや承認対象ステップも必ず承認待ちにする
            var approvalIds = new HashSet<string>(Manifest.ApprovalActions.Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var action in PortablePipelineWalker.AllActions(pipeline))
            {
                if (string.Equals(action.ActionType, "agent", StringComparison.OrdinalIgnoreCase)
                    || approvalIds.Contains(action.Id))
                {
                    action.RequireConfirmation = true;
                }
            }
        }

        PipelineRunResult result;
        try
        {
            result = await _pipelineService.ExecutePipelineAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is FileNotFoundException or ArgumentException or InvalidOperationException)
        {
            outcome.ErrorMessage = ex.Message;
            return outcome;
        }

        outcome.Result = result;
        outcome.PendingApprovals = result.PostActionResults
            .Where(p => string.Equals(p.Status, "pending_approval", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var outputDir = Path.Combine(BundleDirectory, PipelinePortableExporter.OutputFolderName);
        Directory.CreateDirectory(outputDir);
        var stem = $"{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{SafeFileName(Manifest.PipelineId)}";
        outcome.JsonPath = Path.Combine(outputDir, stem + ".json");
        outcome.XlsxPath = Path.Combine(outputDir, stem + ".xlsx");
        await File.WriteAllTextAsync(outcome.JsonPath, JsonSerializer.Serialize(result, OutputJson), new UTF8Encoding(false), cancellationToken);
        await File.WriteAllBytesAsync(outcome.XlsxPath, SimpleXlsxExporter.ExportPipelineRun(result), cancellationToken);

        outcome.ExitCode = string.IsNullOrEmpty(result.ErrorMessage) && result.ErrorCount == 0 ? 0 : 1;
        return outcome;
    }

    /// <summary>
    /// 入力を差し替える。パスなしは bundle/input。フォルダ 1 つはそのフォルダ。
    /// ファイルは、同じフォルダにあるならそのフォルダ + ファイル名だけの検索パターン (フォルダ入力のまま)、
    /// 別々のフォルダにあるときはファイル指定入力にする。失敗理由を返す (成功は null)。
    /// </summary>
    private string? ApplyInput(PipelineDefinition pipeline, IReadOnlyList<string> inputPaths, string? baseDirectory)
    {
        var input = pipeline.Input ??= new PipelineInputConfig();
        var isScript = string.Equals((input.SourceType ?? string.Empty).Trim(), "script", StringComparison.OrdinalIgnoreCase);
        var paths = inputPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => ResolveInputPath(p, baseDirectory)).ToList();

        if (PortableConnectors.IsConnectorInput(input))
        {
            return ApplyConnectorInput(pipeline, paths);
        }

        if (paths.Count == 0)
        {
            var folder = ResolveInsideBundle(string.IsNullOrWhiteSpace(input.FolderPath) ? PipelinePortableExporter.InputFolderName : input.FolderPath);
            input.FolderPath = folder;
            if (!isScript && !Directory.Exists(folder))
            {
                return $"入力フォルダが見つかりません: {folder}";
            }
            if (!isScript && !Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                    .Any(f => !MacMetadataFiles.IsMacMetadataFile(Path.GetFileName(f))))
            {
                return $"入力フォルダが空です。判定したいファイルを入れてから実行してください: {folder}";
            }
            return null;
        }

        var missing = paths.FirstOrDefault(p => !File.Exists(p) && !Directory.Exists(p));
        if (missing is not null)
        {
            return $"入力が見つかりません: {missing}";
        }

        var dirs = paths.Where(Directory.Exists).ToList();
        var files = paths.Where(File.Exists).ToList();
        if (dirs.Count > 1 || (dirs.Count == 1 && files.Count > 0))
        {
            return "入力はフォルダ 1 つか、ファイル 1 つ以上のどちらかで指定してください。";
        }

        if (dirs.Count == 1)
        {
            input.FolderPath = dirs[0];
            input.FilePaths = [];
            return null;
        }

        var parents = files.Select(f => Path.GetDirectoryName(f)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var simpleNames = files.All(f => Path.GetFileName(f).IndexOfAny(['*', '?', ';', ',']) < 0);
        if (!isScript && parents.Count == 1 && simpleNames)
        {
            // 前処理スクリプトが InputFolder を使う作りでも壊れないよう、フォルダ入力のまま対象ファイルだけに絞る
            input.SourceType = "folder";
            input.FolderPath = parents[0];
            input.FilePaths = [];
            input.SearchPattern = string.Join(";", files.Select(Path.GetFileName));
            input.ExcludePattern = null;
            input.IncludeSubdirectories = false;
            input.MinSizeBytes = null;
            input.ModifiedWithinHours = null;
            input.ContentContains = null;
            return null;
        }

        if (!isScript) input.SourceType = "files";
        input.FolderPath = string.Empty;
        input.FilePaths = files;
        return null;
    }

    /// <summary>コネクタ入力。Excel はブックを差し替えられる。それ以外は入力パスを受け付けない。</summary>
    private string? ApplyConnectorInput(PipelineDefinition pipeline, IReadOnlyList<string> paths)
    {
        var config = pipeline.Input.Connector;
        if (!PortableConnectors.IsExcel(config))
        {
            return paths.Count == 0
                ? null
                : $"このパイプラインはコネクタ '{config?.Id}' で読み込むため、入力のファイル・フォルダは指定できません。";
        }

        string workbook;
        if (paths.Count == 0)
        {
            workbook = PortableConnectors.ResolvePath(config!.Text("path"), BundleDirectory);
            if (workbook.Length == 0) return "Excel 入力のブックが指定されていません。";
            if (!File.Exists(workbook))
            {
                return $"Excel ブックが見つかりません: {workbook} (この場所に置くか、run.cmd にブックのパスを渡してください)";
            }
        }
        else if (paths.Count > 1)
        {
            return "Excel 入力には、ブック 1 つか、ブックが 1 つだけあるフォルダを指定してください。";
        }
        else if (Directory.Exists(paths[0]))
        {
            // ~$ で始まるのは Excel が開いている間の一時ファイル、._ は macOS AppleDouble
            var books = Directory.EnumerateFiles(paths[0])
                .Where(f => PortableConnectors.IsWorkbook(f)
                    && !Path.GetFileName(f).StartsWith("~$", StringComparison.Ordinal)
                    && !MacMetadataFiles.IsMacMetadataFile(Path.GetFileName(f)))
                .Take(2)
                .ToList();
            if (books.Count != 1)
            {
                return books.Count == 0
                    ? $"フォルダに Excel ブック (.xlsx / .xlsm) がありません: {paths[0]}"
                    : $"フォルダに Excel ブックが複数あります。ブックを 1 つ指定してください: {paths[0]}";
            }
            workbook = books[0];
        }
        else if (!File.Exists(paths[0]))
        {
            return $"入力が見つかりません: {paths[0]}";
        }
        else if (!PortableConnectors.IsWorkbook(paths[0]))
        {
            return $"Excel ブック (.xlsx / .xlsm) を指定してください: {paths[0]}";
        }
        else
        {
            workbook = paths[0];
        }

        PortableConnectors.RedirectWorkbook(pipeline, BundleDirectory, workbook);
        return null;
    }

    /// <summary>
    /// 利用者が渡した入力パスを完全パスにする。相対パスは bundle ではなく呼び出し側のフォルダ (baseDirectory) 基準。
    /// baseDirectory が空・存在しないときは現在のカレントディレクトリ。絶対パスはそのまま。
    /// </summary>
    public static string ResolveInputPath(string path, string? baseDirectory)
    {
        var trimmed = path.Trim().Trim('"');
        if (trimmed.Length == 0) return string.Empty;
        if (CrossPlatformPath.IsAnyRootedPath(trimmed))
        {
            return CrossPlatformPath.IsForeignWindowsRooted(trimmed) ? trimmed : Path.GetFullPath(trimmed);
        }

        var baseDir = string.IsNullOrWhiteSpace(baseDirectory) ? Directory.GetCurrentDirectory() : baseDirectory.Trim().Trim('"');
        return CrossPlatformPath.ResolvePath(trimmed, Path.GetFullPath(baseDir));
    }

    private string ResolveInsideBundle(string path)
        => CrossPlatformPath.ResolvePath(path, BundleDirectory);

    private static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string((string.IsNullOrWhiteSpace(value) ? "pipeline" : value).Select(c => invalid.Contains(c) ? '-' : c).ToArray());
        return s;
    }

    /// <summary>実行後に表示する日本語の要約 (件数・ルート別・エラー・承認待ち・出力先)。</summary>
    public static List<string> BuildSummaryLines(PortableRunOutcome outcome)
    {
        var lines = new List<string>();
        if (outcome.Result is null)
        {
            lines.Add($"実行できませんでした: {outcome.ErrorMessage}");
            return lines;
        }

        var r = outcome.Result;
        lines.Add($"パイプライン: {r.PipelineName} ({(r.Mode == "mock" ? "モック" : "ライブ")})");
        if (!string.IsNullOrEmpty(r.ErrorMessage))
        {
            lines.Add($"エラー: {r.ErrorMessage}");
        }

        lines.Add($"レコード数: {r.TotalRecords}  処理済み: {r.ProcessedCount}  エラー: {r.ErrorCount}");
        if (r.NewOnly is { } n)
        {
            lines.Add(n.RecheckAll ? "前に判定したものも含めてやり直しました。"
                : r.TotalRecords == 0 ? $"新しいものはありません (前に判定した {n.KnownCount} 件は飛ばしました)。"
                : $"新しいもの {n.NewCount} 件、中身が変わったもの {n.ChangedCount} 件 (前に判定した {n.KnownCount} 件は飛ばしました)。");
            if (n.RulesChanged) lines.Add("判定のしかたが変わりました。前に判定したものもやり直すには --recheck-all を付けて実行してください。");
        }
        var byRoute = r.Records
            .Where(x => x.Execution is not null && string.IsNullOrEmpty(x.Execution.ErrorKind))
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Execution!.RouteLabel) ? x.Execution.Route : x.Execution.RouteLabel)
            .OrderByDescending(g => g.Count());
        foreach (var g in byRoute)
        {
            lines.Add($"  {g.Key}: {g.Count().ToString(CultureInfo.InvariantCulture)} 件");
        }
        var skipped = r.Records.Count(x => x.SkippedAi == true);
        if (skipped > 0)
        {
            lines.Add($"  (AI 判定をスキップ: {skipped} 件)");
        }

        foreach (var err in r.Records.Where(x => !string.Equals(x.Status, "ok", StringComparison.OrdinalIgnoreCase)).Take(5))
        {
            lines.Add($"  エラー: {err.Source} - {err.Note ?? err.Execution?.ErrorMessage ?? err.Status}");
        }

        foreach (var p in r.PostActionResults.Where(p => string.Equals(p.Status, "error", StringComparison.OrdinalIgnoreCase)))
        {
            lines.Add($"  後続処理エラー: {p.ActionId} - {p.ErrorMessage}");
        }

        foreach (var p in outcome.PendingApprovals)
        {
            lines.Add($"  承認待ちで未実行: {p.ActionId} ({p.ActionType}) - 実行するには --yes を付けて再実行してください");
        }

        if (outcome.JsonPath is not null) lines.Add($"結果 (JSON):  {outcome.JsonPath}");
        if (outcome.XlsxPath is not null) lines.Add($"結果 (Excel): {outcome.XlsxPath}");
        return lines;
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownedBackend is not null)
        {
            await _ownedBackend.DisposeAsync();
        }
    }
}
