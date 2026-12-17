[CmdletBinding()]
param(
    [string]$Profile,
    [string]$Text,
    [string]$Json,
    [ValidateSet('live', 'mock')]
    [string]$Mode = 'live',
    [switch]$RunTests,
    [string]$ProfilesDir = "$PSScriptRoot\..\profiles"
)

if (-not [string]::IsNullOrWhiteSpace($Text) -and -not [string]::IsNullOrWhiteSpace($Json)) {
    throw 'Text と Json は同時に指定できません。'
}

$dotnetArgs = @(
    'run'
    '--project'
    "$PSScriptRoot\..\src\Decision.Cli"
    '--no-launch-profile'
    '--'
)

if ($RunTests) {
    $dotnetArgs += 'test'
}
else {
    $dotnetArgs += 'run'
}

$dotnetArgs += @(
    '--mode'
    $Mode
    '--profiles'
    $ProfilesDir
)

if (-not [string]::IsNullOrWhiteSpace($Profile)) {
    $dotnetArgs += @('--profile', $Profile)
}

if (-not [string]::IsNullOrWhiteSpace($Text)) {
    $dotnetArgs += @('--text', $Text)
}

if (-not [string]::IsNullOrWhiteSpace($Json)) {
    $dotnetArgs += @('--json', $Json)
}

$output = & dotnet @dotnetArgs 2>&1
if ($LASTEXITCODE -ne 0) {
    $details = ($output | Out-String).Trim()
    throw "Decision CLI の実行に失敗しました (exit code: $LASTEXITCODE)。$details"
}

try {
    return $output | Out-String | ConvertFrom-Json
}
catch {
    throw "Decision CLI の JSON 出力を解析できませんでした: $($_.Exception.Message)"
}
