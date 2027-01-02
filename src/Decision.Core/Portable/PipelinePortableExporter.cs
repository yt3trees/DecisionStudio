using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Decision.Core.Chat;
using Decision.Core.Models;
using Decision.Core.Storage;

namespace Decision.Core.Portable;

/// <summary>
/// パイプライン 1 本と、それが参照するプロファイルだけを、他の PC でそのまま実行できる自己完結フォルダ (と zip) に書き出す。
/// 元のファイルは変更しない。設定ファイル (API キーを含む) ・履歴・実行結果・チャットログはコピーしない。
/// </summary>
public sealed class PipelinePortableExporter
{
    public const string ManifestFileName = "portable.json";
    public const string InputFolderName = "input";
    public const string OutputFolderName = "output";
    public const string RuntimeFolderName = "bin";
    public const string CliExeName = "Decision.Cli.exe";

    // 出力先にそのままのパスでコピーすると定義と衝突するトップレベル名。ここに当たる作業フォルダは workspace/ へ逃がす
    private static readonly string[] ReservedTopLevel = ["profiles", "pipelines", "input", "output", "bin", "history", "exports", "connectors"];

    // 書き出し中の出力先 (完全パス)。同じ出力先を同時に使わせない
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> ReservedOutputs = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex DriveRegex = new(@"(?<![A-Za-z0-9])[A-Za-z]:\\", RegexOptions.Compiled);
    private static readonly Regex UncRegex = new(@"\\\\[A-Za-z0-9_.\-$]+\\", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly DecisionProfileStore _profiles;
    private readonly PipelineStore _pipelines;

    public PipelinePortableExporter(DecisionProfileStore profileStore, PipelineStore pipelineStore)
    {
        _profiles = profileStore;
        _pipelines = pipelineStore;
    }

    /// <summary>Core の相対パス解決 (エージェント作業フォルダ) と同じ基準: パイプライン階層の親フォルダ。</summary>
    private string CoreDataRoot
    {
        get
        {
            var root = _pipelines.RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var baseDir = Path.GetDirectoryName(root);
            return string.IsNullOrEmpty(baseDir) ? Directory.GetCurrentDirectory() : baseDir;
        }
    }

    // ---------------------------------------------------------------- 解析

    /// <summary>ディスクへ書かずに、含まれるもの・警告・承認が要る後続処理・必要な環境を調べる。</summary>
    public PortableExportPlan Analyze(string pipelineKey, PortableExportOptions? options = null)
        => Build(pipelineKey, options ?? new PortableExportOptions()).Plan;

    private sealed class BuildState
    {
        public required PortableExportPlan Plan { get; init; }
        public required string PipelineKey { get; init; }
        public string PipelineJson { get; set; } = string.Empty;
        public string? RuntimeExe { get; set; }
        public string? RuntimeDir { get; set; }
        public Dictionary<string, string> WorkDirMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedDestinations { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> EmptyDirectories { get; } = [];
    }

    private BuildState Build(string pipelineKey, PortableExportOptions options)
    {
        var doc = _pipelines.GetPipeline(pipelineKey)
            ?? throw new PortableExportException($"パイプラインが見つかりません: {pipelineKey}");
        var original = doc.Pipeline;
        var work = PipelineStore.CloneDefinition(original);
        var pipelineId = string.IsNullOrWhiteSpace(original.Id) ? doc.PipelineKey.Split('/').Last() : original.Id;

        var plan = new PortableExportPlan
        {
            PipelineKey = doc.PipelineKey,
            PipelineId = pipelineId,
            PipelineName = string.IsNullOrWhiteSpace(original.Name) ? pipelineId : original.Name,
            Description = original.Description ?? string.Empty,
            OutputDirectory = string.IsNullOrWhiteSpace(options.OutputDirectory)
                ? DefaultOutputDirectory(pipelineId)
                : Path.GetFullPath(options.OutputDirectory.Trim())
        };
        var state = new BuildState { Plan = plan, PipelineKey = doc.PipelineKey };
        var profileKeys = new Dictionary<string, PortableProfileInfo>(StringComparer.OrdinalIgnoreCase);

        string Register(string reference)
        {
            var key = _profiles.ResolveProfileKey(reference)
                ?? throw new PortableExportException($"参照しているプロファイルが見つかりません: {reference}");
            if (!profileKeys.ContainsKey(key))
            {
                var profileDoc = _profiles.GetProfile(key)!;
                var info = new PortableProfileInfo
                {
                    Key = key,
                    Name = string.IsNullOrWhiteSpace(profileDoc.Profile.Name) ? profileDoc.Profile.Id : profileDoc.Profile.Name,
                    SourcePath = ProfilePath(key),
                    HasTests = File.Exists(TestPath(key)),
                    Model = profileDoc.Profile.Model
                };
                profileKeys[key] = info;
                plan.Profiles.Add(info);
                AddModelWarnings(plan, key, profileDoc.Profile.Model);
                AddModelWarnings(plan, key, profileDoc.Profile.Escalation?.Model);
            }
            return key;
        }

        // 判定プロファイル (メイン・ブランチ)
        if (!string.IsNullOrWhiteSpace(work.ProfileKey))
        {
            work.ProfileKey = Register(work.ProfileKey);
        }
        foreach (var branch in work.Branches ?? [])
        {
            if (!string.IsNullOrWhiteSpace(branch.ProfileKey))
            {
                branch.ProfileKey = Register(branch.ProfileKey);
            }
        }

        work.Env = PipelineEnvHelper.SanitizeForStorage(work.Env);
        if (work.Env is { Count: > 0 })
        {
            var secretNames = work.Env.Where(e => e.Secret && !string.IsNullOrWhiteSpace(e.Name)).Select(e => e.Name).ToList();
            if (secretNames.Count > 0)
            {
                plan.Warnings.Add(new PortableWarning
                {
                    Code = "SECRET_ENV_REQUIRED",
                    Message = $"秘密環境変数 ({string.Join(", ", secretNames)}) の値はポータブル版に同梱されません。配布先で実行前に OS 環境変数として設定してください。"
                });
            }
        }

        RewriteInput(work, original, plan, options);
        RewriteConnectors(work, plan, options);
        RewritePreprocess(work, plan);

        if (work.Schedule?.Enabled == true)
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "SCHEDULE_IGNORED",
                Message = "定期実行の設定は配布先では使われません (無効にして出力します)。必要ならタスクスケジューラや launchd / cron 等で起動スクリプトを呼び出してください。"
            });
            work.Schedule = new PipelineScheduleConfig();
        }

