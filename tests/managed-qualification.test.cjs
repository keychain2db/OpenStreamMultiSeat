const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFileSync, spawnSync } = require('node:child_process');
const { runManagedQualification } = require('./run-managed-qualification.cjs');

function fixture(t, outcomes, sdk = { status: 0 }) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'managed-evidence-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const output = path.join(root, 'evidence with spaces');
  const calls = [];
  const spawn = (exe, args, options) => {
    assert.equal(options.cwd, root);
    if (exe === 'git') return { status: 0, stdout: args[1] === '--show-toplevel' ? `${root}\n` : args[0] === 'rev-parse' ? 'fixture-revision\n' : '' };
    assert.equal(exe, 'dotnet');
    calls.push(args);
    assert.equal(options.stdio[1], options.stdio[2]);
    fs.writeSync(options.stdio[1], `${args[0]} fixture output\n`);
    if (args[0] === '--info') return sdk;
    const outcome = outcomes.shift();
    const dir = args[args.indexOf('--results-directory') + 1];
    if (outcome.report !== undefined) fs.writeFileSync(path.join(dir, 'managed.trx'), outcome.report);
    return outcome;
  };
  return { root, output, calls, spawn };
}

test('local managed evidence records independent runs, exact flags, logs and provenance', t => {
  const { root, output, calls, spawn } = fixture(t, [{ status: 0, report: 'false report' }, { status: 0, report: 'true report' }]);
  const result = runManagedQualification(root, output, spawn);
  assert.equal(result.complete, true);
  assert.equal(result.revision, 'fixture-revision');
  assert.equal(result.workingTreeDirty, false);
  assert.deepEqual(calls[0], ['--info']);
  for (const [index, qualification] of ['false', 'true'].entries()) {
    const args = calls[index + 1];
    assert.deepEqual(args, ['test', 'tests/OpenStreamMS.Tests/OpenStreamMS.Tests.csproj', '--configuration', 'Release',
      `-p:RemoteIddQualification=${qualification}`, '--artifacts-path', path.join(output, qualification, 'build'),
      '--logger', 'console;verbosity=normal',
      '--logger', 'trx;LogFileName=managed.trx', '--results-directory', path.join(output, qualification)]);
    assert.equal(fs.readFileSync(path.join(output, qualification, 'managed.trx'), 'utf8'), `${qualification} report`);
    assert.match(fs.readFileSync(path.join(output, qualification, 'console.log'), 'utf8'), /test fixture output/);
    assert.equal(result.configurations[index].commandSucceeded, true);
    assert.equal(result.configurations[index].reportPresent, true);
  }
  assert.deepEqual(JSON.parse(fs.readFileSync(path.join(output, 'summary.json'), 'utf8')), result);
});

test('failed first configuration does not prevent second; empty or missing evidence cannot pass', t => {
  for (const second of [{ status: 0 }, { status: 0, report: '' }]) {
    const { root, output, calls, spawn } = fixture(t, [{ status: 1, report: 'failure report' }, second]);
    const result = runManagedQualification(root, output, spawn);
    assert.equal(result.complete, false);
    assert.equal(calls.length, 3);
    assert.equal(result.configurations[0].exitCode, 1);
    assert.ok(result.configurations[0].reportBytes > 0);
    assert.equal(result.configurations[1].exitCode, 0);
    assert.equal(result.configurations[1].reportBytes, second.report === '' ? 0 : null);
    assert.deepEqual(result.configurations.map(c => c.commandSucceeded), [false, true]);
    assert.deepEqual(result.configurations.map(c => c.reportPresent), [true, false]);
  }
});

test('missing SDK leaves explicit unexecuted configurations and refuses reused output', t => {
  const { root, output, calls, spawn } = fixture(t, [], { status: null, error: new Error('fixture SDK missing') });
  const result = runManagedQualification(root, output, spawn);
  assert.equal(result.complete, false);
  assert.equal(calls.length, 1);
  assert.deepEqual(result.configurations.map(c => c.state), ['not-run', 'not-run']);
  assert.match(result.sdk.error, /fixture SDK missing/);
  assert.match(fs.readFileSync(path.join(output, 'dotnet-info.log'), 'utf8'), /fixture SDK missing/);
  const previous = fs.readFileSync(path.join(output, 'summary.json'), 'utf8');
  assert.throws(() => runManagedQualification(root, output, spawn), { code: 'EEXIST' });
  assert.equal(fs.readFileSync(path.join(output, 'summary.json'), 'utf8'), previous);
});

test('each managed configuration uses a distinct build output root even after a failed first command', t => {
  const { root, output, calls, spawn } = fixture(t, [{ status: 1 }, { status: 0, report: 'report' }]);
  const result = runManagedQualification(root, output, spawn);
  const buildRoots = calls.slice(1).map(args => {
    const index = args.indexOf('--artifacts-path');
    assert.ok(index >= 0, 'build output root must be explicit');
    return args[index + 1];
  });
  assert.deepEqual(buildRoots, ['false', 'true'].map(q => path.join(output, q, 'build')));
  assert.equal(new Set(buildRoots).size, 2);
  assert.equal(result.complete, false);
  assert.deepEqual(result.configurations.map(c => c.commandSucceeded), [false, true]);
});

