<#
.SYNOPSIS
  Generates build identity and signs the release manifest.
.DESCRIPTION
  Run with PowerShell 7. DECISION_UPDATE_PRIVATE_KEY contains an RSA PEM key.
.PARAMETER Phase
  Prepare generates embedded metadata; Sign creates release assets.
.PARAMETER Version
  Release version without a leading v.
.EXAMPLE
  ./scripts/Update-Release.ps1 -Phase Prepare -Version 1.2.3
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('Prepare', 'Sign')] [string]$Phase,
    [Parameter(Mandatory)] [ValidatePattern('^(?:\d+\.\d+\.\d+|Latest #[1-9]\d*)$')] [string]$Version,
    [Parameter(Mandatory)] [ValidateSet('stable', 'latest')] [string]$Channel,
    [Parameter(Mandatory)] [ValidatePattern('^[0-9a-fA-F]{40}$')] [string]$Commit,
    [Parameter(Mandatory)] [ValidateRange(1, 2147483647)] [long]$BuildNumber
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$metadataPath = Join-Path $root 'src/Decision.Desktop/UpdateBuild.json'
if ([string]::IsNullOrWhiteSpace($env:DECISION_UPDATE_PRIVATE_KEY)) { throw 'DECISION_UPDATE_PRIVATE_KEY is required.' }

function Invoke-Git {
    $output = & git -C $root -c core.quotepath=false @args
    if ($LASTEXITCODE -ne 0) { throw "git $args failed." }
    $output
}

# Samples.zip goes into the exe (SampleFiles.cs). The installed updater skips profiles, pipelines and samples, so the new
# version adds and refreshes the samples itself. known.json tells an untouched old sample from one the user edited.
function New-SamplePack([Text.Encoding]$Encoding) {
    if ((Invoke-Git rev-parse --is-shallow-repository) -ne 'false') { throw 'The full git history is required to list past samples.' }
    $files = @{}
    foreach ($line in Invoke-Git log -m --no-renames --format= --raw --no-abbrev HEAD -- samples pipelines profiles) {
        if ($line -notmatch '^:\d+ \d+ [0-9a-f]+ ([0-9a-f]{40}) \w+\t(.+)$' -or $Matches[1] -match '^0+$') { continue }
        if (-not $files.ContainsKey($Matches[2])) { $files[$Matches[2]] = [Collections.Generic.HashSet[string]]::new() }
        $files[$Matches[2]].Add($Matches[1]) | Out-Null
    }
    # The first signed release: every install that can update itself was unpacked from this commit or a later one.
    # Its ZIP had no samples folder.
    $shipped = @(Invoke-Git ls-tree -r --name-only 2db71c57734014d5147bb2e71849680e7c6c6812 -- pipelines profiles)
    $temp = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $temp | Out-Null
    try {
        $known = Join-Path $temp 'known.json'
        [IO.File]::WriteAllText($known, (@{ files = $files; shipped = $shipped } | ConvertTo-Json -Compress -Depth 4), $Encoding)
        Invoke-Git archive --format=zip "--output=$(Join-Path $root 'src/Decision.Desktop/Samples.zip')" "--add-file=$known" HEAD samples pipelines profiles
    } finally { Remove-Item -LiteralPath $temp -Recurse -Force }
}

$rsa = [System.Security.Cryptography.RSA]::Create()
try {
    $rsa.ImportFromPem($env:DECISION_UPDATE_PRIVATE_KEY)
    if ($rsa.KeySize -lt 2048) { throw 'RSA key must be at least 2048 bits.' }
    $identity = [ordered]@{ version = $Version; channel = $Channel; commit = $Commit.ToLowerInvariant(); buildNumber = $BuildNumber }
    $utf8 = [System.Text.UTF8Encoding]::new($false)
    if ($Phase -eq 'Prepare') {
        $identity.publicKey = $rsa.ExportSubjectPublicKeyInfoPem()
        [IO.File]::WriteAllText($metadataPath, ($identity | ConvertTo-Json -Compress), $utf8)
        New-SamplePack $utf8
    } else {
        $zip = Join-Path $root 'dist/DecisionStudio-win-x64.zip'
        if (-not (Test-Path -LiteralPath $zip -PathType Leaf)) { throw "Missing release asset: $zip" }
        $identity.sha256 = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        $identity.file = 'DecisionStudio-win-x64.zip'
        $bytes = $utf8.GetBytes(($identity | ConvertTo-Json -Compress))
        $signature = $rsa.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        [IO.File]::WriteAllBytes((Join-Path $root 'dist/update.json'), $bytes)
        [IO.File]::WriteAllBytes((Join-Path $root 'dist/update.json.sig'), $signature)
    }
} finally { $rsa.Dispose() }
