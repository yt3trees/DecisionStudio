#Requires -Version 7.0

[CmdletBinding()]
param(
    [ValidateSet('mock', 'live')]
    [string]$Mode = 'mock'
)

$ErrorActionPreference = 'Stop'

$DecisionRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$ProfilesDir = Join-Path $DecisionRoot 'profiles'
$CliProject = Join-Path $DecisionRoot 'src\Decision.Cli'

function Invoke-DecisionCliJson {
    param(
        [Parameter(Mandatory)]
        [string[]]$CliArguments
    )

    $output = & dotnet run --project $CliProject --no-launch-profile -- @CliArguments 2>&1
    $exitCode = $LASTEXITCODE
    $rawOutput = ($output | Out-String).Trim()

    if ($exitCode -ne 0) {
        throw "Decision.Cli の実行に失敗しました (exit code: $exitCode)。`n$rawOutput"
    }

    try {
        return $rawOutput | ConvertFrom-Json -Depth 100 -ErrorAction Stop
    }
    catch {
        throw "Decision.Cli の JSON 出力を解析できませんでした: $($_.Exception.Message)`n$rawOutput"
    }
}

function Expand-ProfileTree {
    param(
        [Parameter(Mandatory)]
        [object[]]$Nodes
    )

    foreach ($node in $Nodes) {
        [pscustomobject][ordered]@{
            Kind       = $node.kind
            Path       = $node.path
            ProfileId  = $node.profileId
            Name       = $node.name
            TestCases  = $node.testCaseCount
        }

        if ($node.children.Count -gt 0) {
            Expand-ProfileTree -Nodes $node.children
        }
    }
}

Write-Host "1. Profile folder tree (list)"
$profileTree = @(Invoke-DecisionCliJson -CliArguments @('list', '--profiles', $ProfilesDir))
$profileRows = @(Expand-ProfileTree -Nodes $profileTree)
$profileRows | Format-Table -Property Kind, Path, Name, ProfileId, TestCases -AutoSize

Write-Host "2. Representative business use cases (Mode: $Mode)"
$samples = @(
    [pscustomobject]@{
        UseCase = 'Agent safety gate'
        Profile = 'Sample/security/agent-safety-gate'
        Text    = 'Remove-Item C:\Data\Prod\*.bak -Recurse -Force'
    }
    [pscustomobject]@{
        UseCase = 'PR senior review gate'
        Profile = 'Sample/engineering/pr-review/pr-risk-gate'
        Text    = 'EF Core Migration で本番テーブルの列削除を行う PR です。'
    }
    [pscustomobject]@{
        UseCase = 'Meeting action extraction'
        Profile = 'Sample/daily-ops/meeting-action-check'
        Text    = '金曜までに本番SSL証明書更新が必須です。'
    }
)

$runRows = foreach ($sample in $samples) {
    $result = Invoke-DecisionCliJson -CliArguments @(
        'run'
        '--profile'
        $sample.Profile
        '--text'
        $sample.Text
        '--mode'
        $Mode
        '--profiles'
        $ProfilesDir
    )

    [pscustomobject][ordered]@{
        UseCase     = $sample.UseCase
        Profile     = $sample.Profile
        Route       = $result.route
        Probability = if ($null -eq $result.primaryProbability) {
            'n/a'
        }
        else {
            '{0:0.00}' -f [double]$result.primaryProbability
        }
    }
}

$runRows | Format-Table -Property UseCase, Profile, Route, Probability -AutoSize

Write-Host "3. All profile tests (test --mode $Mode)"
$testSuites = @(Invoke-DecisionCliJson -CliArguments @(
    'test'
    '--mode'
    $Mode
    '--profiles'
    $ProfilesDir
))

$passCount = [int](($testSuites | Measure-Object -Property passed -Sum).Sum)
$warnCount = [int](($testSuites | Measure-Object -Property warned -Sum).Sum)
$failCount = [int](($testSuites | Measure-Object -Property failed -Sum).Sum)
$errorCount = [int](($testSuites | Measure-Object -Property errors -Sum).Sum)

[pscustomobject][ordered]@{
    PASS = $passCount
    WARN = $warnCount
    FAIL = $failCount + $errorCount
} | Format-Table -AutoSize
