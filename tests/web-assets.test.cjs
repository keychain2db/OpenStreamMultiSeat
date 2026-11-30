const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { verifyWebAssets, verifyWebEntrypoints } = require('./verify-web-assets.cjs');

function fixture(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'osms-web-assets-'));
  t.after(() => fs.rmSync(root, { recursive: true, force: true }));
  const source = path.join(root, 'source');
  const output = path.join(root, 'output');
  fs.mkdirSync(path.join(source, 'locales'), { recursive: true });
  fs.writeFileSync(path.join(source, 'index.html'), '<title>fixture</title>');
  fs.writeFileSync(path.join(source, 'app.js'), '// fixture');
  fs.writeFileSync(path.join(source, 'locales', 'en.json'), '{}');
  fs.cpSync(source, output, { recursive: true });
  return { source, output };
}

test('complete static asset copies pass including nested files', t => {
  const { source, output } = fixture(t);
  assert.equal(verifyWebAssets(source, output, 'build'), 3);
});

test('missing static asset is reported even with all locales present', t => {
  const { source, output } = fixture(t);
  fs.unlinkSync(path.join(output, 'app.js'));
  assert.throws(() => verifyWebAssets(source, output, 'publish'), /publish: asset inventory mismatch; missing: app\.js/);
});

test('extra obsolete static assets fail package verification', t => {
  const { source, output } = fixture(t);
  fs.writeFileSync(path.join(output, 'obsolete.js'), '// old fixture');
  assert.throws(() => verifyWebAssets(source, output, 'publish'), /extra: obsolete\.js/);
});

test('changed static asset contents fail even when file names match', t => {
  const { source, output } = fixture(t);
  fs.writeFileSync(path.join(output, 'index.html'), '<title>stale!!</title>');
  assert.throws(() => verifyWebAssets(source, output, 'build'), /build: asset content mismatch: index\.html/);
});

test('empty source is not accepted as a complete UI', t => {
  const { source, output } = fixture(t);
  for (const dir of [source, output]) {
    for (const file of fs.readdirSync(dir)) fs.rmSync(path.join(dir, file), { recursive: true });
  }
  assert.throws(() => verifyWebAssets(source, output, 'build'), /Source UI tree is empty/);
});

function entrypointFixture(t) {
  const { source, output } = fixture(t);
  for (const page of ['index.html', 'login.html', 'setup.html', 'hud.html']) {
    const html = '<link rel="stylesheet" href="/style.css?v=1"><script src="/app.js"></script>';
    for (const dir of [source, output]) fs.writeFileSync(path.join(dir, page), html);
  }
  for (const dir of [source, output]) fs.writeFileSync(path.join(dir, 'style.css'), 'body {}');
  return { source, output };
}

test('source entrypoint verification accepts complete pages and their local assets', t => {
  const { source } = entrypointFixture(t);
  assert.equal(verifyWebEntrypoints(source), 4);
});

test('matching source and output trees can still omit a required entrypoint', t => {
  const { source, output } = entrypointFixture(t);
  for (const dir of [source, output]) fs.unlinkSync(path.join(dir, 'hud.html'));
  assert.ok(verifyWebAssets(source, output, 'build'));
  assert.throws(() => verifyWebEntrypoints(source), /Missing UI entrypoint: hud\.html/);
});

test('matching source and output trees can still omit referenced scripts or styles', t => {
  const { source, output } = entrypointFixture(t);
  for (const dir of [source, output]) fs.unlinkSync(path.join(dir, 'app.js'));
  assert.ok(verifyWebAssets(source, output, 'publish'));
  assert.throws(() => verifyWebEntrypoints(source), /index\.html: missing referenced asset \/app\.js/);
  for (const dir of [source, output]) {
    fs.writeFileSync(path.join(dir, 'app.js'), '// fixture');
    fs.unlinkSync(path.join(dir, 'style.css'));
  }
  assert.throws(() => verifyWebEntrypoints(source), /index\.html: missing referenced asset \/style\.css/);
});

test('source reference checks ignore comments and external resources', t => {
  const { source } = entrypointFixture(t);
  fs.appendFileSync(path.join(source, 'index.html'), '<!-- <script src="/removed.js"></script> -->\n<script src="https://example.invalid/app.js"></script><link href="//example.invalid/style.css" rel="stylesheet">');
  assert.equal(verifyWebEntrypoints(source), 4);
});

test('actual source UI entrypoints reference existing static assets', () => {
  assert.equal(verifyWebEntrypoints(path.join(__dirname, '../Core/wwwroot')), 4);
});

test('matching copies of an empty or blank required page fail source qualification', t => {
  const { source, output } = entrypointFixture(t);
  for (const content of ['', ' \n\t', '<!-- page omitted -->']) {
    for (const dir of [source, output]) fs.writeFileSync(path.join(dir, 'hud.html'), content);
    assert.ok(verifyWebAssets(source, output, 'build'));
    assert.throws(() => verifyWebEntrypoints(source), /Empty UI entrypoint: hud\.html/);
  }
});

test('matching copies of an empty referenced asset fail source qualification', t => {
  const { source, output } = entrypointFixture(t);
  for (const [asset, original] of [['app.js', '// fixture'], ['style.css', 'body {}']]) {
    for (const content of ['', ' \n\t']) {
      for (const dir of [source, output]) fs.writeFileSync(path.join(dir, asset), content);
      assert.ok(verifyWebAssets(source, output, 'publish'));
      assert.throws(() => verifyWebEntrypoints(source), /index\.html: empty referenced asset/);
    }
    for (const dir of [source, output]) fs.writeFileSync(path.join(dir, asset), original);
  }
  assert.equal(verifyWebEntrypoints(source), 4);
});
