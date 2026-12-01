// Local managed-test evidence collection; never installs or starts the product.
const fs = require('node:fs');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

function runManagedQualification(root, output, spawn = spawnSync) {
  root = path.resolve(root);
  output = path.resolve(output);
  // Refuse to reuse evidence from a previous invocation, including empty dirs.
  fs.mkdirSync(output);
  const git = (...args) => spawn('git', args, { cwd: root, encoding: 'utf8', windowsHide: true });
  const checkpoint = stage => {
    const top = git('rev-parse', '--show-toplevel');
    const unavailable = { stage, revision: null, workingTreeDirty: null };
    if (top.status !== 0 || !top.stdout.trim()) return unavailable;
    try {
      if (path.relative(fs.realpathSync(root), fs.realpathSync(top.stdout.trim())) !== '') return unavailable;
    } catch {
      return unavailable;
    }
    const revision = git('rev-parse', 'HEAD');
    const status = git('status', '--porcelain=v1', '--untracked-files=all', '--ignore-submodules=none');
    return {
      stage,
      revision: revision.status === 0 ? revision.stdout.trim() : null,
      workingTreeDirty: status.status === 0 ? Boolean(status.stdout.trim()) : null,
    };
  };
  const initial = checkpoint('initial');
  const summary = {
    schemaVersion: 2,
    platform: process.platform,
    architecture: process.arch,
    revision: initial.revision,
    workingTreeDirty: initial.workingTreeDirty,
    sourceCheckpoints: [initial],
    sourceCheckpointsPassed: null,
    sdk: null,
    configurations: ['false', 'true'].map(qualification => ({ qualification, state: 'not-run' })),
    complete: false,
  };
  const save = () => fs.writeFileSync(path.join(output, 'summary.json'), JSON.stringify(summary, null, 2) + '\n');
  const execute = (args, log) => {
    const fd = fs.openSync(path.join(output, log), 'wx');
    try {
      const result = spawn('dotnet', args, { cwd: root, stdio: ['ignore', fd, fd], windowsHide: true });
      const error = result.error?.message ?? null;
      if (error) fs.writeSync(fd, `\n${error}\n`);
      return { args, log, exitCode: result.status ?? null, signal: result.signal ?? null, error };
    } finally {
      fs.closeSync(fd);
    }
  };
  const succeeded = result => result.exitCode === 0 && !result.signal && !result.error;
  save();
  summary.sdk = execute(['--info'], 'dotnet-info.log');
  save();
  if (!succeeded(summary.sdk)) return summary;

  for (const configuration of summary.configurations) {
    const { qualification } = configuration;
    const directory = path.join(output, qualification);
    fs.mkdirSync(directory);
    const report = path.join(directory, 'managed.trx');
    configuration.state = 'running';
    summary.sourceCheckpoints.push(checkpoint(`before-${qualification}`));
    save();
    const result = execute([
      'test', 'tests/OpenStreamMS.Tests/OpenStreamMS.Tests.csproj',
      '--configuration', 'Release', `-p:RemoteIddQualification=${qualification}`,
      '--artifacts-path', path.join(directory, 'build'),
      '--logger', 'console;verbosity=normal', '--logger', 'trx;LogFileName=managed.trx',
      '--results-directory', directory,
    ], `${qualification}/console.log`);
    summary.sourceCheckpoints.push(checkpoint(`after-${qualification}`));
    const stat = fs.statSync(report, { throwIfNoEntry: false });
    const reportBytes = stat?.isFile() ? stat.size : null;
    Object.assign(configuration, result, {
      state: 'finished', report: `${qualification}/managed.trx`, reportBytes,
      commandSucceeded: succeeded(result), reportPresent: reportBytes > 0,
    });
    save();
  }
  summary.sourceCheckpointsPassed = Boolean(initial.revision) && summary.sourceCheckpoints.every(
    source => source.revision === initial.revision && source.workingTreeDirty === false);
  summary.complete = summary.sourceCheckpointsPassed && summary.configurations.every(
    configuration => configuration.commandSucceeded && configuration.reportPresent);
  save();
  return summary;
}

if (require.main === module) {
  const output = process.argv[2];
  if (!output || process.argv.length !== 3) {
    console.error('Usage: node tests/run-managed-qualification.cjs <new-results-directory>');
    process.exitCode = 2;
  } else {
    try {
      const summary = runManagedQualification(path.join(__dirname, '..'), output);
      console.log(`Managed evidence: ${path.resolve(output)}`);
      if (!summary.complete) {
        console.error('Evidence collection incomplete; inspect summary.json and console logs.');
        process.exitCode = 1;
      }
    } catch (error) {
      console.error(error.message);
      process.exitCode = 1;
    }
  }
}

module.exports = { runManagedQualification };
