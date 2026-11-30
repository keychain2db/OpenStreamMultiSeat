const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const crypto = require('node:crypto');
const { verifyApolloPackage } = require('./verify-apollo-package.cjs');

function fixture(t, omit = []) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'osms-package-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const files = {};
  for (const name of ['sunshine.exe', 'LICENSE', 'assets/apps.json', 'assets/web/index.html']) {
    if (omit.includes(name)) continue;
    const file = path.join(root, name);
    fs.mkdirSync(path.dirname(file), { recursive: true });
    const content = 'inert fixture: ' + name;
    fs.writeFileSync(file, content);
    files[name] = crypto.createHash('sha256').update(content).digest('hex');
  }
  fs.writeFileSync(path.join(root, 'apollo-payload.json'), JSON.stringify({
    upstreamCommit: 'adc5c5a0bd80831ce495434bb16aee2cd4175fb8',
    companionCommit: 'd7dc576b77acfecd18c12558c29b111a30fc8918',
    companionTree: '6a907857dba9da8857bb9ab3a3540043829c6ba3',
    integrationContract: 'remoteidd-v3-primary-admission-v2-display-binding-v3-freshness-v1-restricted-pairing', files,
  }));
  return root;
}

test('complete synthetic Apollo package passes offline checks', t => {
  assert.doesNotThrow(() => verifyApolloPackage(fixture(t)));
});

test('minimum payload inventory is required even when remaining files match', t => {
  for (const required of ['sunshine.exe', 'LICENSE', 'assets/apps.json', 'assets/web/index.html']) {
    assert.throws(() => verifyApolloPackage(fixture(t, [required])), /Incomplete Apollo payload/);
  }
});

test('extra obsolete asset fails package inventory verification', t => {
  const root = fixture(t);
  fs.writeFileSync(path.join(root, 'assets/web/obsolete.css'), 'inert stale fixture');
  assert.throws(() => verifyApolloPackage(root), /Apollo payload inventory mismatch/);
});

test('changed packaged bytes still fail checksum verification', t => {
  const root = fixture(t);
  fs.appendFileSync(path.join(root, 'assets/apps.json'), ' changed');
  assert.throws(() => verifyApolloPackage(root), /assets\/apps\.json/);
});
