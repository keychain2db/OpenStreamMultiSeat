const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');

const root = path.resolve(__dirname, '..');
const setup = fs.readFileSync(path.join(root, 'Core/Installer/setup.iss'), 'utf8');
const run = setup.match(/^\[Run\]\r?\n([\s\S]*?)(?=^\[)/m)?.[1] ?? '';
const uninstallRun = setup.match(/^\[UninstallRun\]\r?\n([\s\S]*?)(?=^\[)/m)?.[1] ?? '';

test('ordinary setup does not install or remove experimental driver packages', () => {
  assert.doesNotMatch(run, /(?:remoteidd|osmspad)-pkg\\.*(?:install|uninstall)\.ps1/i);
  assert.doesNotMatch(uninstallRun, /(?:remoteidd|osmspad)-pkg\\.*(?:install|uninstall)\.ps1/i);
  assert.doesNotMatch(setup, /SkipTestSigningCheck/i);
  assert.match(run, /No se importan certificados de prueba ni se cambia RDP-Tcp/);
});

test('setup and uninstall fail closed when RemoteIdd removal is not verified', () => {
  assert.match(setup, /function HasRemoteIddInstallation\(\): Boolean;/);
  assert.match(setup, /function PrepareToInstall[\s\S]*?if HasRemoteIddInstallation\(\) then[\s\S]*?RemoteIddRemovalNotice\(\)/);
  assert.match(setup, /function InitializeUninstall\(\): Boolean;[\s\S]*?Result := False;[\s\S]*?if HasRemoteIddInstallation\(\) then/);
});