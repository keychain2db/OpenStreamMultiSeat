# Qualification-only removal of one explicitly reviewed OsmsPad driver package.
# Do not execute a bundled helper, force-delete packages, or remove certificates by subject.
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param([Parameter(Mandatory)] [ValidatePattern('^oem[0-9]+\.inf$')] [string] $PublishedInf)
$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Hay que ejecutarlo como administrador.'
}
if (-not [Environment]::Is64BitProcess) { throw 'Run this procedure in 64-bit PowerShell.' }
$drivers = @(Get-WindowsDriver -Online | Where-Object { $_.Driver -eq $PublishedInf })
if ($drivers.Count -ne 1 -or $drivers[0].ProviderName -ne 'OpenStreamMS' -or
    [IO.Path]::GetFileName($drivers[0].OriginalFileName) -ne 'osmspad.inf') {
    throw 'The explicitly selected package could not be verified as an OsmsPad package.'
}
if ($PSCmdlet.ShouldProcess($PublishedInf, 'Uninstall the reviewed OsmsPad package')) {
    & "$env:SystemRoot\System32\pnputil.exe" /delete-driver $PublishedInf /uninstall
    if ($LASTEXITCODE -notin 0, 3010) { throw "Driver removal failed ($LASTEXITCODE)." }
    if ($LASTEXITCODE -eq 3010) { Write-Warning 'Windows requires a reboot.' }
}
Write-Warning 'Device nodes and certificates are retained for separate review; no certificate is removed by subject.'
