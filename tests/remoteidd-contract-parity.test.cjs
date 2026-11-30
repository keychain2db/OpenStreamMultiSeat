const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const { verifyRemoteIddContracts } = require('./verify-remoteidd-contracts.cjs');

function fixture(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'osms-contracts-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const openStream = path.join(root, 'OpenStreamMS');
  const apollo = path.join(root, 'Apollo');
  const left = path.join(openStream, 'Native', 'RemoteIdd');
  const right = path.join(apollo, 'src', 'platform', 'windows', 'remoteidd');
  fs.mkdirSync(left, { recursive: true });
  fs.mkdirSync(right, { recursive: true });
  for (const file of ['NamedFrameContract.h', 'NamedFrameSlot.h', 'NamedTextureName.h']) {
    fs.writeFileSync(path.join(left, file), `// ${file}\n#pragma once\n`);
    fs.writeFileSync(path.join(right, file), `// ${file}\r\n#pragma once\r\n`);
  }
  return { openStream, apollo, left, right };
}

test('shared contract parity permits only checkout line-ending differences', t => {
  const { openStream, apollo } = fixture(t);
  assert.equal(verifyRemoteIddContracts(openStream, apollo), 3);
});

test('reports all differing shared headers, not just the first', t => {
  const { openStream, apollo, right } = fixture(t);
  fs.appendFileSync(path.join(right, 'NamedFrameContract.h'), '// changed\n');
  fs.appendFileSync(path.join(right, 'NamedFrameSlot.h'), '// changed\n');
  assert.throws(() => verifyRemoteIddContracts(openStream, apollo), error => {
    assert.match(error.message, /NamedFrameContract\.h: source mismatch/);
    assert.match(error.message, /NamedFrameSlot\.h: source mismatch/);
    return true;
  });
});

test('reports missing or non-file contracts on both sides', t => {
  const { openStream, apollo, left, right } = fixture(t);
  fs.unlinkSync(path.join(left, 'NamedFrameContract.h'));
  fs.unlinkSync(path.join(right, 'NamedTextureName.h'));
  fs.mkdirSync(path.join(right, 'NamedTextureName.h'));
  assert.throws(() => verifyRemoteIddContracts(openStream, apollo), error => {
    assert.match(error.message, /OpenStreamMS: NamedFrameContract\.h: ENOENT/);
    assert.match(error.message, /Apollo: NamedTextureName\.h: not a regular file/);
    return true;
  });
});

test('command rejects missing or invalid Apollo source root', t => {
  const { apollo } = fixture(t);
  const script = path.join(__dirname, 'verify-remoteidd-contracts.cjs');
  const usage = spawnSync(process.execPath, [script], { encoding: 'utf8' });
  assert.equal(usage.status, 1);
  assert.match(usage.stderr, /Usage:/);
  const invalid = spawnSync(process.execPath, [script, path.join(apollo, 'absent')], { encoding: 'utf8' });
  assert.equal(invalid.status, 1);
  assert.match(invalid.stderr, /Apollo: NamedFrameContract\.h: ENOENT/);
});

test('non-UTF-8 byte differences are not silently normalized', t => {
  const { openStream, apollo, left, right } = fixture(t);
  fs.appendFileSync(path.join(left, 'NamedFrameSlot.h'), Buffer.from([0x80]));
  fs.appendFileSync(path.join(right, 'NamedFrameSlot.h'), Buffer.from([0x81]));
  assert.throws(() => verifyRemoteIddContracts(openStream, apollo), /NamedFrameSlot\.h: source mismatch/);
});
