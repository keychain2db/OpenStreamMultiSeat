// Check the staged Apollo payload as part of offline package qualification.
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');

function verifyApolloPackage(root) {
  const manifest = JSON.parse(fs.readFileSync(path.join(root, 'apollo-payload.json'), 'utf8'));
  assert.equal(manifest.upstreamCommit, 'adc5c5a0bd80831ce495434bb16aee2cd4175fb8');
  assert.equal(manifest.companionCommit, '4574fbea0770cb05f24b4c1ef9d08cdd2ec3cc1a', 'Apollo companion commit mismatch');
  assert.equal(manifest.companionTree, '7882380cee88384451cf5d115578a4411686d653', 'Apollo companion tree mismatch');
  assert.equal(manifest.integrationContract, 'remoteidd-v3-primary-admission-v2-display-binding-v3-freshness-v1-restricted-pairing');
  assert.ok(manifest.files && typeof manifest.files === 'object' && !Array.isArray(manifest.files),
    'Invalid Apollo payload file inventory');
  const declared = Object.keys(manifest.files);
  // Match the minimum staged/runtime payload requirements, including attribution.
  const folded = new Set(declared.map(file => file.toLowerCase()));
  assert.ok(folded.has('sunshine.exe') && folded.has('license') && folded.has('assets/apps.json') &&
    declared.some(file => file.startsWith('assets/web/')), 'Incomplete Apollo payload');
  assert.equal(folded.size, declared.length, 'Duplicate Apollo payload entry');

  // Compare the actual package tree before hashing any declared files.
  const actual = [];
  function visit(relative) {
    for (const entry of fs.readdirSync(path.join(root, relative), { withFileTypes: true })) {
      const file = relative ? `${relative}/${entry.name}` : entry.name;
      if (entry.isDirectory()) visit(file);
      else {
        assert.ok(entry.isFile(), `Non-regular Apollo payload entry: ${file}`);
        if (file !== 'apollo-payload.json') actual.push(file);
      }
    }
  }
  visit('');
  assert.deepEqual(actual.sort(), declared.sort(), 'Apollo payload inventory mismatch');
  for (const file of actual) {
    const expected = manifest.files[file];
    assert.ok(typeof expected === 'string' && /^[0-9a-f]{64}$/i.test(expected), `Invalid Apollo payload digest: ${file}`);
    const hash = crypto.createHash('sha256').update(fs.readFileSync(path.join(root, file))).digest('hex');
    assert.equal(hash, expected.toLowerCase(), file);
  }
}

module.exports = { verifyApolloPackage };
