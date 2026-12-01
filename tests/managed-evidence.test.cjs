// Source-level checks for the Windows test evidence workflow; no live CI run.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const workflow = fs.readFileSync(path.join(__dirname, '../.github/workflows/validate.yml'), 'utf8');
const managed = workflow.split(/^  managed:\s*$/m)[1].split(/^  qualification-staging:\s*$/m)[0];

test('Windows managed tests retain independent TRX evidence for both configurations', () => {
  assert.match(managed, /qualification: \['false', 'true'\]/);
  assert.match(managed, /dotnet test tests\/OpenStreamMS.Tests\/OpenStreamMS.Tests.csproj/);
  assert.match(managed, /-p:RemoteIddQualification=\$\{\{ matrix\.qualification \}\}/);
  assert.match(managed, /--logger 'console;verbosity=normal' --logger 'trx;LogFileName=managed\.trx'/);
  assert.match(managed, /--results-directory '\$\{\{ runner\.temp \}\}\/osms-managed-results'/);
  assert.match(managed, /name: managed-tests-qualification-\$\{\{ matrix\.qualification \}\}/);
  assert.match(managed, /path: '\$\{\{ runner\.temp \}\}\/osms-managed-results\/managed\.trx'/);
});

test('managed evidence retention does not suppress test failure or imply a missing result exists', () => {
  assert.match(managed, /fail-fast: false/);
  assert.match(managed, /- name: Retain managed test results\s+if: \$\{\{ !cancelled\(\) \}\}\s+uses: actions\/upload-artifact@[0-9a-f]{40}(?=\s|$)/);
  assert.match(managed, /if-no-files-found: error/);
  assert.match(managed, /retention-days: 14/);
  assert.doesNotMatch(managed, /continue-on-error:/);
});
