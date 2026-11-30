# Historical package entry point: now stages unsigned build inputs only.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Bin,
    [Parameter(Mandatory)] [string] $OutDir
)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot '..\..\Core\Installer\Stage-UnsignedDriver.ps1') -Driver OsmsPad -Bin $Bin -OutDir $OutDir
