// Read-only source parity check for the shared OpenStreamMS/Apollo contracts.
const fs = require('node:fs');
const path = require('node:path');

const headers = ['NamedFrameContract.h', 'NamedFrameSlot.h', 'NamedTextureName.h'];

function verifyRemoteIddContracts(openStreamRoot, apolloRoot) {
  const left = path.join(openStreamRoot, 'Native', 'RemoteIdd');
  const right = path.join(apolloRoot, 'src', 'platform', 'windows', 'remoteidd');
  const errors = [];
  function read(directory, name, label) {
    const file = path.join(directory, name);
    try {
      if (!fs.statSync(file).isFile()) throw new Error('not a regular file');
      // Git checkouts on Windows may convert LF to CRLF.
      // Latin-1 maps every byte one-to-one, preserving any non-UTF-8 bytes.
      return fs.readFileSync(file, 'latin1').replace(/\r\n/g, '\n');
    } catch (error) {
      errors.push(`${label}: ${name}: ${error.code || error.message}`);
      return null;
    }
  }
  for (const header of headers) {
    const local = read(left, header, 'OpenStreamMS');
    const apollo = read(right, header, 'Apollo');
    if (local !== null && apollo !== null && local !== apollo)
      errors.push(`${header}: source mismatch`);
  }
  if (errors.length) throw new Error(`RemoteIdd contract verification failed:\n${errors.join('\n')}`);
  return headers.length;
}

if (require.main === module) {
  if (process.argv.length !== 3) {
    console.error('Usage: node tests/verify-remoteidd-contracts.cjs <Apollo source root>');
    process.exitCode = 1;
  } else {
    try {
      const count = verifyRemoteIddContracts(path.resolve(__dirname, '..'), path.resolve(process.argv[2]));
      console.log(`RemoteIdd contract parity: ${count}/${count} headers match`);
    } catch (error) {
      console.error(error.message);
      process.exitCode = 1;
    }
  }
}

module.exports = { verifyRemoteIddContracts };
