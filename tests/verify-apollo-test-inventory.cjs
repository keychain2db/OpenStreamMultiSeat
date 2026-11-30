// Check the portable Apollo CTest inventory before reporting qualification.
const { verifyNativeTestInventory } = require('./verify-native-test-inventory.cjs');
const fs = require('node:fs');

const required = ['NamedFrameContractTest', 'DisplayBindingTest'];

function verifyApolloTestInventory(report) {
  return verifyNativeTestInventory(report, required);
}

if (require.main === module) {
  try {
    const count = verifyApolloTestInventory(JSON.parse(fs.readFileSync(0, 'utf8')));
    console.log(`Apollo CTest inventory: ${count}/${required.length} required contracts registered`);
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}

module.exports = { verifyApolloTestInventory };