        // 後続処理 (全階層)
        var approvalSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aiSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var action in PortablePipelineWalker.AllActions(work))
        {
            ProcessAction(action, plan, state, Register, approvalSeen, aiSeen);
        }

        AddScriptReferencedSiblings(work, original, plan);

        plan.Requirements.AiStepsPresent = plan.AiSteps.Count > 0;
        plan.Requirements.NeedsCopilotLogin = plan.Profiles.Any(p => UsesCopilot(p.Model));
        plan.InputSearchPattern = work.Input.SearchPattern;
        plan.InputIncludeSubdirectories = work.Input.IncludeSubdirectories;

        // 定義ファイル (プロファイル + テスト)
        foreach (var p in plan.Profiles)
        {
            AddFile(plan, p.SourcePath, $"profiles/{p.Key}{DecisionProfileStore.ProfileSuffix}");
            if (options.IncludeTests && p.HasTests)
            {
                AddFile(plan, TestPath(p.Key), $"profiles/{p.Key}{DecisionProfileStore.TestSuffix}");
            }
        }

        state.PipelineJson = PipelineStore.SerializeDefinition(work);
        DetectRuntime(plan, state, options);
        return state;
    }

    private static readonly string[] LicenseFiles = ["LICENSE.txt", "THIRD-PARTY-NOTICES.txt"];

    // バンドル直下に置くと同梱物と衝突する名前
    private static readonly string[] ReservedRootFiles = ["run.cmd", "README.txt", "CLAUDE.md", "AGENTS.md", ManifestFileName, "settings.local.json"];
    private const int SiblingScanLimit = 200;
    private const long SiblingMaxBytes = 20L * 1024 * 1024;

    /// <summary>
    /// 前処理・後続処理のスクリプトが、入力フォルダの 1 つ上にあるファイル (例: 取引先マスタ vendor-master.csv) を
    /// ファイル名で参照していれば、同じ位置関係になるようバンドル直下 (input の 1 つ上) に同梱する。
    /// スクリプトは書き換えないため、`Split-Path -Parent $InputFolder` のような相対的な参照がそのまま動く。
    /// </summary>
    private void AddScriptReferencedSiblings(PipelineDefinition work, PipelineDefinition original, PortableExportPlan plan)
    {
        var folderPath = original.Input?.FolderPath;
        if (string.IsNullOrWhiteSpace(folderPath)) return;

        string parent;
        try
        {
            var inputFolder = _pipelines.ResolveInputPath(folderPath);
            parent = Path.GetDirectoryName(inputFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? string.Empty;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;

        var scripts = new List<string>();
        if (!string.IsNullOrWhiteSpace(work.Preprocess?.Script)) scripts.Add(work.Preprocess.Script);
        scripts.AddRange(PortablePipelineWalker.AllActions(work).Select(a => a.Script).Where(s => !string.IsNullOrWhiteSpace(s))!);
        if (scripts.Count == 0) return;

        List<string> candidates;
        try
        {
            candidates = Directory.EnumerateFiles(parent).Take(SiblingScanLimit).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var added = new List<string>();
        foreach (var file in candidates.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(file);
            if (ReservedRootFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            // 短すぎる名前 (a.txt など) は偶然一致しやすいので対象外。名前全体が引用符やパス区切りに囲まれた形で現れるものだけ拾う
            if (name.Length < 5 || !scripts.Any(s => ReferencesFileName(s, name))) continue;
            long size;
            try { size = new FileInfo(file).Length; } catch (IOException) { continue; }
            if (size > SiblingMaxBytes)
            {
                plan.Warnings.Add(new PortableWarning
                {
                    Code = "REFERENCED_FILE_TOO_LARGE",
                    Message = $"スクリプトが参照している {name} は大きすぎるため同梱しませんでした ({size / (1024 * 1024)} MB)。配布先で input フォルダの隣に置いてください。"
                });
                continue;
            }
            AddFile(plan, file, name);
            added.Add(name);
        }

        if (added.Count > 0)
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "REFERENCED_FILES_INCLUDED",
                Message = $"スクリプトが入力フォルダの隣のファイルを参照しているため、input の隣 (バンドル直下) に同梱しました: {string.Join(", ", added)}。機密情報が含まれていないか確認してから配布してください。"
            });
        }
    }

    internal static bool ReferencesFileName(string script, string fileName)
    {
        var normScript = script.Normalize(NormalizationForm.FormC);
        var normFileName = fileName.Normalize(NormalizationForm.FormC);
        var idx = 0;
        while ((idx = normScript.IndexOf(normFileName, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var before = idx == 0 ? ' ' : normScript[idx - 1];
            var afterIdx = idx + normFileName.Length;
            var after = afterIdx >= normScript.Length ? ' ' : normScript[afterIdx];
            if (!char.IsLetterOrDigit(before) && before is not ('-' or '_' or '.') && !char.IsLetterOrDigit(after) && after is not ('-' or '_' or '.'))
            {
                return true;
            }
            idx = afterIdx;
        }
        return false;
    }

    private static bool UsesCopilot(string? model)
    {
        var m = (model ?? string.Empty).Trim();
        return !(m.StartsWith("jev-", StringComparison.OrdinalIgnoreCase)
            || m.StartsWith("openai:", StringComparison.OrdinalIgnoreCase)
            || m.StartsWith("foundry:", StringComparison.OrdinalIgnoreCase));
    }

    private static void AddModelWarnings(PortableExportPlan plan, string key, string? model)
    {
        var m = (model ?? string.Empty).Trim();
        if (m.StartsWith("openai:", StringComparison.OrdinalIgnoreCase))
        {
            AddWarningOnce(plan, "OPENAI_KEY_REQUIRED",
                $"プロファイル '{key}' は OpenAI ({m}) で判定します。配布先で環境変数 OPENAI_API_KEY の設定が必要です (設定ファイルは同梱しません)。");
        }
        else if (m.StartsWith("foundry:", StringComparison.OrdinalIgnoreCase))
        {
            AddWarningOnce(plan, "FOUNDRY_KEY_REQUIRED",
                $"プロファイル '{key}' は Microsoft Foundry ({m}) で判定します。配布先で環境変数 AZURE_OPENAI_API_KEY と AZURE_OPENAI_ENDPOINT の設定が必要です (設定ファイルは同梱しません)。");
        }
        else if (m.StartsWith("jev-", StringComparison.OrdinalIgnoreCase))
        {
            AddWarningOnce(plan, "JEV_KEY_REQUIRED",
                $"プロファイル '{key}' は Jev ({m}) で判定します。配布先で環境変数 TYPESAFE_API_KEY の設定が必要です (設定ファイルは同梱しません)。");
        }
    }

    private static void AddWarningOnce(PortableExportPlan plan, string code, string message)
    {
        if (plan.Warnings.Any(w => w.Code == code && w.Message == message)) return;
        plan.Warnings.Add(new PortableWarning { Code = code, Message = message });
    }

    private void RewriteInput(PipelineDefinition work, PipelineDefinition original, PortableExportPlan plan, PortableExportOptions options)
    {
        var input = work.Input ??= new PipelineInputConfig();
        var sourceType = (input.SourceType ?? "folder").Trim().ToLowerInvariant().Replace("-", string.Empty).Replace("_", string.Empty);
        var originalInput = original.Input ?? new PipelineInputConfig();

        if (sourceType == "connector")
        {
            // 読み込みはコネクタが行うので、入力フォルダ・ファイルは使わない (ブックの扱いは RewriteConnectors)
            input.SourceType = PortableConnectors.ActionType;
            input.FolderPath = InputFolderName;
            input.FilePaths = [];
            return;
        }

        if (sourceType == "script")
        {
            // 入力はスクリプトが作るので種類は変えない。フォルダ・ファイル指定だけ配布先に合わせる
            if (!string.IsNullOrWhiteSpace(input.FolderPath) || input.FilePaths.Count > 0)
            {
                plan.Warnings.Add(new PortableWarning
                {
                    Code = "SCRIPT_INPUT_REWRITTEN",
                    Message = "入力の種類がスクリプトのため、フォルダ・ファイルの指定は input フォルダ基準に置き換えました。前処理スクリプトが参照するパスを確認してください。"
                });
            }
            input.FolderPath = InputFolderName;
            input.FilePaths = [];
        }
        else
        {
            if (sourceType == "files")
            {
                plan.Warnings.Add(new PortableWarning
                {
                    Code = "INPUT_FILES_CONVERTED",
                    Message = "入力の種類が「ファイル指定」のため、input フォルダを読む「フォルダ」入力に変換しました。対象ファイルは input フォルダに置いてください。"
                });
            }
            else if (sourceType == "previousrun")
            {
                plan.Warnings.Add(new PortableWarning
                {
                    Code = "INPUT_PREVIOUS_RUN_CONVERTED",
                    Message = "入力の種類が「前回の実行結果」のため、input フォルダを読む「フォルダ」入力に変換しました。前回の実行結果は配布先にありません。"
                });
            }
            else if (sourceType != "folder" && sourceType.Length > 0)
            {
                plan.Warnings.Add(new PortableWarning
                {
                    Code = "INPUT_TYPE_CONVERTED",
                    Message = $"入力の種類 '{input.SourceType}' は配布先で使えないため、input フォルダを読む「フォルダ」入力に変換しました。"
                });
            }

            input.SourceType = "folder";
            input.FolderPath = InputFolderName;
            input.FilePaths = [];
            input.PreviousRunId = null;
            input.PreviousRouteFilter = null;
        }

        if (!options.IncludeSampleInput) return;

        try
        {
            if (sourceType == "files")
            {
                foreach (var f in originalInput.FilePaths
                             .Where(p => !string.IsNullOrWhiteSpace(p))
                             .Select(_pipelines.ResolveInputPath)
                             .Where(File.Exists))
                {
                    AddFile(plan, f, $"{InputFolderName}/{Path.GetFileName(f)}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(originalInput.FolderPath))
            {
                var folder = _pipelines.ResolveInputPath(originalInput.FolderPath);
                if (Directory.Exists(folder))
                {
                    var option = originalInput.IncludeSubdirectories ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                    foreach (var f in Directory.EnumerateFiles(folder, "*", option).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    {
                        var rel = Path.GetRelativePath(folder, f).Replace('\\', '/');
                        if (rel.Split('/').Any(seg => seg is ".git" or "node_modules" or "bin" or "obj")) continue;
                        AddFile(plan, f, $"{InputFolderName}/{rel}");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            plan.Warnings.Add(new PortableWarning { Code = "SAMPLE_INPUT_FAILED", Message = $"入力サンプルを読み取れませんでした: {ex.Message}" });
        }

        if (plan.Files.Any(f => f.RelativeDest.StartsWith(InputFolderName + "/", StringComparison.Ordinal)))
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "SAMPLE_INPUT_INCLUDED",
                Message = "元の入力フォルダのファイルを input フォルダに同梱します。機密情報が含まれていないか確認してから配布してください。"
            });
        }
    }

    // ---------------------------------------------------------------- コネクタ

    /// <summary>Excel のパスをバンドル内の input / output に書き換え、独自コネクタのフォルダを同梱する。</summary>
    private void RewriteConnectors(PipelineDefinition work, PortableExportPlan plan, PortableExportOptions options)
    {
        var dataRoot = CoreDataRoot;
        var catalog = new Connectors.ConnectorCatalog(() => Path.Combine(dataRoot, Connectors.ConnectorCatalog.FolderName));
        // 元のブック (完全パス) -> バンドル内の相対パス
        var workbooks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string Workbook(string source)
        {
            if (!workbooks.TryGetValue(source, out var rel))
            {
                rel = UniqueRelative(InputFolderName, Path.GetFileName(source), inputNames);
                workbooks[source] = rel;
            }
            return rel;
        }

        if (PortableConnectors.IsConnectorInput(work.Input))
        {
            var config = work.Input.Connector;
            if (config is null || string.IsNullOrWhiteSpace(config.Id))
            {
                plan.Warnings.Add(new PortableWarning { Code = "CONNECTOR_MISSING", Message = "入力のコネクタが指定されていません。" });
            }
            else
            {
                plan.InputConnectorId = config.Id.Trim();
                IncludeConnector(config, catalog, plan, null);
                var source = PortableConnectors.IsExcel(config) ? PortableConnectors.ResolvePath(config.Text("path"), dataRoot) : string.Empty;
                if (source.Length > 0)
                {
                    var rel = Workbook(source);
                    config.Settings["path"] = rel;
                    plan.InputWorkbook = rel;
                    IncludeInputWorkbook(source, rel, plan, options);
                }
                CheckConnectorSettings(config, plan, null, "入力");
            }
        }

        foreach (var action in PortablePipelineWalker.AllActions(work).Where(PortableConnectors.IsConnectorAction))
        {
            var config = action.Connector;
            if (config is null || string.IsNullOrWhiteSpace(config.Id))
            {
                plan.Warnings.Add(new PortableWarning { Code = "CONNECTOR_MISSING", ActionId = action.Id, Message = $"後続処理 '{action.Id}' のコネクタが指定されていません。" });
                continue;
            }

            IncludeConnector(config, catalog, plan, action.Id);
            var source = PortableConnectors.IsExcel(config) ? PortableConnectors.ResolvePath(config.Text("path"), dataRoot) : string.Empty;
            if (source.Length > 0)
            {
                var isNew = !workbooks.ContainsKey(source);
                var rel = Workbook(source);
                config.Settings["path"] = rel;
                if (isNew)
                {
                    plan.Warnings.Add(new PortableWarning
                    {
                        Code = "CONNECTOR_WORKBOOK_REQUIRED",
                        ActionId = action.Id,
                        Message = $"後続処理 '{action.Id}' の Excel ブックのパスを {rel} に書き換えました。ブックは同梱しないので、配布先でこの場所に置いてください。"
                    });
                }

                var outputPath = config.Text("outputPath").Trim().Trim('"');
                var name = outputPath.Length > 0
                    ? Path.GetFileName(outputPath)
                    : config.Flag("overwriteSource") ? string.Empty : $"{Path.GetFileNameWithoutExtension(rel)}-result{Path.GetExtension(rel)}";
                if (name.Length > 0) config.Settings["outputPath"] = UniqueRelative(OutputFolderName, name, outputNames);
            }
            CheckConnectorSettings(config, plan, action.Id, $"後続処理 '{action.Id}'");
        }
    }

    private static string UniqueRelative(string folder, string fileName, HashSet<string> used)
    {
        var candidate = fileName;
        for (var n = 2; !used.Add(candidate); n++)
        {
            candidate = $"{Path.GetFileNameWithoutExtension(fileName)}-{n}{Path.GetExtension(fileName)}";
        }
        return $"{folder}/{candidate}";
    }

    private static void IncludeInputWorkbook(string source, string rel, PortableExportPlan plan, PortableExportOptions options)
    {
        if (!options.IncludeSampleInput)
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "CONNECTOR_WORKBOOK_REQUIRED",
                Message = $"入力の Excel ブックは同梱しません。配布先で {rel} に置いてください。"
            });
            return;
        }

        if (!File.Exists(source))
        {
            plan.Warnings.Add(new PortableWarning { Code = "SAMPLE_INPUT_FAILED", Message = $"入力の Excel ブックが見つかりません: {source}" });
            return;
        }

        AddFile(plan, source, rel);
        plan.Warnings.Add(new PortableWarning
        {
            Code = "SAMPLE_INPUT_INCLUDED",
            Message = $"入力の Excel ブックを {rel} に同梱します。機密情報が含まれていないか確認してから配布してください。"
        });
    }

    /// <summary>独自コネクタはフォルダごと connectors/&lt;id&gt;/ に同梱する (組み込みは何もしない)。</summary>
    private static void IncludeConnector(Connectors.PipelineConnectorConfig config, Connectors.ConnectorCatalog catalog, PortableExportPlan plan, string? actionId)
    {
        var manifest = catalog.Find(config.Id);
        if (manifest is null)
        {
            AddWarningOnce(plan, "CONNECTOR_MISSING",
                $"コネクタ '{config.Id}' が見つからないか、connector.json が正しくありません。同梱できないため、配布先で実行できません。");
            return;
        }
        if (manifest.IsBuiltIn || plan.Connectors.Contains(manifest.Id)) return;

        plan.Connectors.Add(manifest.Id);
        try
        {
            var stack = new Stack<string>();
            stack.Push(manifest.Directory!);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                foreach (var file in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var rel = Path.GetRelativePath(manifest.Directory!, file).Replace('\\', '/');
                    AddFile(plan, file, $"{Connectors.ConnectorCatalog.FolderName}/{manifest.Id}/{rel}");
                }
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    if (Path.GetFileName(sub) is not (".git" or "node_modules" or "__pycache__")) stack.Push(sub);
                }
            }
            CheckAbsolutePaths(Connectors.ConnectorCatalog.ReadScript(manifest), plan, actionId, $"コネクタ '{manifest.Id}' のスクリプト");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddWarningOnce(plan, "CONNECTOR_MISSING", $"コネクタ '{manifest.Id}' を読み取れませんでした: {ex.Message}");
        }
    }

    private static void CheckConnectorSettings(Connectors.PipelineConnectorConfig config, PortableExportPlan plan, string? actionId, string label)
    {
        foreach (var name in (config.Settings ?? []).Select(s => s.Key).ToList())
        {
            var value = config.Text(name);
            if (!DriveRegex.IsMatch(value) && !UncRegex.IsMatch(value)) continue;
            plan.Warnings.Add(new PortableWarning
            {
                Code = "ABSOLUTE_PATH_IN_SETTING",
                ActionId = actionId,
                Message = $"{label}のコネクタ設定 '{name}' に絶対パス (C:\\... や \\\\server\\...) が含まれています。配布先の PC には存在しない可能性があります。内容は書き換えていません。"
            });
        }
    }

    private void RewritePreprocess(PipelineDefinition work, PortableExportPlan plan)
    {
        var pre = work.Preprocess ??= new PipelinePreprocessConfig();
        InlineScript(pre.Script, pre.ScriptFile, text => pre.Script = text, null, plan, "前処理");
        pre.ScriptFile = null;

        var isScriptSource = string.Equals((work.Input.SourceType ?? string.Empty).Trim(), "script", StringComparison.OrdinalIgnoreCase);
        if ((pre.Enabled || isScriptSource) && !string.IsNullOrWhiteSpace(pre.Script))
        {
            CheckAbsolutePaths(pre.Script, plan, null, "前処理スクリプト");
            plan.Warnings.Add(new PortableWarning
            {
                Code = "PREPROCESS_SCRIPT",
                Message = "前処理スクリプトは確認なしで実行されます (配布先の PC 上で PowerShell 等が動きます)。内容を確認してから配布してください。"
            });
        }

        if (pre.Llm is { Enabled: true } preLlm)
        {
            plan.AiSteps.Add(new PortableAiStep
            {
                Id = "preprocess-llm",
                ActionType = "llm",
                Engine = string.IsNullOrWhiteSpace(preLlm.Engine) ? "claude" : preLlm.Engine.Trim()
            });
        }
    }

    /// <summary>スクリプトファイル参照をインライン化する。インラインが空でファイルがあるときだけ読む (実行側の優先順位と同じ)。</summary>
    private void InlineScript(string? inline, string? scriptFile, Action<string> setScript, string? actionId, PortableExportPlan plan, string label)
    {
        if (!string.IsNullOrWhiteSpace(inline) || string.IsNullOrWhiteSpace(scriptFile)) return;
        var trimmed = scriptFile.Trim().Trim('"');
        var candidates = new List<string>();
        if (CrossPlatformPath.IsAnyRootedPath(trimmed))
        {
            if (!CrossPlatformPath.IsForeignWindowsRooted(trimmed))
            {
                candidates.Add(Path.GetFullPath(trimmed));
            }
        }
        else
        {
            var relative = CrossPlatformPath.NormalizeSeparatorsForOs(trimmed);
            candidates.Add(Path.GetFullPath(Path.Combine(CoreDataRoot, relative)));
            candidates.Add(Path.GetFullPath(relative));
        }

        var found = candidates.FirstOrDefault(File.Exists);
        if (found is null)
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "SCRIPT_FILE_MISSING",
                ActionId = actionId,
                Message = $"{label}のスクリプトファイルが見つかりません ({scriptFile})。スクリプトは空のまま出力します。"
            });
            return;
        }

        setScript(TextFileCodec.Decode(File.ReadAllBytes(found)).Text);
        plan.Warnings.Add(new PortableWarning
        {
            Code = "SCRIPT_FILE_INLINED",
            ActionId = actionId,
            Message = $"{label}のスクリプトファイル ({scriptFile}) をパイプライン定義に埋め込みました。"
        });
    }

    private static void CheckAbsolutePaths(string? script, PortableExportPlan plan, string? actionId, string label)
    {
        if (string.IsNullOrEmpty(script)) return;
        if (DriveRegex.IsMatch(script) || UncRegex.IsMatch(script))
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "ABSOLUTE_PATH_IN_SCRIPT",
                ActionId = actionId,
                Message = $"{label}に絶対パス (C:\\... や \\\\server\\...) が含まれています。配布先の PC には存在しない可能性があります。内容は書き換えていません。"
            });
        }
    }

    private void ProcessAction(
        PipelinePostActionDef action,
        PortableExportPlan plan,
        BuildState state,
        Func<string, string> registerProfile,
        HashSet<string> approvalSeen,
        HashSet<string> aiSeen)
    {
        var type = (action.ActionType ?? "none").Trim().ToLowerInvariant();
        InlineScript(action.Script, action.ScriptFile, t => action.Script = t, action.Id, plan, $"後続処理 '{action.Id}'");
        action.ScriptFile = null;
        if (type == "none") return;

        if (type == "profile" && !string.IsNullOrWhiteSpace(action.TargetProfileKey))
        {
            action.TargetProfileKey = registerProfile(action.TargetProfileKey);
        }

        if (type == "script")
        {
            CheckAbsolutePaths(action.Script, plan, action.Id, $"後続処理 '{action.Id}' のスクリプト");
        }

        if (type == "agent" && action.Agent is { } cfg)
        {
            RewriteWorkDirectory(action, cfg, plan, state);
        }

        if (!action.Enabled) return;

        if (type is "llm" or "agent" && aiSeen.Add(action.Id))
        {
            var engine = type == "llm" ? action.Llm?.Engine : action.Agent?.Engine;
            plan.AiSteps.Add(new PortableAiStep { Id = action.Id, ActionType = type, Engine = string.IsNullOrWhiteSpace(engine) ? "claude" : engine.Trim() });
        }

        if (type == "agent")
        {
            action.RequireConfirmation = true;
        }

        var needsApproval = type == "agent" || (type is "script" or PortableConnectors.ActionType && action.RequireConfirmation);
        if (needsApproval && approvalSeen.Add(action.Id))
        {
            plan.ApprovalActions.Add(new PortableApprovalAction
            {
                Id = action.Id,
                ActionType = type,
                Description = string.IsNullOrWhiteSpace(action.Description) ? action.Id : action.Description!,
                RouteId = action.RouteId
            });
        }
    }

    // ---------------------------------------------------------------- エージェントの作業フォルダ

    private void RewriteWorkDirectory(PipelinePostActionDef action, PipelineAgentConfig cfg, PortableExportPlan plan, BuildState state)
    {
        if (string.IsNullOrWhiteSpace(cfg.WorkDirectory)) return;
        var raw = cfg.WorkDirectory.Trim().Trim('"');
        var rooted = CrossPlatformPath.IsAnyRootedPath(raw);
        var foreignWindows = CrossPlatformPath.IsForeignWindowsRooted(raw);
        var dataRoot = CoreDataRoot;
        var src = CrossPlatformPath.ResolvePath(raw, dataRoot);

        if (state.WorkDirMap.TryGetValue(src, out var known))
        {
            cfg.WorkDirectory = known;
            return;
        }

        // 広すぎる指定 (データフォルダ全体・その親・ドライブ直下) は中身を丸ごとコピーしない
        var tooBroad = !foreignWindows && (IsUnderOrEqual(dataRoot, src)
            || string.Equals(Path.GetPathRoot(src)?.TrimEnd('\\', '/'), src.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
        var inside = !rooted && !tooBroad && IsUnderOrEqual(src, dataRoot);

        string destRel;
        if (inside)
        {
            destRel = Path.GetRelativePath(dataRoot, src).Replace('\\', '/');
            var top = destRel.Split('/')[0];
            if (ReservedTopLevel.Contains(top, StringComparer.OrdinalIgnoreCase)) destRel = UniqueWorkspace(src, state);
        }
        else
        {
            destRel = UniqueWorkspace(tooBroad ? Path.Combine(src, "agent-work") : src, state);
        }

        state.UsedDestinations.Add(destRel);
        state.WorkDirMap[src] = destRel;
        cfg.WorkDirectory = destRel;
        state.EmptyDirectories.Add(destRel);

        if (tooBroad)
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "WORKDIR_TOO_BROAD",
                ActionId = action.Id,
                Message = $"エージェント '{action.Id}' の作業フォルダ ({raw}) が広すぎるためコピーしませんでした。空の {destRel} を作業フォルダにします。必要なファイルは配布先で置いてください。"
            });
            return;
        }

        if (!Directory.Exists(src))
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "WORKDIR_MISSING",
                ActionId = action.Id,
                Message = $"エージェント '{action.Id}' の作業フォルダが見つかりません ({raw})。空のフォルダ {destRel} を作成します。"
            });
            return;
        }

        long total = 0;
        var count = 0;
        foreach (var f in EnumerateWorkFiles(src))
        {
            if (IsUnderOrEqual(f, plan.OutputDirectory)) continue;
            var rel = Path.GetRelativePath(src, f).Replace('\\', '/');
            total += AddFile(plan, f, $"{destRel}/{rel}");
            count++;
        }

        if (rooted || !inside || !string.Equals(destRel, raw.Replace('\\', '/').Trim('/'), StringComparison.OrdinalIgnoreCase))
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "WORKDIR_RELOCATED",
                ActionId = action.Id,
                Message = $"エージェント '{action.Id}' の作業フォルダ ({raw}) を {destRel} にコピーし、パスを書き換えました ({count} ファイル)。"
            });
        }
        if (total > 200L * 1024 * 1024)
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "WORKDIR_LARGE",
                ActionId = action.Id,
                Message = $"エージェント '{action.Id}' の作業フォルダは {total / (1024 * 1024)} MB あります。配布物が大きくなります。"
            });
        }
    }

    private static string UniqueWorkspace(string src, BuildState state)
    {
        var leaf = Path.GetFileName(src.TrimEnd('\\', '/'));
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string((string.IsNullOrWhiteSpace(leaf) ? "work" : leaf).Select(c => invalid.Contains(c) ? '-' : c).ToArray());
        var candidate = $"workspace/{safe}";
        var n = 2;
        while (state.UsedDestinations.Contains(candidate))
        {
            candidate = $"workspace/{safe}-{n++}";
        }
        return candidate;
    }

    private static IEnumerable<string> EnumerateWorkFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            List<string> subs;
            List<string> files;
            try
            {
                subs = Directory.EnumerateDirectories(dir).ToList();
                files = Directory.EnumerateFiles(dir).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var f in files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) yield return f;
            foreach (var s in subs)
            {
                var name = Path.GetFileName(s);
                if (name is ".decision-agent" or ".git") continue;
                stack.Push(s);
            }
        }
    }

    // ---------------------------------------------------------------- ランタイム

    private void DetectRuntime(PortableExportPlan plan, BuildState state, PortableExportOptions options)
    {
        if (!options.IncludeRuntime) return;

        var dir = FindRuntimeDirectory(options);
        if (dir is null)
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "RUNTIME_NOT_FOUND",
                Message = OperatingSystem.IsWindows()
                    ? "同梱用の Decision.Cli.exe (自己完結版) が見つかりません。publish.cmd で発行してから実行するか、「定義のみ」で出力してください。"
                    : "実行ファイル同梱版 (Decision.Cli.exe / run.cmd) は Windows 専用です。macOS / Linux では「定義のみ」で出力してください。"
            });
            return;
        }

        var exe = Path.Combine(dir, CliExeName);
        var runtimes = Path.Combine(dir, "runtimes");
        long size = new FileInfo(exe).Length;
        if (Directory.Exists(runtimes))
        {
            size += Directory.EnumerateFiles(runtimes, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        }
        else
        {
            plan.Warnings.Add(new PortableWarning
            {
                Code = "RUNTIME_NATIVE_MISSING",
                Message = $"{dir} に runtimes フォルダがありません。GitHub Copilot での判定が配布先で動かない可能性があります。"
            });
        }

        state.RuntimeExe = exe;
        state.RuntimeDir = Directory.Exists(runtimes) ? runtimes : null;
        plan.Runtime = new PortableRuntimeInfo { Found = true, SourceDirectory = dir, SizeBytes = size };
    }

    /// <summary>Decision.Cli.exe (単一ファイル発行) がある配布元フォルダを探す。</summary>
    private string? FindRuntimeDirectory(PortableExportOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.RuntimeSourceDirectory))
        {
            var explicitDir = Path.GetFullPath(options.RuntimeSourceDirectory.Trim());
            return File.Exists(Path.Combine(explicitDir, CliExeName)) ? explicitDir : null;
        }

        // 発行版のデスクトップアプリ (dist/DecisionStudio) から実行している場合。
        // dotnet run / ビルド出力には Decision.Cli.dll が隣にあり、exe 単体ではコピーしても動かないので除く
        var baseDir = AppContext.BaseDirectory;
        if (IsPublishedRuntime(baseDir)) return Path.GetFullPath(baseDir);

        foreach (var start in new[] { _profiles.RootDirectory, baseDir })
        {
            var current = new DirectoryInfo(start);
            for (var depth = 0; depth < 8 && current is not null; depth++)
            {
                var candidate = Path.Combine(current.FullName, "dist", "DecisionStudio");
                if (File.Exists(Path.Combine(candidate, CliExeName)) && !File.Exists(Path.Combine(candidate, "Decision.Cli.dll")))
                {
                    return candidate;
                }
                current = current.Parent;
            }
        }

        return null;
    }

    private static bool IsPublishedRuntime(string dir)
        => File.Exists(Path.Combine(dir, CliExeName))
           && Directory.Exists(Path.Combine(dir, "runtimes"))
           && !File.Exists(Path.Combine(dir, "Decision.Cli.dll"));

    // ---------------------------------------------------------------- 出力

    public string DefaultOutputDirectory(string pipelineId)
    {
        var root = CoreDataRoot;
        // パイプライン階層が profiles/.pipelines のときは親が profiles 内になるので、その外に出す
        if (IsUnderOrEqual(root, _profiles.RootDirectory))
        {
            root = Path.GetDirectoryName(_profiles.RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? root;
        }
        return Path.Combine(root, "exports", $"{pipelineId}-portable-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}");
    }

    /// <summary>この出力先が、実行中の別の書き出しに確保されているか。</summary>
    public static bool IsOutputReserved(string outputDirectory)
        => ReservedOutputs.ContainsKey(Path.GetFullPath(outputDirectory.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    /// <summary>出力先として使えるか確認し、完全パスを返す。使えないときは <see cref="PortableExportException"/>。</summary>
    public string ValidateOutputDirectory(string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new PortableExportException("出力先フォルダを指定してください。");
        }

        var full = Path.GetFullPath(outputDirectory.Trim());
        foreach (var root in new[] { _profiles.RootDirectory, _pipelines.RootDirectory })
        {
            if (IsUnderOrEqual(full, root) || IsUnderOrEqual(root, full))
            {
                throw new PortableExportException($"出力先をプロファイル・パイプラインのフォルダの中 (または外側) にはできません: {full}");
            }
        }
        if (File.Exists(full))
        {
            throw new PortableExportException($"出力先がファイルです: {full}");
        }
        if (IsOutputReserved(full))
        {
            throw new PortableExportException($"この出力先は別の書き出しが使用中です。別の出力先を指定するか、完了を待ってください: {full}");
        }
        if (Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any())
        {
            throw new PortableExportException($"出力先フォルダが空ではありません。別のフォルダを指定してください: {full}");
        }
        return full;
    }

    public async Task<PortableExportResult> ExportAsync(
        string pipelineKey,
        PortableExportOptions? options = null,
        IProgress<PortableExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new PortableExportOptions();
        var state = Build(pipelineKey, options);
        var plan = state.Plan;
        var outDir = ValidateOutputDirectory(plan.OutputDirectory);
        plan.OutputDirectory = outDir;

        // 同名の zip を黙って消さない (利用者が指定した出力先の隣にある既存ファイルかもしれない)
        if (options.CreateZip && File.Exists(outDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".zip"))
        {
            throw new PortableExportException($"同じ名前の zip が既にあります。別の出力先を指定してください: {outDir}.zip");
        }

        if (options.IncludeRuntime && !plan.Runtime.Found)
        {
            throw new PortableExportException(OperatingSystem.IsWindows()
                ? "同梱用の Decision.Cli.exe (自己完結版) が見つかりません。publish.cmd で発行してから実行するか、「定義のみ」(ランタイムを含めない) で出力してください。"
                : "実行ファイル同梱版 (Decision.Cli.exe / run.cmd) は Windows 専用です。macOS / Linux では「定義のみ」(ランタイムを含めない) で出力してください。");
        }

        var pipelineBytes = Encoding.UTF8.GetByteCount(state.PipelineJson);
        var totalBytes = plan.FilesTotalBytes + plan.Runtime.SizeBytes + pipelineBytes;
        var copier = new Copier(progress, totalBytes);

        // 同じ出力先を同時に 2 本が使うと、片方の失敗時の後始末が相手のファイルを消してしまう。先に確保した 1 本だけが書く
        var reservationKey = outDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!ReservedOutputs.TryAdd(reservationKey, 0))
        {
            throw new PortableExportException($"この出力先は別の書き出しが使用中です。別の出力先を指定するか、完了を待ってください: {outDir}");
        }

        string? tempZipPath = null;
        bool createdFresh;
        try
        {
            // 確保後に再確認する (検証から確保までの間に他のプロセスが使い始めた場合)。ここで失敗しても他者のファイルは触らない
            if (Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any())
            {
                throw new PortableExportException($"出力先フォルダが空ではありません。別のフォルダを指定してください: {outDir}");
            }
            createdFresh = !Directory.Exists(outDir);
        }
        catch
        {
            ReservedOutputs.TryRemove(reservationKey, out _);
            throw;
        }

        try
        {
            progress?.Report(new PortableExportProgress { Phase = "prepare", TotalBytes = totalBytes });
            Directory.CreateDirectory(outDir);
            foreach (var d in new[] { InputFolderName, OutputFolderName })
            {
                Directory.CreateDirectory(Path.Combine(outDir, d));
            }
            foreach (var d in state.EmptyDirectories)
            {
                Directory.CreateDirectory(Path.Combine(outDir, d.Replace('/', Path.DirectorySeparatorChar)));
            }

            // 定義
            copier.Phase = "definitions";
            var pipelinePath = Path.Combine(outDir, "pipelines", state.PipelineKey.Replace('/', Path.DirectorySeparatorChar) + PipelineStore.PipelineSuffix);
            Directory.CreateDirectory(Path.GetDirectoryName(pipelinePath)!);
            await File.WriteAllTextAsync(pipelinePath, state.PipelineJson, new UTF8Encoding(false), cancellationToken);
            copier.Add(pipelineBytes, state.PipelineKey);

            // ファイル (プロファイル・テスト・作業フォルダ・入力サンプル)
            foreach (var file in plan.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                copier.Phase = file.RelativeDest.StartsWith("profiles/", StringComparison.Ordinal) ? "definitions" : "files";
                await copier.CopyFileAsync(file.Source, Path.Combine(outDir, file.RelativeDest.Replace('/', Path.DirectorySeparatorChar)), file.RelativeDest, cancellationToken);
            }

            // ランタイム
            if (plan.Runtime.Found && state.RuntimeExe is not null)
            {
                copier.Phase = "runtime";
                var binDir = Path.Combine(outDir, RuntimeFolderName);
                Directory.CreateDirectory(binDir);
                await copier.CopyFileAsync(state.RuntimeExe, Path.Combine(binDir, CliExeName), "bin/" + CliExeName, cancellationToken);
                // アプリ本体と、含まれるライブラリのライセンス。実行ファイルと必ず一緒に配る
                foreach (var name in LicenseFiles)
                {
                    await using var source = typeof(PipelinePortableExporter).Assembly.GetManifestResourceStream(name)!;
                    await using var target = File.Create(Path.Combine(binDir, name));
                    await source.CopyToAsync(target, cancellationToken);
                }
                if (state.RuntimeDir is not null)
                {
                    foreach (var f in Directory.EnumerateFiles(state.RuntimeDir, "*", SearchOption.AllDirectories))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var rel = Path.GetRelativePath(state.RuntimeDir, f);
                        await copier.CopyFileAsync(f, Path.Combine(binDir, "runtimes", rel), "bin/runtimes/" + rel.Replace('\\', '/'), cancellationToken);
                    }
                }
            }

            // 説明書・マニフェスト・起動スクリプト
            progress?.Report(new PortableExportProgress { Phase = "docs", BytesCopied = copier.Copied, TotalBytes = totalBytes });
            var manifest = BuildManifest(plan, state, options);
            await WriteTextAsync(Path.Combine(outDir, "run.cmd"), PortableTemplates.RunCmd(), new UTF8Encoding(false), cancellationToken);
            await WriteTextAsync(Path.Combine(outDir, "README.txt"), PortableTemplates.Readme(plan, manifest), new UTF8Encoding(true), cancellationToken);
            var agentDoc = PortableTemplates.AgentGuide(plan, manifest);
            await WriteTextAsync(Path.Combine(outDir, "CLAUDE.md"), agentDoc, new UTF8Encoding(false), cancellationToken);
            await WriteTextAsync(Path.Combine(outDir, "AGENTS.md"), agentDoc, new UTF8Encoding(false), cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(outDir, ManifestFileName), JsonSerializer.Serialize(manifest, ManifestJson), new UTF8Encoding(false), cancellationToken);

            string? zipPath = null;
            if (options.CreateZip)
            {
                progress?.Report(new PortableExportProgress { Phase = "zip", BytesCopied = copier.Copied, TotalBytes = totalBytes });
                zipPath = outDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".zip";
                if (File.Exists(zipPath)) File.Delete(zipPath);
                cancellationToken.ThrowIfCancellationRequested();
                // 一時名に書いて最後に改名する。途中で失敗・中止しても同名の zip を残さない (再実行が「zip が既にあります」で止まらない)
                tempZipPath = zipPath + ".partial";
                if (File.Exists(tempZipPath)) File.Delete(tempZipPath);
                await ZipFile.CreateFromDirectoryAsync(outDir, tempZipPath, CompressionLevel.Fastest, includeBaseDirectory: true, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(tempZipPath, zipPath);
                tempZipPath = null;
            }

            progress?.Report(new PortableExportProgress { Phase = "done", BytesCopied = totalBytes, TotalBytes = totalBytes });
            return new PortableExportResult { OutputDirectory = outDir, ZipPath = zipPath, Plan = plan, TotalBytes = totalBytes };
        }
        catch
        {
            // 途中で失敗・中止したときは作りかけを残さない。この書き出しで作ったフォルダは消し、
            // 元からあった空フォルダは中身 (この書き出しが書いたもの全部) だけを消して残す
            CleanupPartialOutput(outDir, createdFresh, tempZipPath);
            throw;
        }
        finally
        {
            ReservedOutputs.TryRemove(reservationKey, out _);
        }
    }

    private static void CleanupPartialOutput(string outDir, bool createdFresh, string? tempZipPath)
    {
        try
        {
            if (tempZipPath is not null && File.Exists(tempZipPath)) File.Delete(tempZipPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        try
        {
            if (!Directory.Exists(outDir)) return;
            if (createdFresh)
            {
                Directory.Delete(outDir, recursive: true);
                return;
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(outDir).ToList())
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static PortableManifest BuildManifest(PortableExportPlan plan, BuildState state, PortableExportOptions options) => new()
    {
        ExportedAt = DateTimeOffset.Now,
        AppVersion = typeof(PipelinePortableExporter).Assembly.GetName().Version?.ToString(),
        PipelineKey = state.PipelineKey,
        PipelineId = plan.PipelineId,
        PipelineName = plan.PipelineName,
        Description = plan.Description,
        IncludesRuntime = options.IncludeRuntime && plan.Runtime.Found,
        Requirements = plan.Requirements,
        Profiles = plan.Profiles.Select(p => p.Key).ToList(),
        AiSteps = plan.AiSteps,
        ApprovalActions = plan.ApprovalActions,
        Warnings = plan.Warnings,
        Input = new PortableManifestInput
        {
            Folder = InputFolderName,
            SearchPattern = plan.InputSearchPattern,
            IncludeSubdirectories = plan.InputIncludeSubdirectories
        }
    };

    private static Task WriteTextAsync(string path, string text, Encoding encoding, CancellationToken ct)
        // バッチ・テキストは Windows の改行 (CRLF) に揃える
        => File.WriteAllTextAsync(path, text.Replace("\r\n", "\n").Replace("\n", "\r\n"), encoding, ct);

    // ---------------------------------------------------------------- 共通

    private string ProfilePath(string key) => Path.Combine(_profiles.RootDirectory, key.Replace('/', Path.DirectorySeparatorChar) + DecisionProfileStore.ProfileSuffix);

    private string TestPath(string key) => Path.Combine(_profiles.RootDirectory, key.Replace('/', Path.DirectorySeparatorChar) + DecisionProfileStore.TestSuffix);

    private static long AddFile(PortableExportPlan plan, string source, string relativeDest)
    {
        if (plan.Files.Any(f => string.Equals(f.RelativeDest, relativeDest, StringComparison.OrdinalIgnoreCase))) return 0;
        long size = 0;
        try { size = new FileInfo(source).Length; } catch (IOException) { }
        plan.Files.Add(new PortableFileCopy { Source = source, RelativeDest = relativeDest, SizeBytes = size });
        return size;
    }

    internal static bool IsUnderOrEqual(string path, string root)
    {
        var p = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(p, r, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(r + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Copier
    {
        private const long ReportStep = 4L * 1024 * 1024;
        private readonly IProgress<PortableExportProgress>? _progress;
        private readonly long _total;
        private long _lastReported;

        public Copier(IProgress<PortableExportProgress>? progress, long total)
        {
            _progress = progress;
            _total = total;
        }

        public string Phase { get; set; } = "prepare";
        public long Copied { get; private set; }

        public void Add(long bytes, string? item)
        {
            Copied += bytes;
            Report(item, force: true);
        }

        private void Report(string? item, bool force)
        {
            if (_progress is null) return;
            if (!force && Copied - _lastReported < ReportStep) return;
            _lastReported = Copied;
            _progress.Report(new PortableExportProgress { Phase = Phase, BytesCopied = Math.Min(Copied, _total), TotalBytes = _total, CurrentItem = item });
        }

        public async Task CopyFileAsync(string source, string dest, string label, CancellationToken ct)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20, useAsync: true))
            await using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                var buffer = new byte[1 << 20];
                int n;
                while ((n = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    Copied += n;
                    Report(label, force: false);
                }
            }
            try { File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(source)); } catch (IOException) { }
            Report(label, force: true);
        }
    }
}

/// <summary>パイプライン内の後続処理 (トップレベル・ブランチ配下・入れ子) を全部たどる。</summary>
public static class PortablePipelineWalker
{
    public static IEnumerable<PipelinePostActionDef> AllActions(PipelineDefinition pipeline)
    {
        foreach (var a in Walk(pipeline.PostActions)) yield return a;
        foreach (var b in pipeline.Branches ?? [])
        {
            foreach (var a in Walk(b.PostActions)) yield return a;
        }
    }

    private static IEnumerable<PipelinePostActionDef> Walk(IEnumerable<PipelinePostActionDef>? actions)
    {
        foreach (var a in actions ?? [])
        {
            yield return a;
            foreach (var child in Walk(a.PostActions)) yield return child;
        }
    }
}
