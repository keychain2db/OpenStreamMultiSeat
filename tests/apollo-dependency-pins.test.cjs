const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFileSync, spawnSync } = require('node:child_process');
const { inspectApolloDependencyPins } = require('./verify-apollo-dependency-pins.cjs');

function fixture(t, declared, linked) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'osms-apollo-pins-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const git = (...args) => execFileSync('git', ['-C', root, ...args], {
    encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'],
  }).trim();
  git('init', '-q');
  git('config', 'user.name', 'Fixture');
  git('config', 'user.email', 'fixture@example.invalid');
  fs.writeFileSync(path.join(root, 'tracked.txt'), 'fixture');
  git('add', 'tracked.txt');
  git('commit', '-qm', 'Fixture root');
  const oid = git('rev-parse', 'HEAD');
  if (declared !== null) {
    fs.writeFileSync(path.join(root, '.gitmodules'), declared.map((name, i) =>
      `[submodule "fixture-${i}"]\n\tpath = ${name}\n\turl = https://example.invalid/fixture\n`).join(''));
    git('add', '.gitmodules');
  }
  for (const name of linked) git('update-index', '--add', '--cacheinfo', `160000,${oid},${name}`);
  git('commit', '-qm', 'Fixture metadata', '--allow-empty');
  return { root, oid };
}

test('committed top-level pins match all declarations without a dependency checkout', t => {
  const names = ['deps/one', 'deps/two with spaces'];
  const { root, oid } = fixture(t, names, names);
  const report = inspectApolloDependencyPins(root);
  assert.equal(report.declared, 2);
  assert.deepEqual(report.pins, names.map(name => [name, oid]));
  assert.deepEqual(report.errors, []);
});

test('reports missing and undeclared pins together', t => {
  const { root } = fixture(t, ['deps/one', 'deps/two'], ['deps/one', 'deps/extra']);
  const report = inspectApolloDependencyPins(root);
  assert.deepEqual(report.errors, [
    'Missing committed gitlink: "deps/two"', 'Undeclared committed gitlink: "deps/extra"',
  ]);
});

test('archive-style declaration-only metadata fails the CLI preflight', t => {
  const { root } = fixture(t, ['deps/one', 'deps/two'], []);
  const script = path.join(__dirname, 'verify-apollo-dependency-pins.cjs');
  const result = spawnSync(process.execPath, [script, root], { encoding: 'utf8' });
  assert.equal(result.status, 1);
  assert.match(result.stdout, /2 declarations, 0 gitlinks/);
  assert.match(result.stderr, /Missing committed gitlink: "deps\/one"/);
  assert.match(result.stderr, /Missing committed gitlink: "deps\/two"/);
});

test('rejects duplicate declarations and ignores uncommitted declaration edits', t => {
  const { root } = fixture(t, ['deps/one', 'deps/one'], ['deps/one']);
  const committed = inspectApolloDependencyPins(root);
  assert.match(committed.errors[0], /duplicate submodule declaration/);
  fs.writeFileSync(path.join(root, '.gitmodules'), '');
  assert.deepEqual(inspectApolloDependencyPins(root), committed);
});

test('requires a checkout root and committed declarations', t => {
  const { root } = fixture(t, null, []);
  assert.throws(() => inspectApolloDependencyPins(root), /Cannot read committed/);
  const nested = path.join(root, 'nested');
  fs.mkdirSync(nested);
  assert.throws(() => inspectApolloDependencyPins(nested), /Git checkout root/);
});

function checkout(root, name, oid) {
  const target = path.join(root, name);
  const git = (...args) => execFileSync('git', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  git('clone', '-q', '--no-recurse-submodules', root, target);
  git('-C', target, 'checkout', '-q', '--detach', oid);
  return target;
}

function checkCheckoutCli(root) {
  return spawnSync(process.execPath, [path.join(__dirname, 'verify-apollo-dependency-pins.cjs'), root, '--check-checkouts'], { encoding: 'utf8' });
}

test('optional checkout qualification accepts a clean independent checkout at its pin', t => {
  const { root, oid } = fixture(t, ['deps/one with spaces'], ['deps/one with spaces']);
  const target = checkout(root, 'deps/one with spaces', oid);
  execFileSync('git', ['-C', root, 'submodule', 'absorbgitdirs'], { stdio: 'pipe' });
  assert.ok(fs.statSync(path.join(target, '.git')).isFile());
  const result = checkCheckoutCli(root);
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /Top-level dependency checkouts match committed pins/);
  assert.match(result.stdout, /recursive pins\/checkouts not verified/);
});

test('optional checkout qualification rejects missing and uninitialized directories', t => {
  const { root } = fixture(t, ['deps/one', 'deps/two'], ['deps/one', 'deps/two']);
  // Git may create empty directories for gitlinks; explicitly establish the two cases.
  fs.rmSync(path.join(root, 'deps/one'), { recursive: true, force: true });
  fs.mkdirSync(path.join(root, 'deps/two'), { recursive: true });
  const result = checkCheckoutCli(root);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Missing or redirected dependency checkout: "deps\/one"/);
  assert.match(result.stderr, /Not an independent dependency checkout: "deps\/two"/);
  assert.equal(inspectApolloDependencyPins(root).errors.length, 0);
});

