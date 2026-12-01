# Qualification-only, conservative RDP-Tcp detach. The historical JSON journal
# is untrusted diagnostic evidence, not authority for privileged operations.
# This is intentionally not a complete removal of legacy provider installations.
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param([Guid] $OriginalProtocol = [Guid]::Empty)
$ErrorActionPreference = 'Stop'
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Hay que ejecutarlo como administrador.'
}
if (-not [Environment]::Is64BitProcess) { throw 'Run this procedure in 64-bit PowerShell.' }
$provider = [Guid]'8B0F3C51-2D7A-4F6E-A1C9-5E4D2B7F0A36'
$rdpTcp = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp'
$values = Get-ItemProperty -LiteralPath $rdpTcp
$current = [Guid]::Empty
$inner = [Guid]::Empty
if (-not [Guid]::TryParse([string]$values.LoadableProtocol_Object, [ref]$current)) {
    throw 'Cannot verify the current RDP-Tcp protocol.'
}
if ($current -eq $provider) {
    if ($OriginalProtocol -eq [Guid]::Empty -or $OriginalProtocol -eq $provider -or
        -not [Guid]::TryParse([string]$values.OsmsInnerProtocol_Object, [ref]$inner) -or
        $inner -ne $OriginalProtocol) {
        throw 'Supply the independently reviewed original protocol GUID, matching the current HKLM inner protocol. Do not derive authority from the legacy journal.'
    }
    if ($PSCmdlet.ShouldProcess('RDP-Tcp', 'Restore the explicitly reviewed inner protocol')) {
        # Recheck both values before changing the fixed listener. Do not touch
        # ServiceDll, scheduled tasks, other listeners or provider files.
        $again = Get-ItemProperty -LiteralPath $rdpTcp
        if ([string]$again.LoadableProtocol_Object -ne [string]$values.LoadableProtocol_Object -or
            [string]$again.OsmsInnerProtocol_Object -ne [string]$values.OsmsInnerProtocol_Object) {
            throw 'RDP-Tcp changed during review; no change made.'
        }
        Set-ItemProperty -LiteralPath $rdpTcp -Name LoadableProtocol_Object -Value $OriginalProtocol.ToString('B') -Type String
        Write-Host 'RDP-Tcp protocol restored. Reboot from an independently accessible console before further cleanup.'
    }
} else {
    Write-Host 'RDP-Tcp does not currently select this provider. No registry change made.'
}
Write-Warning 'Partial detach only. Legacy ServiceDll, other listeners, COM registration, driver packages, certificates, files and rollback evidence are retained for reviewed manual removal. See Native/RemoteIdd/LEGACY-REMOVAL.md.'
