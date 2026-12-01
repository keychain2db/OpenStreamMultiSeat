const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const assert = require('node:assert/strict');

const root = path.resolve(__dirname, '..');
const read = relative => fs.readFileSync(path.join(root, relative), 'utf8');

test('the installer builds and verifies its recovery helper before Inno Setup', () => {
  const build = read('Core/Installer/build-installer.bat');
  const helperBuild = build.indexOf('dotnet publish "%~dp0Recovery\\OpenStreamMS.Recovery.csproj"');
  const helperCheck = build.indexOf('OpenStreamMS.Recovery.exe');
  const compile = build.indexOf('%ISCC% %ISCC_ARGS% "%~dp0setup.iss"');
  assert.notEqual(helperBuild, -1);
  assert.notEqual(helperCheck, -1);
  assert.ok(helperBuild < compile);
  assert.ok(helperCheck < compile);
  assert.match(read('Core/Installer/setup.iss'), /Source: "Recovery\\bin\\installer\\OpenStreamMS\.Recovery\.exe"; Flags: dontcopy/);
});

test('the installer does not restart the service after file replacement has begun', () => {
  const setup = read('Core/Installer/setup.iss');
  assert.doesNotMatch(setup, /StopAppProcesses\(ExpandConstant\('\{app\}'\)\);/);
  assert.match(setup, /if CurStep = ssInstall then InstallFilesStarted := True;[\s\S]*?if CurStep = ssPostInstall then\s+begin\s+InstallFinished := True;/);
  const recover = setup.slice(setup.indexOf('procedure DeinitializeSetup'), setup.indexOf('function NeedRestart'));
  assert.match(recover, /if InstallFilesStarted then\s+begin\s+if not RecoverInstallerUpgrade then[\s\S]*?Exit;\s+end;/);
  assert.ok(recover.indexOf('if InstallFilesStarted then') < recover.indexOf("'start \"{#AppService}\"'"));
});

test('snapshots precede replacement, verifies the installed payload and rolls back failures', () => {
  const setup = read('Core/Installer/setup.iss');
  assert.match(setup, /Source: "publish\\installer-files\.json"; DestName: "OpenStreamMS\.UpgradeInventory\.json"; Flags: dontcopy/);
  const prepare = setup.slice(setup.indexOf('function PrepareToInstall'), setup.indexOf('procedure CurStepChanged'));
  assert.ok(prepare.indexOf("RunInstallerRecovery('recover-installer-upgrade')") < prepare.indexOf("RunInstallerRecovery('save-installer-upgrade')"));
  assert.match(prepare, /if FileExists\(ExpandConstant\('\{app\}\\OpenStreamMS\.exe'\)\)[\s\S]*?UpgradeSnapshotSaved := True;/);
  const postInstall = setup.slice(setup.indexOf('procedure CurStepChanged'), setup.indexOf('function GetCustomSetupExitCode'));
  assert.match(postInstall, /CurStep = ssPostInstall[\s\S]*?if not RunInstallerRecovery\('verify'\)[\s\S]*?if UpgradeSnapshotSaved[\s\S]*?RecoverInstallerUpgrade/);
  assert.match(postInstall, /CurStep = ssDone[\s\S]*?RunInstallerRecovery\('discard-installer-upgrade'\)/);
  assert.match(setup, /function ShouldRunOpenStreamMS\(\): Boolean;[\s\S]*?Result := not RecoveryFailed;/);
  assert.equal((setup.match(/Check: ShouldRunOpenStreamMS;/g) || []).length, 3);
  assert.match(read('Core/Installer/messages/en.json'), /"RecoverySetupFailed": "OpenStreamMS upgrade recovery could not be completed/);
});

test('rollback refuses changes to the original uninstaller or uninstall registration', () => {
  const recovery = read('Core/Installer/Recovery/Program.cs');
  const recover = recovery.slice(recovery.indexOf('case ["recover-installer-upgrade"'), recovery.indexOf('case ["discard-installer-upgrade"'));
  assert.ok(recover.indexOf('RequireUnchangedUninstallerFiles') < recover.indexOf('InstalledPayload.Restore'));
  assert.ok(recover.indexOf('VerifyUpgradePayload') < recover.indexOf('RequireUnchangedUninstallerFiles'));
  assert.ok(recover.indexOf('RetireUpgradeSnapshot') > recover.indexOf('InstalledPayload.Restore'));
  assert.match(recover, /RequireUnchangedUninstallerFiles\(source, target, ReadUninstallRegistration\(\)\)/);
  assert.match(recovery, /string uninstallRegistration = ReadUninstallRegistration\(\);\s+if \(File\.Exists\(Path\.Combine\(root, "installer-files\.json"\)\)\)\s+InstalledPayload\.Snapshot\(root, pendingSnapshot, inventory, uninstallRegistration\);\s+else\s+InstalledPayload\.SnapshotLegacy\(root, pendingSnapshot, inventory, uninstallRegistration\);/);
  assert.match(read('tests/OpenStreamMS.Tests/InstalledPayloadTests.cs'), /UpgradeRollbackRequiresUnchangedUninstallerFilesAndRegistration/);
});