test('optional checkout qualification rejects revision drift and local changes', t => {
  const { root, oid } = fixture(t, ['deps/one', 'deps/two'], ['deps/one', 'deps/two']);
  checkout(root, 'deps/one', inspectApolloDependencyPins(root).head);
  const target = checkout(root, 'deps/two', oid);
  fs.writeFileSync(path.join(target, 'tracked.txt'), 'changed');
  assert.equal(inspectApolloDependencyPins(root).errors.length, 0);
  assert.match(checkCheckoutCli(root).stderr, /Dependency checkout has local changes: "deps\/two"/);
  execFileSync('git', ['-C', target, 'restore', 'tracked.txt']);
  fs.writeFileSync(path.join(target, 'local.txt'), 'local');
  const result = checkCheckoutCli(root);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Dependency checkout revision mismatch: "deps\/one"/);
  assert.match(result.stderr, /Dependency checkout has local changes: "deps\/two"/);
});

function gitAt(root, ...args) {
  return execFileSync('git', ['-C', root, ...args], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
}

function pin(root, name, oid) {
  gitAt(root, 'update-index', '--add', '--cacheinfo', `160000,${oid},${name}`);
  gitAt(root, 'commit', '-qm', 'Pin dependency');
}

function cloneAt(source, target, oid) {
  execFileSync('git', ['clone', '-q', '--no-recurse-submodules', source, target], { stdio: 'pipe' });
  gitAt(target, 'checkout', '-q', '--detach', oid);
}

function nestedFixture(t, leafDeclarations = null) {
  const leaf = fixture(t, leafDeclarations, []);
  const leafHead = gitAt(leaf.root, 'rev-parse', 'HEAD');
  const middle = fixture(t, ['nested/leaf with spaces'], ['nested/leaf with spaces']);
  pin(middle.root, 'nested/leaf with spaces', leafHead);
  const middleHead = gitAt(middle.root, 'rev-parse', 'HEAD');
  const top = fixture(t, ['deps/middle'], ['deps/middle']);
  pin(top.root, 'deps/middle', middleHead);
  const middleTarget = path.join(top.root, 'deps/middle');
  cloneAt(middle.root, middleTarget, middleHead);
  const leafTarget = path.join(middleTarget, 'nested/leaf with spaces');
  return { root: top.root, leaf, leafHead, leafTarget };
}

function checkRecursiveCli(root) {
  return spawnSync(process.execPath, [path.join(__dirname, 'verify-apollo-dependency-pins.cjs'), root, '--check-recursive'], { encoding: 'utf8' });
}

test('recursive qualification accepts pinned local nested dependencies and ordinary leaf repositories', t => {
  for (const declarations of [null, []]) {
    const f = nestedFixture(t, declarations);
    cloneAt(f.leaf.root, f.leafTarget, f.leafHead);
    const result = checkRecursiveCli(f.root);
    assert.equal(result.status, 0, result.stderr);
    assert.match(result.stdout, /Recursive dependency checkouts match committed pins/);
    assert.match(result.stdout, /Upstream authenticity and full build inputs not verified/);
  }
});

test('recursive qualification detects missing, mismatched and modified nested checkouts', t => {
  const f = nestedFixture(t);
  fs.rmSync(f.leafTarget, { recursive: true, force: true });
  assert.equal(checkCheckoutCli(f.root).status, 0);
  let result = checkRecursiveCli(f.root);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Missing or redirected dependency checkout: "deps\/middle\/nested\/leaf with spaces"/);
  cloneAt(f.leaf.root, f.leafTarget, f.leaf.oid);
  result = checkRecursiveCli(f.root);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Dependency checkout revision mismatch: "deps\/middle\/nested\/leaf with spaces"/);
  gitAt(f.leafTarget, 'checkout', '-q', '--detach', f.leafHead);
  fs.writeFileSync(path.join(f.leafTarget, 'tracked.txt'), 'modified');
  result = checkRecursiveCli(f.root);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Dependency checkout has local changes: "deps\/middle\/nested\/leaf with spaces"/);
});

test('recursive qualification rejects inconsistent nested metadata', t => {
  const f = nestedFixture(t, ['missing-pin']);
  cloneAt(f.leaf.root, f.leafTarget, f.leafHead);
  assert.equal(checkCheckoutCli(f.root).status, 0);
  const result = checkRecursiveCli(f.root);
  assert.equal(result.status, 1);
  assert.match(result.stderr, /Dependency "deps\/middle\/nested\/leaf with spaces": Missing committed gitlink: "missing-pin"/);
});

test('committed dependency inventory remains stable with local replacement refs', t => {
  const { root } = fixture(t, ['deps/one'], ['deps/one']);
  const original = inspectApolloDependencyPins(root);
  gitAt(root, 'replace', original.head, gitAt(root, 'rev-parse', 'HEAD^'));
  assert.deepEqual(inspectApolloDependencyPins(root), original);
});

test('recursive dependency inventory uses original committed metadata with local replacement refs', t => {
  const f = nestedFixture(t);
  cloneAt(f.leaf.root, f.leafTarget, f.leafHead);
  gitAt(f.leafTarget, 'switch', '-qc', 'fixture-alternate');
  fs.writeFileSync(path.join(f.leafTarget, 'tracked.txt'), 'alternate fixture');
  gitAt(f.leafTarget, '-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '-qam', 'Alternate fixture');
  const alternate = gitAt(f.leafTarget, 'rev-parse', 'HEAD');
  gitAt(f.leafTarget, 'checkout', '-q', '--detach', f.leafHead);
  gitAt(f.leafTarget, 'replace', f.leafHead, alternate);
  const result = checkRecursiveCli(f.root);
  assert.equal(result.status, 0, result.stderr);
  // A replacement ref that changes committed contents must not redefine the pin.
  assert.match(result.stdout, /Recursive dependency checkouts match committed pins/);
});
