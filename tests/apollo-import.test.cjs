const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { compareApolloImport, searchApolloImport } = require('./compare-apollo-import.cjs');

function fixture(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'osms-apollo-import-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const git = (...args) => execFileSync('git', ['-C', root, ...args], { encoding: 'utf8', stdio: 'pipe' }).trim();
  git('init', '-q', '--object-format=sha1');
  git('config', 'user.name', 'Fixture');
  git('config', 'user.email', 'fixture@example.invalid');
  for (const name of ['file with spaces', 'removed.txt', 'mode.txt']) fs.writeFileSync(path.join(root, name), 'original');
  git('add', '.');
  git('commit', '-qm', 'Archive import');
  const original = git('rev-parse', 'HEAD');
  return { root, git, original, compare: candidate => compareApolloImport(root, original, root, candidate) };
}

test('matches committed file inventory and reports candidate pins without inferring unique identity', t => {
  const f = fixture(t);
  f.git('update-index', '--add', '--cacheinfo', `160000,${f.original},deps/fixture`);
  f.git('commit', '-qm', 'Candidate one');
  const first = f.git('rev-parse', 'HEAD');
  f.git('update-index', '--add', '--cacheinfo', `160000,${first},deps/fixture`);
  f.git('commit', '-qm', 'Candidate two');
  const second = f.git('rev-parse', 'HEAD');
  const candidateRoot = path.join(f.root, 'candidate-checkout');
  f.git('clone', '-q', '--no-recurse-submodules', f.root, candidateRoot);
  fs.writeFileSync(path.join(candidateRoot, 'file with spaces'), 'uncommitted');
  for (const [candidate, pin] of [[first, f.original], [second, first]]) {
    const result = compareApolloImport(f.root, f.original, candidateRoot, candidate);
    assert.equal(result.fileTreeMatches, true);
    assert.equal(result.importedFiles, 3);
    assert.deepEqual(result.candidateGitlinks, [{ path: 'deps/fixture', oid: pin }]);
  }
});

test('distinguishes missing, extra, changed and mode-only committed entries', t => {
  const f = fixture(t);
  f.git('update-index', '--chmod=+x', 'mode.txt');
  f.git('commit', '-qm', 'Mode only');
  const modeOnly = f.compare(f.git('rev-parse', 'HEAD'));
  assert.equal(modeOnly.blobInventoryMatches, true);
  assert.equal(modeOnly.fileTreeMatches, false);
  assert.deepEqual(modeOnly.modes, ['mode.txt']);
  f.git('rm', '-q', 'removed.txt');
  fs.writeFileSync(path.join(f.root, 'file with spaces'), 'changed');
  fs.writeFileSync(path.join(f.root, 'extra.txt'), 'extra');
  f.git('add', 'file with spaces', 'extra.txt');
  f.git('commit', '-qm', 'Content differences');
  const result = f.compare(f.git('rev-parse', 'HEAD'));
  assert.equal(result.fileTreeMatches, false);
  assert.equal(result.blobInventoryMatches, false);
  assert.deepEqual(result.missing, ['removed.txt']);
  assert.deepEqual(result.extra, ['extra.txt']);
  assert.deepEqual(result.changed, ['file with spaces']);
  assert.deepEqual(result.modes, ['mode.txt']);
});

test('uses exact commit objects despite replacements and rejects missing or abbreviated revisions', t => {
  const f = fixture(t);
  fs.writeFileSync(path.join(f.root, 'file with spaces'), 'changed');
  f.git('add', 'file with spaces');
  f.git('commit', '-qm', 'Changed');
  const candidate = f.git('rev-parse', 'HEAD');
  f.git('replace', candidate, f.original);
  assert.deepEqual(f.compare(candidate).changed, ['file with spaces']);
  assert.throws(() => f.compare('a'.repeat(40)));
  assert.throws(() => f.compare(candidate.slice(0, 7)), /full SHA-1/);
});


