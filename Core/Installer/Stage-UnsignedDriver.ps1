# Stage qualification build inputs without adding a signature. This script does not sign,
# install, register, elevate or change Windows trust/boot settings.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('RemoteIdd', 'OsmsPad')] [string] $Driver,
    [Parameter(Mandatory)] [string] $Bin,
    [Parameter(Mandatory)] [string] $OutDir
)
$ErrorActionPreference = 'Stop'

function Assert-PlainPath([string] $Path) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    while ($null -ne $item) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Reparse point is not a qualification staging input: $($item.FullName)"
        }
        $item = if ($item -is [IO.FileInfo]) { $item.Directory } else { $item.Parent }
    }
}

$source = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Bin))
$destination = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir))
Assert-PlainPath $source
if (-not (Get-Item -LiteralPath $source).PSIsContainer) { throw 'Build input must be a directory.' }
$parent = [IO.Path]::GetDirectoryName($destination)
if (-not $parent) { throw 'Qualification staging must use a new child directory.' }
Assert-PlainPath $parent
if (-not (Get-Item -LiteralPath $parent).PSIsContainer) { throw 'Output parent must be a directory.' }
if (Test-Path -LiteralPath $destination) { throw 'Output already exists; choose a new directory.' }

$names = if ($Driver -eq 'RemoteIdd') {
    @('RemoteIdd.dll', 'RemoteIdd.inf', 'OsmsRdsProvider.dll')
} else {
    @('OsmsPad.dll', 'OsmsPad.inf', 'OsmsPadSetup.exe', 'OsmsPadTest.exe')
}
foreach ($name in $names) {
    $file = Join-Path $source $name
    Assert-PlainPath $file
    if ((Get-Item -LiteralPath $file).PSIsContainer) { throw "Expected build file: $name" }
}
# Exclusive directory creation; no overwrite or recursive deletion of user paths.
New-Item -ItemType Directory -Path $destination -ErrorAction Stop | Out-Null
Assert-PlainPath $destination
foreach ($name in $names) {
    $file = Join-Path $source $name
    Assert-PlainPath $file
    [IO.File]::Copy($file, (Join-Path $destination $name), $false)
}
Write-Host "$Driver build inputs staged in $destination. No catalog, signature, installation or trust change was produced. Existing signatures were not validated."
