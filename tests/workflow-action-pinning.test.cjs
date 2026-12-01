const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const workflowDir = path.join(__dirname, '../.github/workflows');

test('external workflow actions use immutable commit references', () => {
  const workflows = fs.readdirSync(workflowDir).filter(name => /\.ya?ml$/i.test(name));
  assert.ok(workflows.length > 0, 'Expected workflow files');
  let externalActions = 0;
  for (const name of workflows) {
    const source = fs.readFileSync(path.join(workflowDir, name), 'utf8');
    for (const match of source.matchAll(/^\s*(?:-\s*)?uses:\s*([^\s#]+)/gm)) {
      const ref = match[1];
      if (ref.startsWith('./')) continue;
      externalActions++;
      assert.match(ref, /^[^@\s]+@[0-9a-f]{40}$/, `${name}: unpinned action ${ref}`);
    }
  }
  assert.ok(externalActions > 0, 'Expected external workflow action references');
});
