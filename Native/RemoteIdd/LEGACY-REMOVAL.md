# Experimental driver removal and migration (review only)

The ordinary installer no longer builds, distributes, installs or automatically
removes test-signed RemoteIdd or OsmsPad packages. Keep qualification artifacts
separate from `Core/Installer/publish`. Unsigned source build and qualification tooling
remain available; the old installation entry points now fail closed; this is not approval to install experimental drivers on a
production computer or to relax Windows signature enforcement, Secure Boot or HVCI.

## Existing RemoteIdd installations

An older installer may have changed TermService, registered a protocol provider,
installed test certificates or written `%ProgramData%\OpenStreamMS\remoteidd-install.json`.
That JSON was not consistently protected. Treat it as untrusted evidence, never
as an authorization to run commands, delete paths, restore arbitrary ServiceDll
values, enable scheduled tasks or remove certificates. Do not run the old
uninstaller or its rollback scripts. The new installer blocks upgrades and
uninstallation while it detects the rollback marker, known provider directory,
COM registration or a listener using the provider. Direct `--purge-data` also
checks these indicators before any cleanup. These checks are conservative
safeguards, not a complete proof of provider absence or transactional removal.

Use an independently accessible physical console, an administrative backup and
an explicit maintenance window. Inventory the current listener protocol, COM
registration, TermService configuration, installed driver packages, certificates
and any historical third-party changes independently of the journal. For an
installation using the current `RDP-Tcp` provider, the revised
`Provider/uninstall.ps1 -OriginalProtocol <reviewed GUID> -WhatIf` previews a
partial detach. Only supply a GUID independently established as the original
protocol; it must also match the current HKLM inner-protocol value. Running
without `-WhatIf` requires confirmation and changes only the fixed RDP-Tcp
protocol value when it still selects this provider. It does not restart
TermService or delete anything. Custom legacy listener/ServiceDll changes need
separate expert review; do not blindly restore them from the journal.

Restart Windows from the independent console and verify the intended RDP
configuration before removing the independently verified provider registration,
provider files, and specific installed driver packages. Windows provides
`pnputil /enum-drivers` for inventory and `pnputil /delete-driver <published INF>
/uninstall` for an explicitly reviewed package. Do not use force deletion or
remove certificates by subject. Independently verify each certificate thumbprint
and its other consumers before deciding whether it is safe to remove. Preserve
rollback evidence outside the product directory before retiring the marker only
after cleanup is confirmed. The revised detach script intentionally does not
perform these remaining actions. An unresolved or stale indicator can prevent
normal setup until reviewed; there is no automatic bypass.

## OsmsPad

The revised `Native/OsmsPad/uninstall.ps1 -PublishedInf <oemNN.inf> -WhatIf`
previews removal of one independently selected package. It requires the exact
published INF, verifies the installed package's provider and original INF name,
and uses the Windows PnP utility without force deletion. It does not run a
bundled removal executable, remove all similarly named packages or delete test
certificates. Remaining device nodes and certificates require separate review.

These procedures and the installer checks have not been executed on Windows.
Qualification must include fresh installation, legacy upgrade refusal, direct
purge refusal, partial detach, stale journal, failed registry reads, reboot,
manual cleanup and subsequent ordinary uninstall. Earlier installers remain
unchanged; these protections do not retroactively apply to them.
