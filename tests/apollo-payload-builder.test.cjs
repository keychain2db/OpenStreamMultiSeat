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
    '73f805cd03cefd30cfbdde4cf5932b46413ae845',
    '76ef195d35feb59ad805a59afe1c7156702cacbe',
    'CMAKE_BUILD_TYPE:STRING=Release',
    'BUILD_TESTS:BOOL=ON',
    'APOLLO_REMOTEIDD:BOOL=ON',
    'boostLocaleCmake',
    'locale[.]hpp$',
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
  assert.match(companion, /id: msys2[\s\S]*?msys2-location/);
  assert.match(companion, /-RuntimePrefix \"\$env:MSYS2_LOCATION\\ucrt64\"/);
  assert.doesNotMatch(companion, /-RuntimePrefix C:\\\\msys64\\\\ucrt64/);
  assert.ok([...companion.matchAll(/- uses: actions\/checkout@[0-9a-f]{40}(?=\s|$)/g)].length >= 2,
    'Apollo packaging needs separate checkouts for OpenStreamMS scripts and pinned Apollo source');
  assert.match(installer, /needs: apollo-companion/);
  assert.match(installer, /actions\/download-artifact@[0-9a-f]{40}(?=\s|$)/);
  assert.match(installer, /Stage-Apollo\.ps1/);
  assert.match(installer, /ExpectedManifestSha256/);
  assert.match(installer, /build-installer\.bat/);
  assert.match(installer, /openstreamms-x64-development-installer/);
  assert.doesNotMatch(installer, /workflow_dispatch|softprops\/action-gh-release|gh release create/);
});