function gitFixture(t, mutate) {
  const parent = fs.mkdtempSync(path.join(os.tmpdir(), 'managed-source-'));
  t.after(() => fs.rmSync(parent, { recursive: true, force: true }));
  const root = path.join(parent, 'source');
  const output = path.join(parent, 'results');
  fs.mkdirSync(root);
  const git = (...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8' }).trim();
  git('init', '-q');
  git('config', 'user.name', 'Qualification fixture');
  git('config', 'user.email', 'fixture@example.invalid');
  const file = path.join(root, 'fixture.txt');
  fs.writeFileSync(file, 'initial\n');
  git('add', 'fixture.txt');
  git('commit', '-qm', 'Initial fixture');
  const revision = git('rev-parse', 'HEAD');
  let runs = 0;
  const spawn = (exe, args, options) => {
    if (exe === 'git') return spawnSync(exe, args, options);
    assert.equal(exe, 'dotnet');
    if (args[0] === 'test') {
      const dir = args[args.indexOf('--results-directory') + 1];
      fs.writeFileSync(path.join(dir, 'managed.trx'), 'inert report');
      if (++runs === 1) mutate({ file, git });
    }
    return { status: 0 };
  };
  return { root, output, revision, spawn };
}

test('clean unchanged source is recorded at each managed configuration boundary', t => {
  const { root, output, revision, spawn } = gitFixture(t, () => {});
  const result = runManagedQualification(root, output, spawn);
  assert.equal(result.complete, true);
  assert.equal(result.sourceCheckpointsPassed, true);
  assert.deepEqual(result.sourceCheckpoints, ['initial', 'before-false', 'after-false', 'before-true', 'after-true']
    .map(stage => ({ stage, revision, workingTreeDirty: false })));
});

test('changed Git revision or dirty source invalidates qualification without discarding reports', t => {
  for (const commit of [false, true]) {
    const { root, output, revision, spawn } = gitFixture(t, ({ file, git }) => {
      fs.writeFileSync(file, 'changed\n');
      if (commit) git('commit', '-qam', 'Changed fixture');
    });
    const result = runManagedQualification(root, output, spawn);
    assert.equal(result.complete, false);
    assert.equal(result.sourceCheckpointsPassed, false);
    assert.equal(result.sourceCheckpoints[2].workingTreeDirty, !commit);
    assert.equal(result.sourceCheckpoints[2].revision === revision, !commit);
    assert.ok(result.configurations.every(c => c.commandSucceeded && c.reportPresent));
  }
});

test('missing Git provenance cannot qualify otherwise successful evidence', t => {
  const { root, output, spawn } = fixture(t, [{ status: 0, report: 'report' }, { status: 0, report: 'report' }]);
  const result = runManagedQualification(root, output, (exe, args, options) =>
    exe === 'git' ? { status: 1, stdout: '' } : spawn(exe, args, options));
  assert.equal(result.complete, false);
  assert.equal(result.sourceCheckpointsPassed, false);
  assert.ok(result.sourceCheckpoints.every(c => c.revision === null && c.workingTreeDirty === null));
  assert.ok(result.configurations.every(c => c.commandSucceeded && c.reportPresent));
});

test('an enclosing Git repository cannot establish source checkout provenance', t => {
  const { root, output, spawn } = gitFixture(t, () => {});
  const nested = path.join(root, 'nested-source');
  fs.mkdirSync(nested);
  fs.writeFileSync(path.join(nested, 'fixture.txt'), 'nested fixture\n');
  execFileSync('git', ['add', 'nested-source'], { cwd: root });
  execFileSync('git', ['commit', '-qm', 'Track nested fixture'], { cwd: root });
  const result = runManagedQualification(nested, output, spawn);
  assert.equal(result.complete, false);
  assert.equal(result.sourceCheckpointsPassed, false);
  assert.ok(result.sourceCheckpoints.every(c => c.revision === null && c.workingTreeDirty === null));
  assert.ok(result.configurations.every(c => c.commandSucceeded && c.reportPresent));
});

test('qualification detects untracked files even when Git status hides them by default', t => {
  const { root, output, spawn } = gitFixture(t, () => {
    fs.writeFileSync(path.join(root, 'untracked.txt'), 'fixture\n');
  });
  execFileSync('git', ['config', 'status.showUntrackedFiles', 'no'], { cwd: root });
  const result = runManagedQualification(root, output, spawn);
  assert.equal(result.sourceCheckpoints[0].workingTreeDirty, false);
  assert.equal(result.sourceCheckpoints[2].workingTreeDirty, true);
  assert.equal(result.complete, false);
});

test('qualification detects dirty submodules despite configured ignore settings', t => {
  const { root, output, spawn } = gitFixture(t, () => {
    fs.writeFileSync(path.join(root, 'dependency', 'fixture.txt'), 'changed\n');
  });
  const git = (cwd, ...args) => execFileSync('git', args, { cwd, encoding: 'utf8' }).trim();
  const child = path.join(root, 'dependency');
  fs.mkdirSync(child);
  git(child, 'init', '-q');
  git(child, 'config', 'user.name', 'Qualification fixture');
  git(child, 'config', 'user.email', 'fixture@example.invalid');
  fs.writeFileSync(path.join(child, 'fixture.txt'), 'initial\n');
  git(child, 'add', 'fixture.txt');
  git(child, 'commit', '-qm', 'Dependency fixture');
  fs.writeFileSync(path.join(root, '.gitmodules'), '[submodule "dependency"]\n\tpath = dependency\n\turl = ./dependency\n\tignore = all\n');
  git(root, 'add', '.gitmodules');
  git(root, 'update-index', '--add', '--cacheinfo', `160000,${git(child, 'rev-parse', 'HEAD')},dependency`);
  git(root, 'commit', '-qm', 'Track dependency fixture');
  const result = runManagedQualification(root, output, spawn);
  assert.equal(result.sourceCheckpoints[0].workingTreeDirty, false);
  assert.equal(result.sourceCheckpoints[2].workingTreeDirty, true);
  assert.equal(result.complete, false);
});
