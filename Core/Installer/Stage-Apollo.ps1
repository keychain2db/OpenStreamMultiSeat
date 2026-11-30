# Windows PowerShell 5.1. Stage a previously reviewed Apollo source-build artifact.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ArtifactRoot,
    [Parameter(Mandatory=$true)][string]$ManifestPath,
    [Parameter(Mandatory=$true)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedManifestSha256
)
$ErrorActionPreference = 'Stop'
$baseCommit = 'adc5c5a0bd80831ce495434bb16aee2cd4175fb8'
$companionCommit = '417d647a53e92a95fc5625ae75ed5979eddcfda3'
$companionTree = '82617df6f6e547b9221c867117cdb9e73f27d343'
$integrationContract = 'remoteidd-v3-primary-admission-v2-display-binding-v3-freshness-v1-restricted-pairing'
$destination = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path 'Apollo'
if (Test-Path -LiteralPath $destination) { throw 'Apollo staging already exists. Move it aside after stopping any running instances.' }
$source = (Resolve-Path -LiteralPath $ArtifactRoot).Path
$manifest = (Resolve-Path -LiteralPath $ManifestPath).Path
function Assert-NoReparsePoint([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    while ($null -ne $item) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point rejected: $($item.FullName)" }
        if ($item -is [IO.FileInfo]) { $item = $item.Directory } else { $item = $item.Parent }
    }
}
Assert-NoReparsePoint $manifest
Assert-NoReparsePoint $source

# Verify, parse and stage the same bytes from one bounded read.
$inputStream = [IO.File]::OpenRead($manifest)
$reader = [IO.BinaryReader]::new($inputStream)
try {
    $length = $inputStream.Length
    if ($length -gt 4MB) { throw 'Manifest too large.' }
    $manifestBytes = $reader.ReadBytes([int]$length)
    if ($manifestBytes.Length -ne $length) { throw 'Incomplete manifest read.' }
} finally {
    $reader.Dispose()
}
$hash = [Security.Cryptography.SHA256]::Create()
try {
    $manifestSha256 = [BitConverter]::ToString($hash.ComputeHash($manifestBytes)).Replace('-', '')
} finally {
    $hash.Dispose()
}
if ($manifestSha256 -ne $ExpectedManifestSha256) { throw 'Manifest SHA-256 mismatch.' }

$manifestText = [IO.StreamReader]::new([IO.MemoryStream]::new($manifestBytes), [Text.Encoding]::Default)
try {
    $data = $manifestText.ReadToEnd() | ConvertFrom-Json
} finally {
    $manifestText.Dispose()
}
if ($data.upstreamCommit -cne $baseCommit) { throw 'Unexpected Apollo upstream source commit.' }
if ($data.companionCommit -cne $companionCommit) { throw 'Unexpected Apollo companion commit.' }
if ($data.companionTree -cne $companionTree) { throw 'Unexpected Apollo companion tree.' }
if ($data.integrationContract -cne $integrationContract) { throw 'Missing or unexpected Apollo companion integration contract.' }

$temp = "$destination.stage-$([guid]::NewGuid().ToString('N'))"
$seen = @{}
try {
    New-Item -ItemType Directory -Path $temp | Out-Null
    foreach ($entry in $data.files.PSObject.Properties) {
        $relative = $entry.Name
        if ([string]::IsNullOrWhiteSpace($relative) -or $relative -match '[\\:<>"|?*\x00-\x1f]' -or
            ($relative.Split('/') | Where-Object { $_ -eq '' -or $_ -eq '.' -or $_ -eq '..' -or $_ -match '[. ]$' })) { throw "Invalid payload path: $relative" }
        $extension = [IO.Path]::GetExtension($relative)
        $asset = $relative.StartsWith('assets/', [StringComparison]::OrdinalIgnoreCase)
        if ($asset) {
            if ($extension -in '.exe','.dll','.sys','.bat','.cmd','.ps1','.msi','.inf') { throw "Executable asset rejected: $relative" }
        } elseif ($relative.Contains('/') -or ($relative -cnotin 'sunshine.exe','LICENSE','NOTICE' -and $extension -ne '.dll' -and $relative -notlike '*-LICENSE.txt')) {
            throw "Unexpected payload path: $relative"
        }
        if ($seen.ContainsKey($relative) -or [string]$entry.Value -notmatch '^[0-9a-fA-F]{64}$') { throw 'Invalid or duplicate payload entry.' }
        $seen[$relative] = $true
        $from = Join-Path $source $relative
        Assert-NoReparsePoint $from
        if (-not (Test-Path -LiteralPath $from -PathType Leaf)) { throw "Missing payload file: $relative" }
        $to = Join-Path $temp $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $to) -Force | Out-Null
        Copy-Item -LiteralPath $from -Destination $to
        if ((Get-FileHash -LiteralPath $to -Algorithm SHA256).Hash -ne $entry.Value) { throw "Payload hash mismatch: $relative" }
    }
    if (-not $seen.ContainsKey('sunshine.exe') -or -not $seen.ContainsKey('LICENSE') -or -not $seen.ContainsKey('assets/apps.json') -or
        -not ($seen.Keys | Where-Object { $_ -clike 'assets/web/*' })) { throw 'Incomplete Apollo payload.' }
    [IO.File]::WriteAllBytes((Join-Path $temp 'apollo-payload.json'), $manifestBytes)
    Move-Item -LiteralPath $temp -Destination $destination
    Write-Host "Verified Apollo payload staged at $destination"
} finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
