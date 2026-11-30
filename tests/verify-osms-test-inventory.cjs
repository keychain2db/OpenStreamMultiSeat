// Require every OpenStreamMS portable contract in standalone CTest builds.
const fs = require('node:fs');
const { verifyNativeTestInventory } = require('./verify-native-test-inventory.cjs');

const required = Object.freeze([
  'SessionBindingTest', 'InstanceSessionTest', 'MonitorLayoutTest',
  'LoopbackAddressTest', 'NamedTextureNameTest', 'NamedFrameContractTest',
  'CaptureAdmissionTest', 'CaptureTimingTest', 'CommittedCaptureModeTest',
]);

function verifyOsmsTestInventory(report) {
  return verifyNativeTestInventory(report, required);
}

if (require.main === module) {
  try {
    const count = verifyOsmsTestInventory(JSON.parse(fs.readFileSync(0, 'utf8')));
    console.log(`OpenStreamMS CTest inventory: ${count}/${required.length} required contracts registered`);
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}

module.exports = { verifyOsmsTestInventory, required };
