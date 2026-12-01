# Historical package entry point: now stages unsigned build inputs only.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Bin,
    [Parameter(Mandatory)] [string] $OutDir
)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'Stage-UnsignedDriver.ps1') -Driver RemoteIdd -Bin $Bin -OutDir $OutDir
