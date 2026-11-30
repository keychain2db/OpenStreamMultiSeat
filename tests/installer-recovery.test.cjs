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
  assert.match(setup, /if CurStep = ssInstall then InstallFilesStarted := True;[\s\S]*?if CurStep = ssPostInstall then InstallFinished := True;/);
  const recover = setup.slice(setup.indexOf('procedure DeinitializeSetup'), setup.indexOf('function NeedRestart'));
  assert.match(recover, /if InstallFilesStarted then\s+begin\s+Log\('OpenStreamMS files may have been replaced[\s\S]*?Exit;\s+end;/);
  assert.ok(recover.indexOf('if InstallFilesStarted then') < recover.indexOf("'start \"{#AppService}\"'"));
});
