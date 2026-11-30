const test = require('node:test');
const assert = require('node:assert/strict');
const { verifyApolloTestInventory } = require('./verify-apollo-test-inventory.cjs');

function inventory() {
  return { kind: 'ctestInfo', version: { major: 1, minor: 0 }, tests:
    ['NamedFrameContractTest', 'DisplayBindingTest'].map(name => ({ name, command: [name], properties: [] })) };
}

test('both required contracts and additional tests are accepted', () => {
  const report = inventory();
  report.tests.push({ name: 'FutureContract', command: ['future'], properties: [] });
  assert.equal(verifyApolloTestInventory(report), 2);
});

test('partial and duplicate contract registration is rejected', () => {
  const report = inventory();
  const missing = report.tests.pop();
  assert.throws(() => verifyApolloTestInventory(report), /exactly one DisplayBindingTest/);
  report.tests.push(missing, missing);
  assert.throws(() => verifyApolloTestInventory(report), /exactly one DisplayBindingTest/);
});

test('disabled and potentially skipped required contracts are rejected', () => {
  const report = inventory();
  for (const property of [{ name: 'DISABLED', value: true }, { name: 'SKIP_RETURN_CODE', value: 77 },
    { name: 'SKIP_REGULAR_EXPRESSION', value: ['skip'] }]) {
    report.tests[0].properties = [property];
    assert.throws(() => verifyApolloTestInventory(report), /disabled contract|may be skipped/);
  }
  report.tests[0].properties = [{ name: 'DISABLED', value: false }];
  assert.equal(verifyApolloTestInventory(report), 2);
});

test('malformed inventory and missing commands fail qualification', () => {
  for (const report of [null, {}, { ...inventory(), version: { major: 2 } }])
    assert.throws(() => verifyApolloTestInventory(report), /Invalid CTest inventory/);
  const report = inventory();
  delete report.tests[1].command;
  assert.throws(() => verifyApolloTestInventory(report), /missing test command/);
});

test('required Apollo contracts cannot override a failing process result', () => {
  const report = inventory();
  for (const property of [{ name: 'WILL_FAIL', value: true },
    { name: 'PASS_REGULAR_EXPRESSION', value: ['fixture-marker'] }]) {
    report.tests[0].properties = [property];
    assert.throws(() => verifyApolloTestInventory(report), /may override process result/);
  }
  report.tests[0].properties = [{ name: 'WILL_FAIL', value: false }];
  assert.equal(verifyApolloTestInventory(report), 2);
});
