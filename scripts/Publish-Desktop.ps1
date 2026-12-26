[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release',
    # 既定はリポジトリ内の dist\DecisionStudio。Windows PowerShell 5.1 では param 既定値の中で
    # $PSScriptRoot が空になり C:\dist に出力されてしまうため、既定値は本体で決める
    [string]$OutputDir = '',
    [switch]$Zip
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $root 'dist\DecisionStudio'
}
$out = [IO.Path]::GetFullPath($OutputDir)

$running = Get-Process -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($out, [StringComparison]::OrdinalIgnoreCase) }
if ($running) {
    $names = ($running | ForEach-Object { "$($_.Name) (PID $($_.Id))" }) -join ', '
    throw "出力先のアプリが起動中です。終了してから再実行してください: $names"
}

# 出力先で作成・編集されたユーザーデータは再発行しても残す (退避 → 出力先を作り直し → 戻す)
# samples は見本パイプラインの入力データ。ホームで AI と作った見本データもここに入る
$userDataFolders = @('profiles', 'pipelines', 'samples', 'history')
$backupRoot = Join-Path ([IO.Path]::GetTempPath()) ("DecisionStudio-userdata-" + [Guid]::NewGuid().ToString('N'))
$backedUp = @()
foreach ($name in $userDataFolders) {
    $path = Join-Path $out $name
    if (Test-Path $path) {
        if (-not (Test-Path $backupRoot)) {
            New-Item -ItemType Directory -Path $backupRoot | Out-Null
        }
        Move-Item $path (Join-Path $backupRoot $name)
        $backedUp += $name
    }
}
if ($backedUp) {
    Write-Host "==> keep user data: $($backedUp -join ', ') (backup: $backupRoot)" -ForegroundColor Cyan
}

# フォルダの「中身」をコピーする。Copy-Item src dest は dest が既にあると dest\src を作って二重になるため
function Copy-FolderContent([string]$Source, [string]$Destination) {
    if (-not (Test-Path $Destination)) {
        New-Item -ItemType Directory -Path $Destination | Out-Null
    }
    Copy-Item -Path (Join-Path $Source '*') -Destination $Destination -Recurse -Force
}

# 発行が途中で失敗しても、退避したユーザーデータは finally で必ず出力先へ戻す
try {
    if (Test-Path $out) {
        Remove-Item $out -Recurse -Force
    }
    New-Item -ItemType Directory -Path $out | Out-Null

    $projects = @(
        'src\Decision.Desktop\Decision.Desktop.csproj'
        'src\Decision.Mcp\Decision.Mcp.csproj'
        'src\Decision.Cli\Decision.Cli.csproj'
        'src\Decision.Updater\Decision.Updater.csproj'
    )

    # 各 exe を自己完結の単一ファイルにする。.NET ランタイム・アプリの DLL・WebView2Loader などのネイティブ DLL は exe に同梱し、
    # 初回起動時に展開する (IncludeNativeLibrariesForSelfExtract)。圧縮で 4 つの exe の合計サイズを抑える。
    # Copilot ランタイム (runtimes\<rid>\native) と wwwroot はコンテンツファイルのため exe には入れず、フォルダのまま置く
    foreach ($project in $projects) {
        Write-Host "==> publish $project ($Runtime)" -ForegroundColor Cyan
        & dotnet publish (Join-Path $root $project) `
            -c $Configuration -m:1 `
            -r $Runtime `
            --self-contained true `
            -p:PublishSingleFile=true `
            -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:EnableCompressionInSingleFile=true `
            -p:DebugType=None `
            -p:GenerateDocumentationFile=false `
            -p:PublishReferencesDocumentationFiles=false `
            -o $out
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish に失敗しました: $project"
        }
    }

    # アプリ本体と、同梱するライブラリのライセンス
    Copy-Item (Join-Path $root 'LICENSE') (Join-Path $out 'LICENSE.txt')
    Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.txt') $out

    # Desktop は Decision.Web.dll をライブラリとして内包するため、参照経由で入る Web 単体起動用ファイルは除去する
    Get-ChildItem $out -Filter 'Decision.Web.*' | Where-Object { $_.Name -ne 'Decision.Web.dll' } | Remove-Item -Force
}
finally {
    # 退避したユーザーデータを戻す。無かったフォルダ (初回発行) だけリポジトリのサンプルを配置する
    if (-not (Test-Path $out)) {
        New-Item -ItemType Directory -Path $out | Out-Null
    }
    foreach ($name in $userDataFolders) {
        $backup = Join-Path $backupRoot $name
        if (Test-Path $backup) {
            Move-Item $backup (Join-Path $out $name)
        } elseif ($name -ne 'history' -and (Test-Path (Join-Path $root $name))) {
            Write-Host "==> copy sample $name" -ForegroundColor Cyan
            Copy-FolderContent (Join-Path $root $name) (Join-Path $out $name)
            if ($name -eq 'samples') {
                # 手元で見本を実行した結果は配らない
                Get-ChildItem (Join-Path $out $name) -Directory | ForEach-Object {
                    $result = Join-Path $_.FullName 'output'
                    if (Test-Path $result) { Remove-Item $result -Recurse -Force }
                }
            }
        }
    }
    # 戻し切れたときだけ退避先を消す (何か残っていれば手で戻せるよう残す)
    if ((Test-Path $backupRoot) -and -not (Get-ChildItem $backupRoot -Force)) {
        Remove-Item $backupRoot -Force
    }
}

if (Test-Path (Join-Path $root 'docs')) {
    Write-Host '==> copy docs' -ForegroundColor Cyan
    Copy-FolderContent (Join-Path $root 'docs') (Join-Path $out 'docs')
}

$mcpConfig = [ordered]@{
    mcpServers = [ordered]@{
        'decision-studio' = [ordered]@{
            command = (Join-Path $out 'Decision.Mcp.exe')
            args    = @('--profiles', (Join-Path $out 'profiles'))
            env     = [ordered]@{ DECISION_MODE = 'live' }
        }
    }
}
$mcpConfig | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $out 'mcp.json.example') -Encoding utf8

if ($Zip) {
    $zipPath = "$out-$Runtime.zip"
    if (Test-Path $zipPath) {
        Remove-Item $zipPath -Force
    }
    Write-Host "==> zip $zipPath" -ForegroundColor Cyan
    Compress-Archive -Path "$out\*" -DestinationPath $zipPath
}

Write-Host ''
Write-Host "完了: $(Join-Path $out 'DecisionStudio.exe')" -ForegroundColor Green