test('search reports every exact match, including identical files with different pins', t => {
  const f = fixture(t);
  f.git('update-index', '--add', '--cacheinfo', `160000,${f.original},deps/fixture`);
  f.git('commit', '-qm', 'First candidate');
  const first = f.git('rev-parse', 'HEAD');
  f.git('update-index', '--add', '--cacheinfo', `160000,${first},deps/fixture`);
  f.git('commit', '-qm', 'Second candidate');
  const second = f.git('rev-parse', 'HEAD');
  f.git('commit', '--allow-empty', '-qm', 'Same tree, distinct commit');
  const third = f.git('rev-parse', 'HEAD');
  fs.writeFileSync(path.join(f.root, 'mode.txt'), 'different');
  f.git('commit', '-qam', 'Nonmatch');
  const tip = f.git('rev-parse', 'HEAD');
  const candidateRoot = path.join(f.root, 'candidate-history');
  f.git('clone', '-q', '--no-recurse-submodules', f.root, candidateRoot);
  fs.writeFileSync(path.join(candidateRoot, 'mode.txt'), 'uncommitted');
  const report = searchApolloImport(f.root, f.original, candidateRoot, tip, 10);
  assert.equal(report.complete, true);
  assert.equal(report.examinedCommits, 5);
  assert.equal(report.examinedTrees, 4);
  assert.deepEqual(report.matches.map(m => m.revision), [third, second, first, f.original]);
  assert.deepEqual(report.matches.map(m => m.candidateGitlinks), [
    [{ path: 'deps/fixture', oid: first }], [{ path: 'deps/fixture', oid: first }],
    [{ path: 'deps/fixture', oid: f.original }], [],
  ]);
});

test('search distinguishes a bounded partial scan from an exhausted history', t => {
  const f = fixture(t);
  fs.writeFileSync(path.join(f.root, 'mode.txt'), 'different');
  f.git('commit', '-qam', 'Nonmatch');
  const tip = f.git('rev-parse', 'HEAD');
  const partial = searchApolloImport(f.root, f.original, f.root, tip, 1);
  assert.equal(partial.truncated, true);
  assert.equal(partial.complete, false);
  assert.equal(partial.examinedCommits, 1);
  assert.deepEqual(partial.matches, []);
  const full = searchApolloImport(f.root, f.original, f.root, tip, 2);
  assert.equal(full.truncated, false);
  assert.equal(full.complete, true);
  assert.deepEqual(full.matches.map(m => m.revision), [f.original]);
  for (const limit of [0, -1, 1.5, 1001, '2']) {
    assert.throws(() => searchApolloImport(f.root, f.original, f.root, tip, limit), /limit/);
  }
  assert.throws(() => searchApolloImport(f.root, f.original, f.root, tip.slice(0, 7), 2), /full SHA-1/);
});

test('search reports shallow history as incomplete even when its visible ancestry matches', t => {
  const f = fixture(t);
  f.git('commit', '--allow-empty', '-qm', 'Tip');
  const tip = f.git('rev-parse', 'HEAD');
  const shallow = path.join(f.root, 'shallow-history');
  f.git('clone', '-q', '--depth=1', '--no-local', f.root, shallow);
  const report = searchApolloImport(f.root, f.original, shallow, tip, 10);
  assert.equal(report.shallow, true);
  assert.equal(report.truncated, false);
  assert.equal(report.complete, false);
  assert.deepEqual(report.matches.map(m => m.revision), [tip]);
});

test('search retains executable-mode-only candidates separately from exact matches', t => {
  const f = fixture(t);
  f.git('update-index', '--chmod=+x', 'mode.txt');
  f.git('update-index', '--add', '--cacheinfo', `160000,${f.original},deps/fixture`);
  f.git('commit', '-qm', 'Executable mode candidate');
  const executable = f.git('rev-parse', 'HEAD');
  f.git('commit', '--allow-empty', '-qm', 'Same executable tree');
  const repeated = f.git('rev-parse', 'HEAD');
  const blob = f.git('rev-parse', 'HEAD:mode.txt');
  f.git('update-index', '--cacheinfo', `120000,${blob},mode.txt`);
  f.git('commit', '-qm', 'Different file type');
  const tip = f.git('rev-parse', 'HEAD');
  const report = searchApolloImport(f.root, f.original, f.root, tip, 10);
  assert.deepEqual(report.matches.map(m => m.revision), [f.original]);
  assert.deepEqual(report.executableModeMatches, [repeated, executable].map(revision => ({
    revision, modes: ['mode.txt'], candidateGitlinks: [{ path: 'deps/fixture', oid: f.original }],
  })));
  const partial = searchApolloImport(f.root, f.original, f.root, tip, 2);
  assert.equal(partial.complete, false);
  assert.deepEqual(partial.matches, []);
  assert.deepEqual(partial.executableModeMatches.map(m => m.revision), [repeated]);
});
