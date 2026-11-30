const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const crypto = require('node:crypto');
const assert = require('node:assert/strict');
const { test } = require('node:test');
const { writeInstallerFileInventory } = require('./installer-file-inventory.cjs');

function withPayload(run) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'openstreamms-inventory-'));
  const write = (relative, contents) => {
    const filename = path.join(root, relative);
    fs.mkdirSync(path.dirname(filename), { recursive: true });
    fs.writeFileSync(filename, contents);
    return filename;
  };
  write('OpenStreamMS.exe', 'application');
  write('OpenStreamMS.dll', 'managed application');
  try { run(root, write); }
  finally { fs.rmSync(root, { recursive: true, force: true }); }
}

test('writes a stable SHA-256 inventory and omits mutable configuration', () => withPayload((root, write) => {
  write('service.config.json', '{"secret":"must remain mutable"}');
  write('steam/osms-steamhook.dll', 'hook');
  write('drivers/controller.exe', 'driver');

  writeInstallerFileInventory(root);

  const inventory = JSON.parse(fs.readFileSync(path.join(root, 'installer-files.json'), 'utf8'));
  assert.equal(inventory.schemaVersion, 1);
  assert.deepEqual(inventory.files.map(entry => entry.path), [
    'OpenStreamMS.dll', 'OpenStreamMS.exe', 'drivers/controller.exe', 'steam/osms-steamhook.dll',
  ]);
  for (const entry of inventory.files)
    assert.equal(entry.sha256, crypto.createHash('sha256').update(fs.readFileSync(path.join(root, entry.path))).digest('hex'));
}));

test('rejects stale inventories and incomplete application payloads', () => {
  withPayload(root => {
    fs.writeFileSync(path.join(root, 'installer-files.json'), 'stale');
    assert.throws(() => writeInstallerFileInventory(root), /stale installer inventory/);
  });
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'openstreamms-inventory-incomplete-'));
  try {
    fs.writeFileSync(path.join(root, 'OpenStreamMS.exe'), 'application');
    assert.throws(() => writeInstallerFileInventory(root), /missing OpenStreamMS\.dll/i);
  } finally { fs.rmSync(root, { recursive: true, force: true }); }
});

test('rejects non-regular package entries', t => withPayload((root, write) => {
  const target = write('target.bin', 'target');
  try { fs.symlinkSync(target, path.join(root, 'linked.bin'), 'file'); }
  catch (error) {
    if (['EPERM', 'EACCES', 'ENOTSUP'].includes(error.code)) return t.skip('Host does not permit creating a symlink');
    throw error;
  }
  assert.throws(() => writeInstallerFileInventory(root), /Unexpected installer file type/);
}));
