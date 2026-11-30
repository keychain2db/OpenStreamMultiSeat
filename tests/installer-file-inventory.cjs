const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const assert = require('node:assert/strict');

const inventoryName = 'installer-files.json';

function writeInstallerFileInventory(root) {
  assert.ok(fs.lstatSync(root).isDirectory(), 'Installer staging must be a directory');
  const entries = [];
  const names = new Set();

  function visit(directory, prefix) {
    for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
      const relative = prefix + entry.name;
      const folded = relative.toLowerCase();
      assert.ok(!names.has(folded), 'Duplicate Windows installer path: ' + relative);
      names.add(folded);
      const filename = path.join(directory, entry.name);
      if (entry.isDirectory()) {
        visit(filename, relative + '/');
        continue;
      }

      assert.ok(entry.isFile(), 'Unexpected installer file type: ' + relative);
      // Setup preserves the existing configuration instead of replacing it on upgrade.
      if (folded === 'service.config.json') continue;
      assert.notEqual(folded, inventoryName, 'A stale installer inventory already exists');
      entries.push({
        path: relative,
        sha256: crypto.createHash('sha256').update(fs.readFileSync(filename)).digest('hex'),
      });
    }
  }

  visit(root, '');
  const included = new Set(entries.map(entry => entry.path.toLowerCase()));
  for (const required of ['openstreamms.exe', 'openstreamms.dll'])
    assert.ok(included.has(required), 'Installer payload is missing ' + required);

  entries.sort((left, right) => left.path < right.path ? -1 : left.path > right.path ? 1 : 0);
  fs.writeFileSync(path.join(root, inventoryName),
    JSON.stringify({ schemaVersion: 1, files: entries }, null, 2) + '\n', { flag: 'wx' });
}

module.exports = { writeInstallerFileInventory };

if (require.main === module) {
  const root = process.argv[2];
  if (!root || process.argv.length !== 3) {
    console.error('Usage: node installer-file-inventory.cjs <installer staging directory>');
    process.exitCode = 2;
  } else {
    try { writeInstallerFileInventory(path.resolve(root)); }
    catch (error) {
      console.error(error.message);
      process.exitCode = 1;
    }
  }
}
