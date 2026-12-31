# Input connector: reads a JSON array file and outputs one object per element.
# Keep this file ASCII so that Windows PowerShell 5.1 reads it correctly.
$ErrorActionPreference = 'Stop'

$settings = $env:CONNECTOR_SETTINGS | ConvertFrom-Json
$path = [string]$settings.path
if ([string]::IsNullOrWhiteSpace($path)) {
    throw 'Set "path" to a JSON file.'
}
if (-not [System.IO.Path]::IsPathRooted($path)) {
    # connectors/<id>/ -> the folder that holds connectors/
    $path = Join-Path (Join-Path (Join-Path $env:CONNECTOR_DIR '..') '..') $path
}
if (-not (Test-Path -LiteralPath $path)) {
    throw "File not found: $path"
}

$data = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
foreach ($item in $data) {
    $item
}
