const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { verifyOsmsTestInventory, required } = require('./verify-osms-test-inventory.cjs');

function inventory() {
  return { kind: 'ctestInfo', version: { major: 1, minor: 0 }, tests:
    required.map(name => ({ name, command: [name], properties: [] })) };
}

test('OpenStreamMS standalone inventory accepts every required contract and additions', () => {
  const report = inventory();
  report.tests.push({ name: 'FutureContract', command: ['future'], properties: [] });
  assert.equal(verifyOsmsTestInventory(report), 9);
});

test('every missing or duplicate required OpenStreamMS registration fails verification', () => {
  for (const name of required) {
    const report = inventory();
    const index = report.tests.findIndex(t => t.name === name);
    const [entry] = report.tests.splice(index, 1);
    assert.throws(() => verifyOsmsTestInventory(report), new RegExp(`exactly one ${name}`));
    report.tests.push(entry, entry);
    assert.throws(() => verifyOsmsTestInventory(report), new RegExp(`exactly one ${name}`));
  }
});

test('OpenStreamMS required tests cannot be disabled or explicitly skipped', () => {
  for (const name of required) {
    const report = inventory();
    const entry = report.tests.find(t => t.name === name);
    for (const property of [{ name: 'DISABLED', value: true }, { name: 'SKIP_RETURN_CODE', value: 77 },
      { name: 'SKIP_REGULAR_EXPRESSION', value: ['skip'] }]) {
      entry.properties = [property];
      assert.throws(() => verifyOsmsTestInventory(report), /disabled contract|may be skipped/);
    }
    entry.properties = [{ name: 'DISABLED', value: false }];
    assert.equal(verifyOsmsTestInventory(report), 9);
    delete entry.command;
    assert.throws(() => verifyOsmsTestInventory(report), /missing test command/);
  }
});

test('all three OpenStreamMS portable build registries contain the same required test sources', () => {
  const root = path.join(__dirname, '..');
  const read = file => fs.readFileSync(path.join(root, file), 'utf8');
  const registries = [
    ['CMake', read('Native/RemoteIdd/test/CMakeLists.txt').match(/foreach\(contract\s+([^)]*)\)/)],
    ['Linux', read('tests/run-native-contracts.sh').match(/^for test in (.+); do$/m)],
    ['Windows batch', read('Native/RemoteIdd/build.cmd').match(/^for %%t in \(([^)]*)\) do \(/mi)],
  ];
  for (const [label, match] of registries) {
    assert.ok(match, `${label}: portable test registry not found`);
    assert.deepEqual(match[1].trim().split(/\s+/).sort(), [...required].sort(), label);
  }
  for (const name of required) assert.ok(fs.statSync(path.join(root, 'Native/RemoteIdd/test', `${name}.cpp`)).isFile(), name);
});

test('required OpenStreamMS contracts must retain normal process exit semantics', () => {
  for (const name of required) {
    const report = inventory();
    const entry = report.tests.find(t => t.name === name);
    for (const property of [{ name: 'WILL_FAIL', value: true },
      { name: 'PASS_REGULAR_EXPRESSION', value: ['fixture-marker'] }]) {
      entry.properties = [property];
      assert.throws(() => verifyOsmsTestInventory(report), /may override process result/);
    }
    entry.properties = [{ name: 'WILL_FAIL', value: false }];
    assert.equal(verifyOsmsTestInventory(report), 9);
  }
});
