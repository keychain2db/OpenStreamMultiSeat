const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');

const read = file => fs.readFileSync(path.join(__dirname, '..', file), 'utf8');

test('stream and seat startup preserve workstation lock policy while waiting for the desktop', () => {
  const streams = read('Core/Api/StreamSessionService.cs');
  const rdp = read('Core/Helpers/RdpSessionCreator.cs');
  const seats = read('Services/Seats/SeatManager.cs');
  assert.match(streams, /WaitForSessionUnlocked\(/);
  assert.doesNotMatch(streams + rdp + seats, /PreventSessionLock|DisableLockWorkstation|InactivityTimeoutSecs|ConsoleLockGuard\.Engage/);
});

test('legacy console lock evidence is reported without being opened for rollback or deleted', () => {
  const guard = read('Services/Seats/ConsoleLockGuard.cs');
  assert.match(guard, /File\.GetAttributes\(JournalPath\)/);
  assert.match(guard, /Legacy console-lock rollback evidence retained/);
  assert.doesNotMatch(guard, /Registry|ReadAllText|File\.Delete/);
});
