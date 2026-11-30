const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { readHistoricalLocalization } = require('./historical-localization.cjs');

function repository(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'osms-locale-history-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const git = (...args) => execFileSync('git', ['-C', root, ...args], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  git('init', '-q');
  git('config', 'user.name', 'Localization fixture');
  git('config', 'user.email', 'fixture@example.invalid');
  const file = path.join(root, 'Core/wwwroot/i18n.js');
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const commit = content => {
    fs.writeFileSync(file, content);
    git('add', '.');
    git('commit', '-qm', 'fixture');
    return git('rev-parse', 'HEAD');
  };
  return { root, git, file, commit };
}

test('historical localization reads the specified committed revision in a separate checkout', t => {
  const upstream = repository(t);
  const original = 'const MESSAGES = { en: { fixture: "original" } };\n';
  const revision = upstream.commit(original);
  upstream.commit('const MESSAGES = {};\n');
  fs.writeFileSync(upstream.file, 'uncommitted translation');
  const reconstructed = repository(t);
  reconstructed.commit('different imported translation');
  assert.equal(readHistoricalLocalization(upstream.root, revision), original);
  assert.throws(() => readHistoricalLocalization(reconstructed.root, revision), /Historical localization source unavailable/);
});

test('historical localization rejects unavailable pinned objects without falling back to HEAD', t => {
  const local = repository(t);
  local.commit('current translation');
  assert.throws(() => readHistoricalLocalization(local.root), error => {
    assert.match(error.message, /79a032e5d00efb37bb53a71991408acbd94c3a11:Core\/wwwroot\/i18n\.js/);
    assert.match(error.message, /I18N_HISTORY_ROOT/);
    assert.ok(error.cause);
    return true;
  });
});

test('historical localization does not accept a local replacement commit as the original', t => {
  const local = repository(t);
  const revision = local.commit('original translation\n');
  const replacement = local.commit('replacement translation\n');
  local.git('replace', revision, replacement);
  assert.equal(readHistoricalLocalization(local.root, revision), 'original translation\n');
});
