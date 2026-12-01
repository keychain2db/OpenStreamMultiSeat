// Verify the portable native CTest registrations before reporting qualification.
const assert = require('node:assert/strict');

function verifyNativeTestInventory(report, required) {
  assert.ok(report?.kind === 'ctestInfo' && report.version?.major === 1 && Array.isArray(report.tests),
    'Invalid CTest inventory');
  for (const name of required) {
    const matches = report.tests.filter(test => test?.name === name);
    assert.equal(matches.length, 1, `Expected exactly one ${name} registration`);
    const test = matches[0];
    assert.ok(Array.isArray(test.command) && typeof test.command[0] === 'string' && test.command[0],
      `${name}: missing test command`);
    assert.ok(Array.isArray(test.properties), `${name}: missing test properties`);
    const disabled = test.properties.find(property => property.name === 'DISABLED');
    assert.ok(!disabled || disabled.value === false, `${name}: disabled contract`);
    assert.ok(!test.properties.some(property => ['SKIP_RETURN_CODE', 'SKIP_REGULAR_EXPRESSION'].includes(property.name)),
      `${name}: contract may be skipped`);
    // Required contracts assert success through their process exit status.
    assert.ok(!test.properties.some(property =>
      (property.name === 'WILL_FAIL' && property.value !== false) ||
      property.name === 'PASS_REGULAR_EXPRESSION'),
      `${name}: contract may override process result`);
  }
  return required.length;
}

module.exports = { verifyNativeTestInventory };
