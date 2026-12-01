// Read-only check of dependency metadata and optional local checkout state.
const fs = require('node:fs');
const path = require('node:path');
const { execFileSync } = require('node:child_process');

function inspectApolloDependencyPins(apolloRoot, { allowEmpty = false } = {}) {
  const root = fs.realpathSync(apolloRoot);
  const git = (...args) => execFileSync('git', ['--no-replace-objects', '--no-lazy-fetch', '-C', root, ...args], {
    encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], timeout: 30000,
  });
  if (fs.realpathSync(git('rev-parse', '--show-toplevel').trim()) !== root)
    throw new Error('Apollo source root must be a Git checkout root');
  const head = git('rev-parse', '--verify', 'HEAD^{commit}').trim();
  let declarations = '';
  const hasModules = Boolean(git('ls-tree', head, '--', '.gitmodules').trim());
  try {
    if (hasModules || !allowEmpty) declarations = git('config', '--no-includes', '--blob', `${head}:.gitmodules`,
      '--null', '--list');
  } catch {
    throw new Error('Cannot read committed Apollo submodule declarations at HEAD');
  }
  const declared = new Set();
  const errors = [];
  for (const record of declarations.split('\0').filter(Boolean)) {
    const separator = record.indexOf('\n');
    const key = separator < 0 ? record : record.slice(0, separator);
    if (!/^submodule\..*\.path$/.test(key)) continue;
    const name = record.slice(separator + 1);
    if (separator < 0 || !name || declared.has(name)) {
      errors.push(`Invalid or duplicate submodule declaration: ${JSON.stringify(name)}`);
      continue;
    }
    declared.add(name);
  }
  if (!declared.size && !allowEmpty) errors.push('No committed submodule declarations');
  const pins = new Map();
  for (const record of git('ls-tree', '-rz', head).split('\0').filter(Boolean)) {
    const separator = record.indexOf('\t');
    const metadata = record.slice(0, separator);
    const match = /^160000 commit ([0-9a-f]+)$/.exec(metadata);
    if (separator >= 0 && match) pins.set(record.slice(separator + 1), match[1]);
  }
  for (const name of declared) {
    if (!pins.has(name)) errors.push(`Missing committed gitlink: ${JSON.stringify(name)}`);
  }
  for (const name of pins.keys()) {
    if (!declared.has(name)) errors.push(`Undeclared committed gitlink: ${JSON.stringify(name)}`);
  }
  return { head, declared: declared.size, pins: [...pins], errors };
}

// Inspect declared, pinned checkouts. Never initialize a module,
// and do not let Git fall back to the enclosing superproject for an empty directory.
function inspectApolloDependencyCheckouts(apolloRoot, metadata, { recursive = false } = {}) {
  const root = fs.realpathSync(apolloRoot);
  const errors = [];
  const pending = metadata.pins.map(([name, oid]) => ({ parent: root, name, oid })).reverse();
  // Iterate instead of using the JS call stack for arbitrarily nested checkouts.
  while (pending.length) {
    const { parent, name, oid } = pending.pop();
    const target = path.resolve(parent, name);
    const label = JSON.stringify(path.relative(root, target).split(path.sep).join('/'));
    try {
      if (!fs.existsSync(target) || fs.realpathSync(target) !== target || !fs.statSync(target).isDirectory()) {
        errors.push(`Missing or redirected dependency checkout: ${label}`);
        continue;
      }
      const git = (...args) => execFileSync('git', ['--no-replace-objects', '--no-lazy-fetch', '--no-optional-locks', '-c', 'core.fsmonitor=false', '-C', target, ...args], {
        encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], timeout: 30000,
      });
      if (fs.realpathSync(git('rev-parse', '--show-toplevel').trim()) !== target) {
        errors.push(`Not an independent dependency checkout: ${label}`);
        continue;
      }
      const head = git('rev-parse', '--verify', 'HEAD^{commit}').trim();
      if (head !== oid) {
        errors.push(`Dependency checkout revision mismatch: ${label} (expected ${oid}, found ${head})`);
      }
      if (git('status', '--porcelain=v1', '--untracked-files=normal', '--ignore-submodules=all').trim())
        errors.push(`Dependency checkout has local changes: ${label}`);
      if (recursive && head === oid) {
        const nested = inspectApolloDependencyPins(target, { allowEmpty: true });
        if (nested.head !== oid) {
          errors.push(`Dependency checkout revision changed during inspection: ${label}`);
        } else if (nested.errors.length) {
          for (const error of nested.errors) errors.push(`Dependency ${label}: ${error}`);
        } else {
          for (const [name, oid] of nested.pins.slice().reverse()) pending.push({ parent: target, name, oid });
        }
      }
    } catch {
      errors.push(`Cannot inspect dependency checkout: ${label}`);
    }
  }
  return errors;
}

if (require.main === module) {
  const recursive = process.argv[3] === '--check-recursive';
  const checkCheckouts = recursive || process.argv[3] === '--check-checkouts';
  if (process.argv.length !== 3 && !(process.argv.length === 4 && checkCheckouts)) {
    console.error('Usage: node tests/verify-apollo-dependency-pins.cjs <Apollo Git checkout root> [--check-checkouts | --check-recursive]');
    process.exitCode = 1;
  } else {
    try {
      const result = inspectApolloDependencyPins(path.resolve(process.argv[2]));
      console.log(`Apollo HEAD: ${result.head}`);
      console.log(`Committed dependency metadata: ${result.declared} declarations, ${result.pins.length} gitlinks`);
      for (const [name, oid] of result.pins) console.log(`${oid} ${JSON.stringify(name)}`);
      if (result.errors.length) {
        console.error(result.errors.join('\n'));
        process.exitCode = 1;
      } else {
        if (checkCheckouts) {
          const errors = inspectApolloDependencyCheckouts(process.argv[2], result, { recursive });
          if (errors.length) {
            console.error(errors.join('\n'));
            process.exitCode = 1;
          } else {
            console.log(`${recursive ? 'Recursive' : 'Top-level'} dependency checkouts match committed pins with no reported local changes.`);
          }
          console.log(recursive ? 'Upstream authenticity and full build inputs not verified.' : 'Upstream authenticity and recursive pins/checkouts not verified.');
        } else {
          console.log('Top-level pin metadata consistent; upstream authenticity, dependency checkout and recursive pins not verified.');
        }
      }
    } catch (error) {
      console.error(error.message);
      process.exitCode = 1;
    }
  }
}

module.exports = { inspectApolloDependencyPins, inspectApolloDependencyCheckouts };
