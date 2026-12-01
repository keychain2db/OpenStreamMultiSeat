// Read the original translation source from a local, complete Git checkout.
const { execFileSync } = require('node:child_process');

const originalRevision = '79a032e5d00efb37bb53a71991408acbd94c3a11';
const originalPath = 'Core/wwwroot/i18n.js';

function readHistoricalLocalization(repository, revision = originalRevision) {
  const object = `${revision}:${originalPath}`;
  try {
    return execFileSync('git', ['--no-replace-objects', '-C', repository, 'cat-file', 'blob', object], {
      encoding: 'utf8',
      env: { ...process.env, GIT_NO_LAZY_FETCH: '1' },
      stdio: ['ignore', 'pipe', 'pipe'],
    });
  } catch (cause) {
    throw new Error(`Historical localization source unavailable: ${object} in ${repository}. ` +
      'Set I18N_HISTORY_ROOT to a complete local Git checkout containing the pinned commit.', { cause });
  }
}

module.exports = { readHistoricalLocalization };
