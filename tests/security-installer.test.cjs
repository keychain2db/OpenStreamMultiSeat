// Source-level packaging regression checks; Windows setup and execution still need testing.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const root = path.join(__dirname, '..');
const read = name => fs.readFileSync(path.join(root, name), 'utf8');

test('normal installer verifies package provenance and web assets before compiling the installer', () => {
  const script = read('Core/Installer/build-installer.bat');
  const verify = script.indexOf('tests\\verify-package.cjs');
  const compile = script.indexOf('%ISCC% %ISCC_ARGS%');
  assert.ok(verify >= 0 && compile > verify);
  assert.match(script, /verify-package\.cjs" "%PUBLISH_DIR%"/);
});
test('ordinary installer Run section does not install or remove experimental drivers', () => {
  const script = read('Core/Installer/setup.iss');
  const run = script.split(/^\[Run\]\r?$/m)[1].split(/^\[UninstallRun\]\r?$/m)[0];
  const commands = run.split('\n').filter(line => !line.trimStart().startsWith(';')).join('\n');
  assert.doesNotMatch(commands, /remoteidd-pkg|osmspad-pkg|SkipTestSigningCheck|certutil/i);
  assert.match(commands, /--install --silent/);
});

test('controller manifest contains exact version-specific official release paths and hashes', () => {
  const entries = JSON.parse(read('Core/Installer/controller-dependencies.json'));
  assert.equal(entries.length, 2);
  assert.deepEqual(entries.map(d => [d.Name, d.Url, d.Sha256]), [
    ['ViGEmBus', 'https://github.com/nefarius/ViGEmBus/releases/download/v1.22.0/ViGEmBus_1.22.0_x64_x86_arm64.exe', '89220A7865076B342892F98865F3499FB7C4CFD673159E89D352C360FD014C6A'],
    ['HidHide', 'https://github.com/nefarius/HidHide/releases/download/v1.5.230.0/HidHide_1.5.230_x64.exe', 'F4BBBCB82E6258641B887C74BC81C4C5F66E4AA811808DFC304347687B7605F6'],
  ]);
  for (const d of entries) assert.equal(d.FileName, new URL(d.Url).pathname.split('/').pop());
  assert.match(read('OpenStreamMS.csproj'), /EmbeddedResource Include="Core\\Installer\\controller-dependencies\.json"/);
});

test('localized service registration status matches the generated installer message table', () => {
  const table = read('Core/Installer/messages.generated.iss');
  const generated = [...table.matchAll(/^\w+\.StatusInstallService=(.*)$/gm)].map(m => m[1]).sort();
  const localized = fs.readdirSync(path.join(root, 'Core/Installer/messages'))
    .filter(file => file.endsWith('.json'))
    .map(file => JSON.parse(read('Core/Installer/messages/' + file)).StatusInstallService).sort();
  assert.deepEqual(generated, localized);
});


test('normal installer excludes experimental driver packages and never invokes legacy rollback', () => {
  const build = read('Core/Installer/build-installer.bat');
  assert.doesNotMatch(build, /package-remoteidd\.ps1|Native\\OsmsPad\\package\.ps1|Native\\RemoteIdd\\build\.cmd/);
  assert.match(build, /if exist "%PUBLISH_DIR%\\remoteidd-pkg"[\s\S]*?exit \/b 1/);
  assert.match(build, /if exist "%PUBLISH_DIR%\\osmspad-pkg"[\s\S]*?exit \/b 1/);
  const setup = read('Core/Installer/setup.iss');
  const uninstall = setup.split(/^\[UninstallRun\]\r?$/m)[1].split(/^\[UninstallDelete\]\r?$/m)[0];
  assert.doesNotMatch(uninstall, /uninstall\.ps1|UninstallRemoteIdd|UninstallOsmsPad/);
  assert.match(setup, /function HasRemoteIddInstallation[\s\S]*?remoteidd-install\.json[\s\S]*?RegGetSubkeyNames[\s\S]*?LoadableProtocol_Object/);
  assert.match(setup, /function PrepareToInstall[\s\S]*?if HasRemoteIddInstallation\(\) then[\s\S]*?Exit;[\s\S]*?StopAppProcesses/);
  assert.match(setup, /function InitializeUninstall[\s\S]*?Result := False;[\s\S]*?if HasRemoteIddInstallation\(\) then[\s\S]*?Exit;/);
});


test('Windows native qualification compiles authenticated single/dual monitor paths without installing drivers', () => {
  const workflow = read('.github/workflows/validate.yml');
  const native = workflow.slice(workflow.indexOf('  native-windows:'), workflow.indexOf('  apollo-companion:'));
  assert.match(native, /dual: \['0', '1'\]/);
  assert.match(native, /RIDD_SKIP_GPU_TESTS: '1'/);
  assert.match(native, /call Native\\RemoteIdd\\build\.cmd/);
  assert.doesNotMatch(native, /pnputil|package-remoteidd|signtool|upload-artifact|install\.ps1/i);
});


test('manual driver rollback no longer executes paths or commands from a legacy journal', () => {
  const remote = read('Native/RemoteIdd/Provider/uninstall.ps1');
  assert.match(remote, /OriginalProtocol[\s\S]*?Guid\]::TryParse[\s\S]*?\$inner -ne \$OriginalProtocol/);
  assert.match(remote, /ShouldProcess[\s\S]*?Set-ItemProperty -LiteralPath \$rdpTcp -Name LoadableProtocol_Object/);
  assert.doesNotMatch(remote, /Get-Content|ConvertFrom-Json|Remove-Item|Start-Process|regsvr32|Enable-ScheduledTask|Restart-TermService/);
  const pad = read('Native/OsmsPad/uninstall.ps1');
  assert.match(pad, /ValidatePattern\('\^oem\[0-9\]\+/);
  assert.match(pad, /ProviderName -ne 'OpenStreamMS'[\s\S]*?OriginalFileName\) -ne 'osmspad.inf'/);
  assert.match(pad, /ShouldProcess[\s\S]*?pnputil\.exe" \/delete-driver \$PublishedInf \/uninstall/);
  assert.doesNotMatch(pad, /Remove-Item|\/force|OsmsPadSetup\.exe/);
  const purge = read('Core/Helpers/DataPurge.cs');
  assert.match(purge, /if \(HasRemoteIddRemovalEvidence\(\)\)[\s\S]*?return 1;[\s\S]*?RemoveIsolatedUsers/);
  assert.match(purge, /PathPresent\(Path.Combine\(commonData, "remoteidd-install\.json"\)\)/);
  assert.match(purge, /RegistryView.Registry64[\s\S]*?GetSubKeyNames\(\)/);
});

test('dedicated account operations require persistent SID ownership and never reset an existing password', () => {
  const account = read('Core/Helpers/IsolatedUserManager.cs');
  const secret = read('Core/Helpers/IsolatedUserSecret.cs');
  assert.match(secret, /L\$OpenStreamMS_OwnedAccount_/);
  assert.match(account, /owned is null \|\| !owned.Matches\(sid\)/);
  assert.match(account, /RequirePasswordIdentity\(username, password, sid\);\s*IsolatedUserSecret.Store\(username, sid, password\)/);
  assert.doesNotMatch(account, /NetUserSetInfo|Directory.Delete\(|DeleteProfileWithRetryAsync/);
  assert.match(account, /var sid = RequireOwnedAccount\(username\);\s*RdpSessionCreator.LogoffLocalAccountSessions/);
  assert.match(account, /ListManagedAccounts\(\) => ListReservedAccounts\(\).Where\(IsOwnedAccount\)/);
  const session = read('Core/Api/StreamSessionService.cs');
  assert.match(session, /RequireOwnedAccount\(entry.Name\)/);
  assert.match(session, /Ephemeral profile cleanup incomplete/);
  assert.doesNotMatch(session, /DeleteProfileWithRetryAsync/);
  assert.match(read('Core/Helpers/DataPurge.cs'), /ListUnverifiedManagedAccounts\(\).Count != 0/);
});

test('privileged purge only traverses administrator-controlled trees and retains unknown data', () => {
  const purge = read('Core/Helpers/DataPurge.cs');
  assert.match(purge, /RequireAdminControlledPurgeTree\(programData\)[\s\S]*?Directory.Delete\(programData, recursive: true\)/);
  assert.doesNotMatch(purge, /RemoveStreamProfiles|RemoveTempFiles|File.SetAttributes|Path.GetTempPath\(/);
  const acl = read('Core/Helpers/SecureFile.cs');
  assert.match(acl, /RequireAdminControlledPurgeTree[\s\S]*?RejectReparsePoint\(item.FullName\)[\s\S]*?GetOwner[\s\S]*?FileSystemRights & ~allowed/);
  const setup = read('Core/Installer/setup.iss');
  assert.doesNotMatch(setup, /DelTree\(ExpandConstant\('\{app\}'\)/);
  assert.match(setup, /Exec\(ExpandConstant\('\{app\}\\\{#AppExeName\}'\), '--purge-data'[\s\S]*?ResultCode <> 0/);
});

test('legacy manual installers fail closed and package helpers only stage unsigned inputs', () => {
  for (const name of ['Native/RemoteIdd/Provider/install.ps1', 'Native/OsmsPad/install.ps1']) {
    const script = read(name);
    assert.match(script, /^throw '/m);
    assert.doesNotMatch(script, /Import-Certificate|New-SelfSignedCertificate|pnputil|regsvr32|Set-ItemProperty|Stop-Process/i);
  }
  for (const name of ['Core/Installer/package-remoteidd.ps1', 'Native/OsmsPad/package.ps1']) {
    assert.match(read(name), /Stage-UnsignedDriver\.ps1/);
    assert.doesNotMatch(read(name), /New-SelfSignedCertificate|signtool|Remove-Item/i);
  }
  const stage = read('Core/Installer/Stage-UnsignedDriver.ps1');
  assert.match(stage, /Assert-PlainPath \$source[\s\S]*?if \(Test-Path -LiteralPath \$destination\) \{ throw/);
  assert.match(stage, /\[IO.File\]::Copy\(\$file, \(Join-Path \$destination \$name\), \$false\)/);
  assert.doesNotMatch(stage, /Import-Certificate|New-SelfSignedCertificate|Remove-Item|signtool|pnputil/i);
});

test('Windows staging validation parses scripts and exercises inert inputs without installing drivers', () => {
  const workflow = read('.github/workflows/validate.yml');
  assert.match(workflow, /qualification-staging:[\s\S]*?shell: powershell\s+run: \.\/tests\/qualification-staging\.ps1/);
  const fixture = read('tests/qualification-staging.ps1');
  assert.match(fixture, /Parser\]::ParseFile/);
  assert.match(fixture, /fake build input/);
  assert.match(fixture, /Get-FileHash/);
  assert.match(fixture, /Missing input must fail before output creation/);
  assert.match(fixture, /-ItemType Junction/);
  assert.doesNotMatch(fixture, /Import-Certificate|New-SelfSignedCertificate|pnputil|regsvr32|Restart-Service/i);
});

test('external purge confirms service shutdown and describes partial deletion accurately', () => {
  const purge = read('Core/Helpers/DataPurge.cs');
  assert.match(purge, /ConfirmServiceStopped\(requestStop: true\)[\s\S]*?ListUnverifiedManagedAccounts/);
  assert.match(purge, /service.Stop\(stopDependentServices: false\)/);
  assert.match(purge, /WaitForStatus\(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds\(30\)\)/);
  assert.match(purge, /NativeErrorCode: 1060/);
  const setup = read('Core/Installer/setup.iss');
  assert.match(setup, /Attempt verified external data cleanup\?/);
  assert.match(setup, /shared temporary files are retained/);
  assert.doesNotMatch(setup, /Msg\('AskPurgeData'\)/);
});

test('privileged directory checks reject absent and uninspectable discretionary ACLs', () => {
  const source = read('Core/Helpers/SecureFile.cs');
  assert.match(source, /parent.GetAccessControl\(AccessControlSections.Access \| AccessControlSections.Owner\);\s*RequireInspectableDacl\(security\)/);
  assert.match(source, /DiscretionaryAclPresent[\s\S]*?DiscretionaryAcl is not \{ \} dacl/);
  assert.match(source, /ace is not CommonAce common \|\| common.IsCallback/);
  assert.match(source, /RequireAdminControlledPurgeTree[\s\S]*?RequireInspectableDacl\(security\)/);
});

test('global policy restoration is bound to protected records rather than legacy journals', () => {
  const single = read('Core/Helpers/SingleSessionPerUser.cs');
  assert.match(single, /LsaPrivateData\.Write\(Journal,[\s\S]*?Write\(0\)/);
  assert.match(single, /if \(current == 0\) Write\(original\)/);
  assert.doesNotMatch(single, /SavedMigrated|Write\(1\)/);
  const shutdown = read('Core/Helpers/ShutdownRight.cs');
  assert.match(shutdown, /RequireOwnedAccount\(username\)/);
  assert.match(shutdown, /LsaPrivateData\.Write\(Journal, RemovedUsers\)[\s\S]*?policy.Remove\(Users, Privilege\)/);
  assert.doesNotMatch(shutdown, /policy.Add\(Admins|File.WriteAllText|File.Delete/);
  const steam = read('Services/Gamepad/SteamXboxFilter.cs');
  assert.match(steam, /foreach \(var cls in Classes\)[\s\S]*?LsaPrivateData.Read\(Journal\(cls\)\)/);
  assert.match(steam, /Same\(current, WithoutSteam\(previous\)\)/);
  assert.doesNotMatch(steam, /GetValueNames\(|previous.Concat/);
  const consoleLock = read('Services/Seats/ConsoleLockGuard.cs');
  assert.doesNotMatch(consoleLock, /ReadAllText|SetValue|DeleteValue|File.Delete/);
});

test('device rollback uses protected records and never restores an unrecorded USB driver', () => {
  const journal = read('Core/Helpers/DeviceRollbackJournal.cs');
  assert.match(journal, /LsaPrivateData.Read\(key\)/);
  assert.match(journal, /LsaPrivateData.Write\(key, value\)/);
  assert.match(journal, /!ids.Add\(id\(record\)\)/);
  const usb = read('Services/Seats/SeatUsbCapture.cs');
  const acl = read('Services/Seats/SeatDeviceAccess.cs');
  for (const source of [usb, acl]) {
    assert.match(source, /DeviceRollbackJournal.RequireNoLegacy\(JournalPath\)/);
    assert.doesNotMatch(source, /File.ReadAllText\(JournalPath\)|File.WriteAllText\(JournalPath/);
  }
  assert.match(usb, /if \(record is null\) return false;[\s\S]*?Setup.Install\(instanceId, winUsb: false, preferInf: record.Inf\)/);
  assert.match(usb, /new ReadOnlySpan<char>\(\(char\*\)\(det \+ DETAIL_INF_OFFSET\), 260\)/);
  assert.match(acl, /SameDescriptor\(current, record.AppliedSds\)/);
  assert.match(acl, /if \(!GamepadSessionIsolation.DevSetup.RestartOrCycle\(device, "para devolverlo[\s\S]*?foreach \(var n in nodes\)[\s\S]*?Restored device security could not be verified[\s\S]*?RemoveRestoredRecords\(nodes\)/);
  assert.doesNotMatch(usb, /Convert.ToHexString\(managed/);
  assert.doesNotMatch(read('Services/Gamepad/PadCapture.cs'), /Convert.ToHexString\(report/);
});

test('purge preserves unresolved policy evidence after attempted restoration', () => {
  const purge = read('Core/Helpers/DataPurge.cs');
  assert.match(purge, /SeatDeviceAccess.RestoreAll\(\);[\s\S]*?RequireNoPendingPolicyRollback\(programData\);[\s\S]*?Directory.Delete\(programData/);
  assert.match(purge, /Legacy policy rollback evidence requires manual review before purge/);
  assert.match(purge, /LsaPrivateData.Read\(key\) is not null/);
  assert.match(read('Program.cs'), /static void Uninstall\(bool silent = false\)[\s\S]*?DataPurge.ConfirmServiceStopped\(requestStop: true\)/);
});

test('profile operations and Explorer restarts retain the original Windows logon identity', () => {
  const helper = read('Core/Helpers/ProcessInSession.cs');
  assert.match(helper, /RunAsBoundSessionUser<T>[\s\S]*?MatchesBoundToken\(token, binding\)[\s\S]*?CreateEnvironmentBlock[\s\S]*?WindowsIdentity.RunImpersonated\(token, \(\) => action\(env\)\)/);
  const policy = read('Core/Helpers/IsolatedSessionPolicy.cs');
  assert.match(policy, /RequireOwnedAccount\(username\)[\s\S]*?sid.Equals\(binding.AccountSid\)[\s\S]*?RunAsBoundSessionUser\(binding/);
  const profile = read('Core/Helpers/StreamProfileSetup.cs');
  assert.match(profile, /RunAsBoundSessionUser\(binding, BuildOverridesForUser\)/);
  assert.match(profile, /using var process = new SafeProcessHandle\(raw, ownsHandle: true\)[\s\S]*?OpenProcessToken\(process,[\s\S]*?MatchesBoundToken\(token, binding\)[\s\S]*?QueryFullProcessImageNameW\(process,[\s\S]*?TerminateProcess\(process, 1\)[\s\S]*?WaitForSingleObject\(process, 3000\)/);
  assert.match(profile, /expectedAccountSid: binding.AccountSid, expectedLogonId: binding.LogonId/);
  assert.doesNotMatch(profile, /KillUserProcesses|GetProcessById|KillInSession/);
  const steam = read('Core/Helpers/SteamIsolation.cs');
  assert.match(steam, /LaunchInSession\(binding.SessionId, exe, "--prepare-steam-profile"[\s\S]*?expectedAccountSid: binding.AccountSid, expectedLogonId: binding.LogonId/);
  assert.match(steam, /PrepareCurrentUserProfile\(\)[\s\S]*?identity.IsSystem \|\| process.SessionId == 0[\s\S]*?CreateShortcut/);
});

test('USB interface GUID changes preserve recorded registrations and refuse uncertain rollback', () => {
  const usb = read('Services/Seats/SeatUsbCapture.cs');
  assert.match(usb, /new CaptureRecord\(instanceId, actualClass, actualInf, registration\)[\s\S]*?SetInterfaceGuids\(instanceId, registration, restore: false\)/);
  assert.match(usb, /record.Registration \?\? throw[\s\S]*?RequireRecordedState\(ReadInterfaceGuids\(instanceId\)\)/);
  assert.match(usb, /SetInterfaceGuids\(instanceId, registration, restore: true\);\s*Journal\(remove: instanceId\)/);
  assert.match(usb, /RegistryValueKind.MultiString/);
  assert.match(usb, /values.Any\(v => Guid.Parse\(v\) == InterfaceGuid\)/);
  assert.match(usb, /WinUSB driver or interface registration is not confirmed/);
});

test('queued USB and ACL arrival work revalidates current intent under the common mutation gate', () => {
  const usb = read('Services/Seats/SeatUsbCapture.cs');
  const acl = read('Services/Seats/SeatDeviceAccess.cs');
  assert.match(usb, /lock \(DeviceRollbackJournal.MutationGate\)[\s\S]*?_active.TryGetValue\(instanceId, out var currentOwner\)\) return currentOwner == owner/);
  assert.match(usb, /Task.Run\([\s\S]*?lock \(DeviceRollbackJournal.MutationGate\)[\s\S]*?if \(!_journalIds.Contains\(id\) \|\| _active.ContainsKey\(id\)\) return;[\s\S]*?ReleaseCore\(id\)/);
  assert.match(acl, /public void Dispose[\s\S]*?lock \(DeviceRollbackJournal.MutationGate\)[\s\S]*?_ports.Remove\(port\)/);
  const arrival = acl.slice(acl.indexOf('public static void OnDeviceArrived'), acl.indexOf('public static string? SystemOpenedKind'));
  assert.match(arrival, /Task.Run\([\s\S]*?lock \(DeviceRollbackJournal.MutationGate\)[\s\S]*?UsbRootOf\(instanceId\)[\s\S]*?_ports.TryGetValue\(port, out var reservation\)\) sid = reservation.Sid/);
  assert.match(arrival, /Descendants\(root\).Prepend\(root\).Any/);
  assert.doesNotMatch(arrival, /string\? userSid = sid/);
});


test('USB capture ownership is lifecycle-specific and callers cannot adopt or release another reader', () => {
  const usb = read('Services/Seats/SeatUsbCapture.cs');
  assert.match(usb, /Dictionary<string, Guid> _active/);
  assert.match(usb, /Capture\(string instanceId, Guid owner\)[\s\S]*?currentOwner == owner/);
  assert.match(usb, /Release\(string instanceId, Guid owner\)[\s\S]*?currentOwner != owner\) return false/);
  assert.match(usb, /finally \{ lock \(_journalLock\) _active.Remove\(instanceId\); \}/);
  const pad = read('Services/Gamepad/PadCapture.cs');
  assert.match(pad, /UsbCapture.Capture\(node, _captureOwner\)/);
  assert.doesNotMatch(pad, /UsbCapture.IsCaptured\(node\) \|\|/);
  const seat = read('Services/Seats/SeatManager.cs');
  assert.match(seat, /UsbCapture.Capture\(node, active.CaptureOwner\)/);
  assert.match(seat, /UsbCapture.Release\(node, CaptureOwner\)/);
  const side = read('Services/Gamepad/GamepadSessionIsolation.cs');
  assert.match(side, /foreach \(var node in _sideInputs\)\s*Seats.UsbCapture.Release\(node, _sideInputOwner\)/);
});


test('device ACL reservations are retired by the exact owning lifecycle', () => {
  const acl = read('Services/Seats/SeatDeviceAccess.cs');
  assert.match(acl, /Dictionary<string, \(Reservation Owner, string Sid\)> _ports/);
  assert.match(acl, /if \(_retired\) return false;[\s\S]*?existing.Owner != this/);
  assert.match(acl, /_retired = true;[\s\S]*?existing.Owner != this\) continue;[\s\S]*?_ports.Remove\(port\)/);
  const seat = read('Services/Seats/SeatManager.cs');
  assert.match(seat, /_reservedPorts.TryAdd\(seat.Id, reservation\)[\s\S]*?reservation.Reserve\(port, sid, seat.Name\)/);
  assert.match(seat, /_reservedPorts.TryRemove\(id, out var reserved\)\) reserved.Dispose\(\)/);
  assert.match(read('Services/Seats/SeatManager.Restart.cs'), /_reservedPorts.TryRemove\(seat.Id, out var reserved\)\) reserved.Dispose\(\)/);
});


test('ACL subtree mutations preflight all records and verify restoration before clearing evidence', () => {
  const acl = read('Services/Seats/SeatDeviceAccess.cs');
  assert.match(acl, /var changes = nodes.Select[\s\S]*?RecordReservations\(changes\);[\s\S]*?Security.Set\(change.Id, sddl\)/);
  assert.match(acl, /foreach \(var n in nodes\) RequireRestorable\(Security.Get\(n\), byId\[n\]\);[\s\S]*?Security.Set\(n, record.OriginalSds\)/);
  assert.match(acl, /Could not restart the restored device[\s\S]*?Restored device security could not be verified[\s\S]*?RemoveRestoredRecords\(nodes\)/);
  assert.match(acl, /foreach \(var add in changes\)[\s\S]*?SaveJournal\(list\)/);
  assert.match(acl, /DeviceRollbackJournal.Write\(DeviceRollbackJournal.AccessKey, list, r => r.Id\);\s*_journalIds = list.Select/);
});

test('device-controlled HID parsing bounds field dimensions, spans and incomplete reports', () => {
  const parser = read('Services/Seats/SeatHid.cs');
  assert.match(parser, /\(long\)size \* count > MaxReportBits - off/);
  assert.match(parser, /count > MaxInputValues - inputValues/);
  assert.match(parser, /bitOffset < 0 \|\| bitSize is < 1 or > 32/);
  assert.match(parser, /if \(!layout.IsCompleteReport\(id, report.Length\)\) return/);
  const usb = read('Services/Seats/SeatUsbCapture.cs');
  assert.match(usb, /rdl > 0 && rdl <= n/);
  assert.match(usb, /read <= 0 \|\| read > managed.Length/);
  assert.match(usb, /length > configuration.Length - i/);
  assert.match(usb, /count > \(length - 6\) \/ 3/);
  assert.doesNotMatch(read('Services/Gamepad/PadCapture.cs'), /Buttons:X|\{s.ThumbLX\}|\{s.ThumbLY\}/);
});


test('WinUSB reader cancellation drains overlapped I/O and gates driver restoration on worker completion', () => {
  const lifetime = read('Services/Seats/UsbReaderLifetime.cs');
  assert.match(lifetime, /_wait = \[owner\._stop, _ready\]/);
  assert.match(lifetime, /WinUsb_ReadPipe\(usb, pipe, buffer, length, IntPtr.Zero, &operation\)/);
  assert.match(lifetime, /CancelIoEx\(file, &operation\);[\s\S]*?WinUsb_GetOverlappedResult\(usb, &operation, out _, true\)/);
  assert.match(lifetime, /else _completion.TrySetException\(failure\)/);
  const usb = read('Services/Seats/SeatUsbCapture.cs');
  const pad = read('Services/Gamepad/PadCapture.cs');
  for (const reader of [usb, pad]) {
    assert.match(reader, /RunWorker\(Run\)/);
    assert.doesNotMatch(reader, /WinUsb_AbortPipe|_thread.Join\(2000\)/);
  }
  assert.match(usb, /finally \{ state.ReleaseAll\(\); \}/);
  assert.match(pad, /Task.WhenAll\(_readers.Select\(r => r.Completion\)\)[\s\S]*?if \(t.IsCompletedSuccessfully\) Finish\(\)/);
  assert.match(pad, /OwnerKey => \$"seat:\{_owner\}:\{_session\}:\{_captureOwner\}"/);
  const seat = read('Services/Seats/SeatManager.cs');
  assert.match(seat, /Task.WhenAll\(Readers.Select\(r => r.Completion\)\)[\s\S]*?t.GetAwaiter\(\).GetResult\(\);\s*RestoreCaptured\(\)/);
  assert.doesNotMatch(seat, /tipo=\{ev.Kind\}|dx=\{ev.Dx\}/);
});


test('HID held keys and buttons are aggregated across report identities', () => {
  const hid = read('Services/Seats/SeatHid.cs');
  assert.match(hid, /Dictionary<byte, HashSet<ushort>> _reportKeys/);
  assert.match(hid, /Dictionary<ushort, int> _keys/);
  assert.match(hid, /_reportKeys.TryGetValue\(reportId, out var previous\)/);
  assert.match(hid, /int count = _keys\[sc\] - 1;[\s\S]*?if \(count == 0\)/);
  assert.match(hid, /foreach \(int held in _reportButtons.Values\) combined \|= held/);
  assert.match(hid, /_reportButtons.Clear\(\);[\s\S]*?_reportKeys.Clear\(\)/);
  assert.doesNotMatch(hid, /KeysOfReport/);
});


test('seat restart retires input readers before changing logon and binds callbacks to one agent', () => {
  const seat = read('Services/Seats/SeatManager.cs');
  const add = seat.slice(seat.indexOf('private static void AddInputReader('), seat.indexOf('// ── Parte de la consola'));
  assert.match(add, /var channel = active.AgentChannel;[\s\S]*?channel.Send\(SeatMsg.Input/);
  assert.doesNotMatch(add, /active.AgentChannel.Send/);
  assert.match(seat, /QuiesceReadersForRestart[\s\S]*?Task.WhenAll\(Readers.Select\(r => r.Completion\).Append\(Pads\?\.Retirement[\s\S]*?completion.Wait\(TimeSpan.FromSeconds\(5\)\)[\s\S]*?Readers.Clear\(\)/);
  const restart = read('Services/Seats/SeatManager.Restart.cs');
  assert.match(restart, /active.QuiesceReadersForRestart\(\);[\s\S]*?sessions.RestartWithGeneration\(session.Id\)/);
  assert.match(restart, /active.AgentChannel = agent.Channel;[\s\S]*?foreach \(var node in active.Captured\) AddInputReader/);
  assert.doesNotMatch(restart, /Start\(seat.Id\);/);
  assert.match(seat, /msg.Value.Type == SeatMsg.Input && _sessionRestarting.ContainsKey\(seat.Id\)\) continue/);
});


test('controller capture does not declare a partial composite isolated', () => {
  const pad = read('Services/Gamepad/PadCapture.cs');
  assert.match(pad, /FindTargets\(port\) is not \{ \} targets/);
  assert.match(pad, /ready.Count != pads.Count \|\| others.Any[\s\S]*?return true;[\s\S]*?_pending.Remove\(port\)/);
  assert.doesNotMatch(read('Services/Seats/SeatAgent.cs'), /Logger\.Log\(.*ev\.(?:Code|Flags|Dx|Dy)/);
});


test('virtual controller retirement does not swallow a native disconnect failure', () => {
  const source = read('Services/Gamepad/ViGEmPads.cs');
  const destroy = source.slice(source.indexOf('public void Destroy(uint id)'), source.indexOf('public void Dispose()'));
  assert.match(destroy, /_pads.TryGetValue\(id, out pad\)[\s\S]*?pad.Disconnect\(\);[\s\S]*?_pads.Remove\(id\)/);
  assert.doesNotMatch(destroy, /catch/);
});

test('seat lifecycle owns queued work and rejects stale presentation callbacks', () => {
  const gate = read('Services/Seats/SeatOperationGate.cs');
  assert.match(gate, /_operations.ContainsKey\(id\)/);
  assert.match(gate, /ReferenceEquals\(current, this\)/);
  const seat = read('Services/Seats/SeatManager.cs');
  assert.match(seat, /var operation = _operations.Enter\(id\);[\s\S]*?Task.Run\(\(\) => \{ using \(operation\) DoStart/);
  assert.match(seat, /await _operations.Close\(\);[\s\S]*?StopCore\(seat.Id\)/);
  assert.match(seat, /private void OnPresentationLost[\s\S]*?await _operations.WhenIdle[\s\S]*?ReferenceEquals\(current, expected\)[\s\S]*?ReferenceEquals\(current.AgentChannel, expectedAgent\)/);
  assert.match(seat, /Readjust\(Guid id, ActiveSeatSession expected\)[\s\S]*?ReferenceEquals\(current, expected\)[\s\S]*?StopCore\(id, restarting: true\);[\s\S]*?DoStart/);
  const restart = read('Services/Seats/SeatManager.Restart.cs');
  assert.match(restart, /_operations.Enter\(seatId\)[\s\S]*?using \(operation\) DoRestartSession/);
});


test('stopped seat retains retirement ownership until both HID and controller cleanup succeed', () => {
  const seat = read('Services/Seats/SeatManager.cs');
  assert.match(seat, /_retiringSeats\[id\] = active.Retirement;[\s\S]*?active.Dispose\(\)/);
  assert.match(seat, /private void RequireRetired[\s\S]*?!retirement.IsCompletedSuccessfully[\s\S]*?_retiringSeats.TryRemove/);
  assert.match(seat, /PrepareStart\(Seat seat\)[\s\S]*?RequireRetired\(seat.Id\)/);
  assert.match(seat, /Delete\(Guid id\)[\s\S]*?RequireRetired\(id\);[\s\S]*?_seats.TryRemove/);
  assert.match(seat, /await Task.WhenAll\(hid, pads\);\s*_retirement.TrySetResult/);
  assert.match(read('Services/Gamepad/PadCapture.cs'), /if \(!UsbCapture.Release\(node, _captureOwner\)\) restored = false/);
});


test('seat restart waits for the requested stream generation and verifies the bound logon', () => {
  const restart = read('Services/Seats/SeatManager.Restart.cs');
  const wait = restart.slice(restart.indexOf('internal static void WaitSessionBack'),restart.indexOf('private static RdpSessionCreator.RdpLogonBinding? RequireRunningGeneration'));
  assert.match(wait, /Stopwatch.StartNew/);
  assert.match(wait, /LifecycleGeneration\) != generation/);
  assert.doesNotMatch(wait, /session.State is SessionState.Error or SessionState.Stopped/);
  assert.match(restart, /generation = sessions.RestartWithGeneration\(session.Id\);[\s\S]*?WaitSessionBack\(session, generation\)/);
  assert.match(restart, /RdpSessionCreator.RequireBoundLogon\(binding, session.RdpSessionId\)/);
  const seat = read('Services/Seats/SeatManager.cs');
  assert.match(seat, /expectedAccountSid: asSystem \? null : identity\.AccountSid/);
  assert.match(seat, /!MatchesPresentation\(active, session\)\) return true/);
});


test('transitioning seat retains claimed ports in the no-session reservation instead of falling back to console', () => {
  const seat = read('Services/Seats/SeatManager.cs');
  const route = seat.slice(seat.indexOf('public bool TryGetSeatWindowsSession'), seat.indexOf('// ── Inventario'));
  assert.match(route, /windowsSession = uint.MaxValue;[\s\S]*?!MatchesPresentation\(active, session\)\) return true/);
  assert.match(route, /retiring \|\| seat.State != SeatState.Running/);
  assert.match(seat, /active is null \|\| sessions.Get\(sid\) is \{ \} ownedStream && MatchesPresentation\(active, ownedStream\)/);
  const gamepad = read('Services/Gamepad/GamepadSessionIsolation.cs');
  assert.match(gamepad, /NoSession = 0xFFFFFFFF/);
  assert.match(gamepad, /if \(_seats.TryGetSeatWindowsSession\(usb, out var seatSession\)\) return seatSession/);
});


test('seat handshake uses bounded cancellable control reads and closes unpublished pipes', () => {
  const ipc = read('Services/Seats/SeatIpc.cs');
  assert.match(ipc, /MaxHandshake = 16 \* 1024/);
  assert.match(ipc, /ReadExactlyAsync\(_header.AsMemory\(\), cancellationToken\)[\s\S]*?len > MaxHandshake[\s\S]*?new byte\[len\]/);
  const seat = read('Services/Seats/SeatManager.cs');
  assert.match(seat, /ReceiveHandshakeAsync\(agentTimeoutCts.Token\)/);
  assert.match(seat, /ReceiveHandshakeAsync\(hostTimeoutCts.Token\)/);
  assert.match(seat, /JsonArray \{ Count: 3 \}/);
  assert.match(seat, /try \{ hostServer\?\.Dispose\(\); \} finally[\s\S]*?try \{ agentServer.Dispose\(\); \}/);
});

test('seat texture transfer uses retained process objects, not reopened numeric PIDs', () => {
  const broker = read('Services/Seats/HandleBroker.cs');
  const duplicate = broker.slice(broker.indexOf('private static long[] DuplicateRing'));
  assert.match(duplicate, /SafeProcessHandle source, long\[\] handles, TransferTarget destination/);
  assert.doesNotMatch(duplicate, /OpenProcess\(/);
  assert.match(duplicate, /handles.Any\(h => h <= 0\)/);
  assert.match(broker, /GetProcessId\(process\) == \(uint\)pid[\s\S]*?WaitForSingleObject\(process, 0\) == 0x102/);
  assert.match(broker, /MatchesBoundToken\(token, binding\)[\s\S]*?QueryFullProcessImageName/);
  const manager = read('Services/Seats/SeatManager.cs');
  assert.match(manager, /retainProcessHandle: h => launched = h/);
  assert.match(manager, /AcceptFrom\(hostServer, pid => HandleBroker.IsLivePeer\(hostProcess, pid\)/);
  assert.match(manager, /AgentProcess.Dispose\(\);\s*HostProcess.Dispose\(\)/);
  const restart = read('Services/Seats/SeatManager.Restart.cs');
  assert.match(restart, /RequirePresenter\(active.HostProcess, active.ConsoleBinding\)[\s\S]*?StageRing\(agent.Process, agent.Handles, active.LuidLow, active.LuidHigh\)/);
  const control = read('Services/Seats/SeatHostControl.cs');
  assert.match(control, /HandleBroker.BindTray\(clientPid, binding\)/);
  assert.match(control, /retainProcessHandle: h => launched = h/);
});

test('seat pipes require protected first-instance local endpoints and verify connected ownership', () => {
  const ipc = read('Services/Seats/SeatIpc.cs');
  assert.match(ipc, /O:SYD:P\(A;;GA;;;SY\)\(A;;0x0012008b;;;\{client.Value\}\)/);
  assert.match(ipc, /CreateNamedPipeW\([\s\S]*?0x40080003, 0x8, 1/);
  assert.match(ipc, /TokenImpersonationLevel.Identification, HandleInheritability.None/);
  assert.match(ipc, /GetSecurityInfo\(client.SafePipeHandle[\s\S]*?LocalSystemSid[\s\S]*?PipeServerSession\(client\) != 0/);
  const manager = read('Services/Seats/SeatManager.cs');
  assert.match(manager, /SeatPipes.ClientInSession\(agentServer, windowsSession\)/);
  assert.match(manager, /SeatPipes.ClientInSession\(hostServer, console.SessionId\)/);
  const control = read('Services/Seats/SeatHostControl.cs');
  assert.match(control, /SeatPipes.CreateServer\(PipeName, binding.AccountSid\)/);
  assert.match(control, /SeatPipes.CreateClient\(PipeName\)/);
});

test('seat bridge validates direction, length and control authority before forwarding', () => {
  const ipc = read('Services/Seats/SeatIpc.cs');
  assert.match(ipc, /!allowHeader\(\(SeatMsg\)_header\[4\], len\)[\s\S]*?new byte\[len\]/);
  const policy = read('Services/Seats/SeatBridgePolicy.cs');
  assert.match(policy, /"audio_format"[\s\S]*?"audio_missing"[\s\S]*?_ => false/);
  assert.doesNotMatch(policy, /"reattach"|"waiting"|"stop"/);
  assert.match(policy, /\(ulong\)pitch \* h <= \(ulong\)\(data.Length - 24\)/);
  const manager = read('Services/Seats/SeatManager.cs');
  assert.match(manager, /Receive\(SeatBridgePolicy.AgentHeader\)[\s\S]*?AgentPayload\(msg.Value.Type, msg.Value.Data\)[\s\S]*?HostChannel.Send/);
  assert.match(manager, /Receive\(SeatBridgePolicy.HostHeader\)[\s\S]*?HostMonitorMode/);
});

test('presenter owns received texture handles and joins its receiver before graphics cleanup', () => {
  const ring = read('Services/Seats/ReceivedTextureRing.cs');
  assert.match(ring, /values.Any\(value => value <= 0\)[\s\S]*?values.Distinct\(\).Count\(\) != Count/);
  assert.match(ring, /new SafeFileHandle\(new IntPtr\(value\), true\)/);
  const host = read('Services/Seats/SeatHost.cs');
  assert.match(host, /using var handles = ReceivedTextureRing.Parse/);
  assert.match(host, /OpenTextureRing\(dev1, handles, width, height\);\s*handles.Dispose\(\)/);
  assert.match(host, /Interlocked.Exchange\(ref _pendingHandles, received\)\?\.Dispose\(\)/);
  assert.match(host, /receiveThread is \{ IsAlive: true \}\) receiveThread.Join\(\);[\s\S]*?Interlocked.Exchange\(ref _pendingHandles, null\)\?\.Dispose\(\);[\s\S]*?Cleanup\(\)/);
  assert.match(host, /texture.Description[\s\S]*?desc.Width[\s\S]*?desc.Format[\s\S]*?desc.SampleDescription.Count != 1/);
});

test('tray connection and running presentations are retired when the original console changes', () => {
  const control = read('Services/Seats/SeatHostControl.cs');
  assert.match(control, /WaitForConsoleOperation\(server.WaitForConnectionAsync\(ct\), binding, ct\)/);
  assert.match(control, /server.ReadAsync\(new byte\[1\].AsMemory\(\), ct\)[\s\S]*?if \(await read != 0\) throw/);
  assert.match(control, /Task.WhenAny\(operation, Task.Delay\(1000, ct\)\)[\s\S]*?RequireConsole\(binding\)/);
  const manager = read('Services/Seats/SeatManager.cs');
  assert.match(manager, /PresenterStillCurrent[\s\S]*?RequireConsole\(presentation.ConsoleBinding\)[\s\S]*?LivePid\(presentation.HostProcess\)/);
  assert.match(manager, /!PresenterStillCurrent\(presentation\)[\s\S]*?OnPresentationLost/);
});

test('failed texture duplication rolls back only the handles created in the unpublished batch', () => {
  const broker = read('Services/Seats/HandleBroker.cs');
  const batch = broker.slice(broker.indexOf('private static long[] DuplicateRing'));
  assert.match(batch, /for \(; completed < handles.Length; completed\+\+\)[\s\S]*?PublishHandle/);
  assert.match(batch, /catch[\s\S]*?RollBackUnpublished\(destination, duplicated, completed\)[\s\S]*?i < count[\s\S]*?CloseUnpublishedHandle\(destination.Process, new IntPtr\(handles\[i\]\), IntPtr.Zero,[\s\S]*?DUPLICATE_CLOSE_SOURCE/);
  assert.match(read('Services/Seats/SeatManager.cs'), /StageRing\(agentProcess, agentHandles, luidLow, luidHigh\)/);
});

test('seat management writes use a bounded control packet and close on incomplete delivery', () => {
  const ipc = read('Services/Seats/SeatIpc.cs');
  assert.match(ipc, /SendControlJson[\s\S]*?payload.Length is <= 0 or > MaxHandshake[\s\S]*?CancellationTokenSource\(timeoutMs\)[\s\S]*?Monitor.TryEnter\(_write, timeoutMs\)[\s\S]*?WriteAsync\(packet.AsMemory\(\), deadline.Token\)[\s\S]*?stream.Dispose\(\)/);
  assert.match(read('Services/Seats/SeatManager.cs'), /hostChannel.SendControlJson\(init\)/);
  assert.match(read('Services/Seats/SeatHostControl.cs'), /channel.Receive\(SeatChannel.ControlHeader\)/);
});

test('waiting image is generated inside the presenter without privileged filesystem staging', () => {
  const restart = read('Services/Seats/SeatManager.Restart.cs');
  assert.doesNotMatch(restart, /seat-wait-|File.WriteAllBytes|\["path"\]/);
  assert.match(restart, /\["op"\] = "waiting"[\s\S]*?\["title"\][\s\S]*?\["subtitle"\]/);
  const host = read('Services/Seats/SeatHost.cs');
  assert.doesNotMatch(host, /File.ReadAllBytes\(waitPath\)/);
  assert.match(host, /frameWidth \* frameHeight > 16 \* 1024 \* 1024[\s\S]*?WaitingImage.Render\(frameWidth, frameHeight, title, subtitle\)/);
});

test('replacement agent waits for old relay retirement and snapshots ring and frame together', () => {
  const restart = read('Services/Seats/SeatManager.Restart.cs');
  assert.match(restart, /active.QuiesceReadersForRestart\(\);\s*active.RetireAgentBridge\(\);\s*ShowWaiting/);
  const manager = read('Services/Seats/SeatManager.cs');
  assert.match(manager, /active.AgentBridge = Task.Run/);
  assert.match(manager, /RetireAgentBridge\(\)[\s\S]*?AgentChannel.Dispose\(\);[\s\S]*?AgentBridge.Wait\(TimeSpan.FromSeconds\(5\)\)/);
  const host = read('Services/Seats/SeatHost.cs');
  assert.match(host, /lock \(_frameGate\)\s*\{\s*newHandles = Interlocked.Exchange[\s\S]*?seq = _frameSeq;\s*frameIdx = _currentFrameIdx;\s*frameQpc = _currentFrameQpc;/);
  assert.match(host, /lock \(_frameGate\)\s*\{[\s\S]*?Interlocked.Exchange\(ref _pendingHandles, received\)\?\.Dispose\(\);\s*_currentFrameIdx = -1;\s*_frameSeq\+\+/);
});

test('initial and replacement texture announcements require a matching open acknowledgement', () => {
  const ack = read('Services/Seats/TextureTransferAck.cs');
  assert.match(ack, /ReadId\(json\) != Id \|\| !_opened.TrySetResult\(\)/);
  const host = read('Services/Seats/SeatHost.cs');
  assert.match(host, /OpenTextureRing\(dev1, handles, width, height\);[\s\S]*?handles.Dispose\(\);[\s\S]*?TextureTransferAck.Opened\(initialTransfer\)/);
  assert.match(host, /OpenTextureRing\(dev1, newHandles, width, height\);[\s\S]*?TextureTransferAck.Opened\(transferId\)/);
  assert.match(read('Services/Seats/SeatManager.cs'), /hostChannel.SendControlJson\(init\);\s*transfer.Acknowledge\(hostChannel.ReceiveHandshakeAsync/);
  assert.match(read('Services/Seats/SeatManager.Restart.cs'), /active.FinishTransfer\(transfer\);[\s\S]*?StartAgentBridge\(active, seat\)/);
});

test('agent retires capture and cursor workers before disposing shared graphics resources', () => {
  const agent = read('Services/Seats/SeatAgent.cs');
  assert.match(agent, /handleOwners\[i\] = new SafeFileHandle\(h, ownsHandle: true\)/);
  assert.match(agent, /finally\s*\{\s*\/\/ Closing the channel[\s\S]*?channel.Dispose\(\)[\s\S]*?captureThread!\.Join\(\)[\s\S]*?cursorThread!\.Join\(\)[\s\S]*?handleOwners\[i\]\?\.Dispose\(\)[\s\S]*?ctx\?\.Dispose\(\)/);
  assert.match(agent, /private static void CaptureLoop[\s\S]*?dupl = again;[\s\S]*?finally \{ dupl.Dispose\(\); \}/);
});


test('seat texture broker stages and checks all adapter identities before restricted publication', () => {
  const broker = read('Services/Seats/HandleBroker.cs');
  assert.match(broker, /TextureAccess = 0x80000001/);
  assert.match(broker, /StageHandle\(source, new IntPtr\(handles\[i\]\), self, out var local, TextureAccess, false, 0\)[\s\S]*?GetSharedResourceAdapterLuid\(local.DangerousGetHandle\(\)\)[\s\S]*?MatchesAdapter\(luidLow, luidHigh, adapter.LowPart, adapter.HighPart\)[\s\S]*?PublishHandle\(self, staged\[completed\]!, target, out var duplicate, TextureAccess, false, 0\)/);
  assert.match(broker, /finally[\s\S]*?foreach \(var local in staged\) local\?\.Dispose\(\)/);
  assert.doesNotMatch(broker, /SameAccess|DUPLICATE_SAME_ACCESS/);
  const host = read('Services/Seats/SeatHost.cs');
  assert.match(host, /MatchesAdapter\(luidLow, luidHigh, l.LowPart, l.HighPart\)/);
  assert.doesNotMatch(host, /EnumAdapters1\(0, out adapter\)/);
  const restart = read('Services/Seats/SeatManager.Restart.cs');
  assert.match(restart, /MatchesAdapter\(active.LuidLow, active.LuidHigh, agent.LuidLow, agent.LuidHigh\)[\s\S]*?StageRing/);
});


test('ambiguous texture delivery quarantines the exact retained presenter rather than closing reused handles', () => {
  const broker = read('Services/Seats/HandleBroker.cs');
  assert.match(broker, /state.Users == 0 && WaitForSingleObject\(state.Process, 0\) == 0/);
  assert.match(broker, /destination.Permit.Wait\(cancellationToken\)[\s\S]*?destination.Quarantined/);
  assert.match(broker, /if \(_handles is not null && !_published\)[\s\S]*?RollBackUnpublished[\s\S]*?else if \(_published && !_acknowledged\)\s*\{\s*destination.Quarantined = true/);
  const manager = read('Services/Seats/SeatManager.cs');
  assert.match(manager, /BeginTextureDelivery\(hostProcess, hostTimeoutCts.Token\)[\s\S]*?delivery.MarkPublished\(\);\s*hostChannel.SendControlJson\(init\);[\s\S]*?transfer.Acknowledge[\s\S]*?delivery.MarkAcknowledged\(\)/);
  const restart = read('Services/Seats/SeatManager.Restart.cs');
  assert.match(restart, /delivery.MarkPublished\(\);\s*active.HostChannel.SendControlJson\(announcement\);\s*active.FinishTransfer\(transfer\);\s*delivery.MarkAcknowledged\(\)/);
});


test('presenter retires old media state before waiting and reattachment, and never reuses unsupported cursor pixels', () => {
  const host = read('Services/Seats/SeatHost.cs');
  assert.match(host, /"waiting"[\s\S]*?RetireAgentMedia\(\);\s*var bytes = Mosaic.WaitingImage.Render/);
  assert.match(host, /var received = ReceivedTextureRing.Parse\(reHandles\);[\s\S]*?RetireAgentMedia\(\);[\s\S]*?catch \{ received.Dispose\(\); throw; \}/);
  assert.match(host, /private void RetireAgentMedia\(\)[\s\S]*?_curVisible = false[\s\S]*?ResetShape\(\)[\s\S]*?RetireAudio\(\)/);
  assert.match(host, /private void RetireAudio\(\)[\s\S]*?_audioBuffer\?\.Retire\(\)[\s\S]*?_audioBuffer = null[\s\S]*?output.Stop\(\)[\s\S]*?output.Dispose\(\)/);
  assert.match(host, /type is not \(1 or 2\)[\s\S]*?ResetShape\(\);\s*return;/);
  assert.match(read('Services/Seats/SeatAudio.cs'), /internal void Retire\(\)[\s\S]*?_retired = true;\s*_buf.ClearBuffer\(\)[\s\S]*?if \(_retired\) return;/);
});


test('presenter prepares graphics and the single raw input receiver before acknowledging and publishing routes', () => {
  const host = read('Services/Seats/SeatHost.cs');
  assert.match(host, /OpenTextureRing\(dev1, handles, width, height\);[\s\S]*?_lastFrame = _dev!\.CreateTexture2D[\s\S]*?InitAudio\(\);[\s\S]*?using \(SeatInputRouter.Prepare\(\)\)[\s\S]*?TextureTransferAck.Opened\(initialTransfer\)[\s\S]*?SeatInputRouter.Register/);
  const router = read('Services/Seats/SeatInput.cs');
  assert.match(router, /TaskCompletionSource\(TaskCreationOptions.RunContinuationsAsynchronously\)/);
  assert.match(router, /startup.WaitAsync\(TimeSpan.FromSeconds\(5\)\)/);
  assert.match(router, /if \(_retiring\) throw new InvalidOperationException/);
  assert.match(router, /RegisterRawInputDevices[\s\S]*?throw new Win32Exception[\s\S]*?ready.TrySetResult\(\)/);
  assert.match(router, /StopIfIdle\(\)[\s\S]*?_retiring = true;[\s\S]*?PostThreadMessage/);
  assert.match(router, /lost = _routes.Values.ToArray\(\);[\s\S]*?foreach \(var route in lost\)[\s\S]*?route.Channel.Dispose\(\)/);
});


test('native driver and provider diagnostics do not open shared log files',()=>{
  for (const path of ['Native/RemoteIdd/Driver.cpp','Native/RemoteIdd/Provider/RdsProvider.cpp']) {
    const source=read(path);
    const log=source.slice(source.indexOf('void Log('),source.indexOf('}',source.indexOf('void Log('))+1);
    assert.match(log,/OutputDebugStringW\(buf\)/);
    assert.doesNotMatch(log,/CreateFileW|WriteFile|ExpandEnvironmentStringsW/);
  }
});
