[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release',
    [string]$OutputDir = "$PSScriptRoot\..\dist\DecisionStudio",
    [switch]$Zip
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..").Path
$out = [IO.Path]::GetFullPath($OutputDir)

$running = Get-Process -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($out, [StringComparison]::OrdinalIgnoreCase) }
if ($running) {
    $names = ($running | ForEach-Object { "$($_.Name) (PID $($_.Id))" }) -join ', '
    throw "出力先のアプリが起動中です。終了してから再実行してください: $names"
}

$historyBackup = $null
if (Test-Path (Join-Path $out 'history')) {
    $historyBackup = Join-Path ([IO.Path]::GetTempPath()) ("DecisionStudio-history-" + [Guid]::NewGuid().ToString('N'))
    Move-Item (Join-Path $out 'history') $historyBackup
}

if (Test-Path $out) {
    Remove-Item $out -Recurse -Force
}
New-Item -ItemType Directory -Path $out | Out-Null

$projects = @(
    'src\Decision.Desktop\Decision.Desktop.csproj'
    'src\Decision.Mcp\Decision.Mcp.csproj'
    'src\Decision.Cli\Decision.Cli.csproj'
)

foreach ($project in $projects) {
    Write-Host "==> publish $project ($Runtime)" -ForegroundColor Cyan
    & dotnet publish (Join-Path $root $project) `
        -c $Configuration `
        -r $Runtime `
        --self-contained true `
        -p:PublishSingleFile=false `
        -p:DebugType=None `
        -o $out
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish に失敗しました: $project"
    }
}

# Desktop は Decision.Web.dll をライブラリとして内包するため、参照経由で入る Web 単体起動用ファイルは除去する
Get-ChildItem $out -Filter 'Decision.Web.*' | Where-Object { $_.Name -ne 'Decision.Web.dll' } | Remove-Item -Force

Write-Host '==> copy profiles / pipelines / docs' -ForegroundColor Cyan
Copy-Item (Join-Path $root 'profiles') (Join-Path $out 'profiles') -Recurse
if (Test-Path (Join-Path $root 'pipelines')) {
    Copy-Item (Join-Path $root 'pipelines') (Join-Path $out 'pipelines') -Recurse
}
if (Test-Path (Join-Path $root 'docs')) {
    Copy-Item (Join-Path $root 'docs') (Join-Path $out 'docs') -Recurse
}

if ($historyBackup) {
    Move-Item $historyBackup (Join-Path $out 'history')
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