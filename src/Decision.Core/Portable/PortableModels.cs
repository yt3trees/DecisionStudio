using System.Text.Json.Serialization;

namespace Decision.Core.Portable;

/// <summary>ポータブル出力 (パイプライン 1 本と関連プロファイルを自己完結フォルダにする) の設定。</summary>
public sealed class PortableExportOptions
{
    /// <summary>出力先フォルダ。空なら <c>&lt;パイプライン階層の親&gt;/exports/&lt;pipelineId&gt;-portable-&lt;日時&gt;</c>。</summary>
    public string? OutputDirectory { get; set; }

    /// <summary>true で Decision.Cli.exe と runtimes/ を bin/ に同梱する (フル版)。false は定義のみ。</summary>
    public bool IncludeRuntime { get; set; } = true;

    /// <summary>プロファイルの単体テスト (.tests.json) を含める。</summary>
    public bool IncludeTests { get; set; } = true;

    /// <summary>元の入力フォルダのファイルを input/ にコピーする。機密情報を含みうるため既定は false。</summary>
    public bool IncludeSampleInput { get; set; }

    /// <summary>出力フォルダと同じ場所に <c>&lt;出力フォルダ&gt;.zip</c> を作る。</summary>
    public bool CreateZip { get; set; } = true;

    /// <summary>ランタイムの取得元を明示する場合のフォルダ (Decision.Cli.exe がある場所)。</summary>
    public string? RuntimeSourceDirectory { get; set; }
}

public sealed class PortableWarning
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("actionId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionId { get; set; }
}

public sealed class PortableProfileInfo
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("sourcePath")]
    public string SourcePath { get; set; } = string.Empty;

    [JsonPropertyName("hasTests")]
    public bool HasTests { get; set; }

    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }
}

public sealed class PortableFileCopy
{
    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    /// <summary>出力フォルダからの相対パス ("/" 区切り)。</summary>
    [JsonPropertyName("relativeDest")]
    public string RelativeDest { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }
}

public sealed class PortableApprovalAction
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("actionType")]
    public string ActionType { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("routeId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RouteId { get; set; }
}

public sealed class PortableAiStep
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("actionType")]
    public string ActionType { get; set; } = string.Empty;

    /// <summary>パイプラインに設定されているエンジン ("claude" / "copilot")。実行時に上書きできる。</summary>
    [JsonPropertyName("engine")]
    public string Engine { get; set; } = string.Empty;
}

public sealed class PortableRequirements
{
    /// <summary>判定に GitHub Copilot を使うプロファイルがある (配布先で Copilot サインインが要る)。</summary>
    [JsonPropertyName("needsCopilotLogin")]
    public bool NeedsCopilotLogin { get; set; }

    /// <summary>llm / agent の後続処理がある (配布先で Claude Code か Copilot が要る)。</summary>
    [JsonPropertyName("aiStepsPresent")]
    public bool AiStepsPresent { get; set; }
}

public sealed class PortableRuntimeInfo
{
    [JsonPropertyName("found")]
    public bool Found { get; set; }

    [JsonPropertyName("sourceDirectory")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceDirectory { get; set; }

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }
}

/// <summary>出力前の解析結果。ディスクには何も書かない。</summary>
public sealed class PortableExportPlan
{
    public string PipelineKey { get; set; } = string.Empty;
    public string PipelineId { get; set; } = string.Empty;
    public string PipelineName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string OutputDirectory { get; set; } = string.Empty;
    public List<PortableProfileInfo> Profiles { get; set; } = [];
    public List<PortableFileCopy> Files { get; set; } = [];
    public List<PortableWarning> Warnings { get; set; } = [];
    public List<PortableApprovalAction> ApprovalActions { get; set; } = [];
    public List<PortableAiStep> AiSteps { get; set; } = [];
    public PortableRequirements Requirements { get; set; } = new();
    public PortableRuntimeInfo Runtime { get; set; } = new();
    public string InputSearchPattern { get; set; } = string.Empty;
    public bool InputIncludeSubdirectories { get; set; }

    /// <summary>入力がコネクタのときの id。それ以外は null。</summary>
    public string? InputConnectorId { get; set; }

    /// <summary>入力が Excel のときのブックの置き場所 (バンドル基準)。それ以外は null。</summary>
    public string? InputWorkbook { get; set; }

    /// <summary>同梱する独自コネクタの id。</summary>
    public List<string> Connectors { get; set; } = [];

    /// <summary>コピー対象ファイルの合計バイト数 (ランタイムを除く)。</summary>
    public long FilesTotalBytes => Files.Sum(f => f.SizeBytes);
}

public sealed class PortableExportProgress
{
    /// <summary>prepare / definitions / files / runtime / docs / zip / done</summary>
    public string Phase { get; set; } = string.Empty;
    public long BytesCopied { get; set; }
    public long TotalBytes { get; set; }
    public string? CurrentItem { get; set; }
}

public sealed class PortableExportResult
{
    public string OutputDirectory { get; set; } = string.Empty;
    public string? ZipPath { get; set; }
    public PortableExportPlan Plan { get; set; } = new();
    public long TotalBytes { get; set; }
}

/// <summary>ポータブル出力が続けられないとき (出力先不正・ランタイム未検出・依存プロファイル欠落など)。メッセージは日本語。</summary>
public sealed class PortableExportException : Exception
{
    public PortableExportException(string message) : base(message) { }
}

/// <summary>portable.json の中身。</summary>
public sealed class PortableManifest
{
    public const int CurrentFormatVersion = 1;

    [JsonPropertyName("formatVersion")]
    public int FormatVersion { get; set; } = CurrentFormatVersion;

    [JsonPropertyName("exportedAt")]
    public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.Now;

    [JsonPropertyName("appVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppVersion { get; set; }

    [JsonPropertyName("pipelineKey")]
    public string PipelineKey { get; set; } = string.Empty;

    [JsonPropertyName("pipelineId")]
    public string PipelineId { get; set; } = string.Empty;

    [JsonPropertyName("pipelineName")]
    public string PipelineName { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("includesRuntime")]
    public bool IncludesRuntime { get; set; }

    [JsonPropertyName("requirements")]
    public PortableRequirements Requirements { get; set; } = new();

    [JsonPropertyName("profiles")]
    public List<string> Profiles { get; set; } = [];

    [JsonPropertyName("aiSteps")]
    public List<PortableAiStep> AiSteps { get; set; } = [];

    [JsonPropertyName("approvalActions")]
    public List<PortableApprovalAction> ApprovalActions { get; set; } = [];

    [JsonPropertyName("warnings")]
    public List<PortableWarning> Warnings { get; set; } = [];

    [JsonPropertyName("input")]
    public PortableManifestInput Input { get; set; } = new();
}

public sealed class PortableManifestInput
{
    [JsonPropertyName("folder")]
    public string Folder { get; set; } = "input";

    [JsonPropertyName("searchPattern")]
    public string SearchPattern { get; set; } = string.Empty;

    [JsonPropertyName("includeSubdirectories")]
    public bool IncludeSubdirectories { get; set; }
}
