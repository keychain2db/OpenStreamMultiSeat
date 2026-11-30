// Compare committed file inventories, not working-tree files or dependency contents.
const fs = require('node:fs');
const { execFileSync } = require('node:child_process');

const originalImport = '52f28c2c15e14c8f47d05626898c72895b5641b2';

function openRepository(directory) {
  const root = fs.realpathSync(directory);
  const git = (...args) => execFileSync('git', ['--no-replace-objects', '--no-lazy-fetch', '-C', root, ...args], {
    encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], timeout: 30000, maxBuffer: 16 * 1024 * 1024,
  });
  if (fs.realpathSync(git('rev-parse', '--show-toplevel').trim()) !== root)
    throw new Error('Expected a Git checkout root');
  if (git('rev-parse', '--show-object-format').trim() !== 'sha1')
    throw new Error('Expected a SHA-1 Git repository');
  return git;
}

function verifyCommit(git, revision) {
  if (!/^[0-9a-f]{40}$/.test(revision)) throw new Error('Expected a full SHA-1 commit identifier');
  if (git('rev-parse', '--verify', `${revision}^{commit}`).trim() !== revision)
    throw new Error('Expected a commit, not a tag or another object');
}

function readInventory(git, revision) {
  const files = new Map();
  const gitlinks = [];
  for (const record of git('ls-tree', '-rz', '--full-tree', revision).split('\0').filter(Boolean)) {
    const tab = record.indexOf('\t');
    const name = record.slice(tab + 1);
    const match = /^(100644|100755|120000|160000) (blob|commit) ([0-9a-f]{40})$/.exec(record.slice(0, tab));
    if (tab < 0 || !name || name.includes('\ufffd') || !match || (match[1] === '160000') !== (match[2] === 'commit'))
      throw new Error('Unsupported committed tree entry');
    const [, mode, , oid] = match;
    if (mode === '160000') gitlinks.push({ path: name, oid });
    else files.set(name, { mode, oid });
  }
  return { files, gitlinks };
}

function readImport(importRoot, importRevision) {
  const git = openRepository(importRoot);
  verifyCommit(git, importRevision);
  const imported = readInventory(git, importRevision);
  if (imported.gitlinks.length || !imported.files.size) throw new Error('Expected a nonempty archive import without gitlinks');
  return imported;
}

function compareInventories(imported, candidate) {
  const missing = [], extra = [], changed = [], modes = [];
  for (const [name, file] of imported.files) {
    const other = candidate.files.get(name);
    if (!other) missing.push(name);
    else {
      if (file.oid !== other.oid) changed.push(name);
      if (file.mode !== other.mode) modes.push(name);
    }
  }
  for (const name of candidate.files.keys()) if (!imported.files.has(name)) extra.push(name);
  const blobInventoryMatches = !missing.length && !extra.length && !changed.length;
  return {
    importedFiles: imported.files.size, candidateFiles: candidate.files.size,
    missing, extra, changed, modes, blobInventoryMatches,
    fileTreeMatches: blobInventoryMatches && !modes.length,
    candidateGitlinks: candidate.gitlinks,
  };
}

function compareApolloImport(importRoot, importRevision, candidateRoot, candidateRevision) {
  const imported = readImport(importRoot, importRevision);
  const git = openRepository(candidateRoot);
  verifyCommit(git, candidateRevision);
  return { importRevision, candidateRevision, ...compareInventories(imported, readInventory(git, candidateRevision)) };
}

function searchApolloImport(importRoot, importRevision, candidateRoot, tipRevision, limit) {
  if (!Number.isInteger(limit) || limit < 1 || limit > 1000) throw new Error('Expected a commit search limit from 1 to 1000');
  const imported = readImport(importRoot, importRevision);
  const git = openRepository(candidateRoot);
  verifyCommit(git, tipRevision);
  const shallow = git('rev-parse', '--is-shallow-repository').trim() === 'true';
  const lines = git('rev-list', '--format=%T', `--max-count=${limit + 1}`, tipRevision, '--').trim().split('\n');
  const commits = [];
  for (let i = 0; i < lines.length; i += 2) {
    const match = /^commit ([0-9a-f]{40})$/.exec(lines[i]);
    const tree = lines[i + 1];
    if (!match || !/^[0-9a-f]{40}$/.test(tree || '')) throw new Error('Unexpected commit inventory');
    commits.push({ revision: match[1], tree });
  }
  const truncated = commits.length > limit;
  const matches = [], executableModeMatches = [], examined = new Map();
  for (const { revision, tree } of commits.slice(0, limit)) {
    if (!examined.has(tree)) {
      const candidate = readInventory(git, tree);
      const comparison = compareInventories(imported, candidate);
      // Archive extraction can flatten executable bits. Do not conflate those
      // candidates with exact matches or treat symlink/type changes as chmod.
      const executableOnly = comparison.blobInventoryMatches && comparison.modes.length > 0 &&
        comparison.modes.every(name => [imported.files.get(name).mode, candidate.files.get(name).mode]
          .every(mode => mode === '100644' || mode === '100755'));
      examined.set(tree, comparison.fileTreeMatches ? { candidateGitlinks: comparison.candidateGitlinks }
        : executableOnly ? { modes: comparison.modes, candidateGitlinks: comparison.candidateGitlinks } : null);
    }
    const match = examined.get(tree);
    if (match) (match.modes ? executableModeMatches : matches).push({ revision, ...match });
  }
  return {
    importRevision, tipRevision, limit, examinedCommits: Math.min(commits.length, limit),
    examinedTrees: examined.size, shallow, truncated, complete: !shallow && !truncated, matches, executableModeMatches,
  };
}

if (require.main === module) {
  const search = process.argv.length === 7 && process.argv[5] === '--search';
  if (process.argv.length !== 5 && !search) {
    console.error('Usage: node tests/compare-apollo-import.cjs <reconstructed Apollo checkout> <candidate checkout> <full candidate commit or tip> [--search <commit limit>]');
    process.exitCode = 2;
  } else {
    try {
      const report = search
        ? searchApolloImport(process.argv[2], originalImport, process.argv[3], process.argv[4], Number(process.argv[6]))
        : compareApolloImport(process.argv[2], originalImport, process.argv[3], process.argv[4]);
      console.log(JSON.stringify(report, null, 2));
      console.error('File-tree comparison only: upstream authenticity, unique revision identity and dependency pins are not verified.');
      if (search ? !report.complete || !report.matches.length : !report.fileTreeMatches) process.exitCode = 1;
    } catch (error) {
      console.error(error.message);
      process.exitCode = 1;
    }
  }
}

module.exports = { compareApolloImport, searchApolloImport };
