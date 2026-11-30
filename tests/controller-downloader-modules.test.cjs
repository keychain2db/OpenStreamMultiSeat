const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');

const script = fs.readFileSync(path.join(__dirname, '..', 'Core', 'Installer', 'download-drivers.ps1'), 'utf8');

test('controller downloader loads the host hash and Authenticode modules before verification', () => {
  const utility = script.indexOf("Microsoft.PowerShell.Utility.psd1') -Force");
  const security = script.indexOf("Microsoft.PowerShell.Security.psd1') -Force");
  const hash = script.indexOf('Get-FileHash');
  const signature = script.indexOf('Get-AuthenticodeSignature');
  assert.ok(utility >= 0 && utility < hash, 'hash module is loaded before the hash cmdlet');
  assert.ok(security >= 0 && security < signature, 'security module is loaded before signature verification');
});