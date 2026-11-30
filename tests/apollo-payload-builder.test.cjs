const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const root = path.join(__dirname, '..');
const read = relative => fs.readFileSync(path.join(root, relative), 'utf8');

test('Apollo payload builder binds runtime files to the feature-enabled exact Release source', () => {
  const builder = read('Core/Installer/Build-Apollo-Payload.ps1');
  for (const invariant of [
    'adc5c5a0bd80831ce495434bb16aee2cd4175fb8',
    '4574fbea0770cb05f24b4c1ef9d08cdd2ec3cc1a',
    '7882380cee88384451cf5d115578a4411686d653',
    'CMAKE_BUILD_TYPE:STRING=Release',
    'BUILD_TESTS:BOOL=ON',
    'APOLLO_REMOTEIDD:BOOL=ON',
    'boostLocaleCmake',
    'locale\\\\.hpp$',
    'Pinned Boost.Locale source-group patch was not applied.',
    'submodule status --recursive',
    'NamedFrameConsumer.cpp.obj',
    'RemoteIdd-LICENSE.txt',
    'openssl-LICENSE.txt',
    'zlib-LICENSE.txt',
    'Get-FileHash',
    'ReparsePoint',
    'OutputRoot must not exist',
    'Executable payload asset rejected',
  ]) assert.ok(builder.includes(invariant), 'Missing payload invariant: ' + invariant);
});

test('Windows installer CI stages and packages only the verified Apollo artifact', () => {
  const workflow = read('.github/workflows/validate.yml');
  const companion = workflow.slice(workflow.indexOf('  apollo-companion:'), workflow.indexOf('  windows-installer:'));
  const installer = workflow.slice(workflow.indexOf('  windows-installer:'), workflow.indexOf('  portable:'));
  assert.match(workflow, /Build-Apollo-Payload\.ps1/);
  assert.match(workflow, /name: apollo-pinned-runtime/);
  assert.ok([...companion.matchAll(/- uses: actions\/checkout@v4/g)].length >= 2,
    'Apollo packaging needs separate checkouts for OpenStreamMS scripts and pinned Apollo source');
  assert.match(installer, /needs: apollo-companion/);
  assert.match(installer, /actions\/download-artifact@v4/);
  assert.match(installer, /Stage-Apollo\.ps1/);
  assert.match(installer, /ExpectedManifestSha256/);
  assert.match(installer, /build-installer\.bat/);
  assert.match(installer, /openstreamms-x64-development-installer/);
  assert.doesNotMatch(installer, /workflow_dispatch|softprops\/action-gh-release|gh release create/);
});
