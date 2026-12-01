const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

for (const executable of ['', '/fixture/chromium']) {
  test(`browser harness ${executable ? 'custom executable' : 'default Edge'} reports launch failure`, t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'osms-browser-harness-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    const output = path.join(root, 'results');
    const preload = path.join(root, 'fixture.cjs');
    const launchLog = path.join(root, 'launch.json');
    // Inject only an inert launch failure, even if a real Playwright is installed.
    fs.writeFileSync(preload, `const fs = require('node:fs');
const Module = require('node:module');
const load = Module._load;
Module._load = function(name, ...args) {
  if (name !== 'playwright') return load.call(this, name, ...args);
  return { chromium: { async launch(options) {
    fs.writeFileSync(process.env.FIXTURE_LAUNCH_LOG, JSON.stringify(options));
    throw new Error('fixture launch failed');
  } } };
};`);
    const result = spawnSync(process.execPath, ['--require', preload, path.join(__dirname, 'i18n-browser.cjs')], {
      env: { ...process.env, I18N_TEST_OUTPUT: output, I18N_BROWSER_EXECUTABLE: executable, FIXTURE_LAUNCH_LOG: launchLog },
      encoding: 'utf8', timeout: 10000,
    });
    assert.ifError(result.error);
    assert.equal(result.status, 1, result.stderr);
    assert.deepEqual(JSON.parse(fs.readFileSync(launchLog, 'utf8')),
      executable ? { headless: true, executablePath: executable } : { headless: true, channel: 'msedge' });
    const results = JSON.parse(fs.readFileSync(path.join(output, 'browser-results.json'), 'utf8'));
    assert.equal(results.length, 1);
    assert.equal(results[0].status, 'failed');
    assert.match(results[0].error, /fixture launch failed/);
  });
}

for (const failure of ['missing-playwright', 'listen-failure']) {
  test(`browser harness persists ${failure} setup failure`, t => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'osms-browser-setup-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    const output = path.join(root, 'results');
    const preload = path.join(root, 'fixture.cjs');
    fs.writeFileSync(preload, `const Module = require('node:module');
const { EventEmitter } = require('node:events');
const load = Module._load;
Module._load = function(name, ...args) {
  if (name === 'playwright') {
    if (${JSON.stringify(failure)} === 'missing-playwright') {
      throw Object.assign(new Error('fixture missing playwright'), { code: 'MODULE_NOT_FOUND' });
    }
    return { chromium: { async launch() { throw new Error('unexpected browser launch'); } } };
  }
  if (name === 'node:http' && ${JSON.stringify(failure)} === 'listen-failure') {
    return { createServer() {
      const server = new EventEmitter();
      server.listen = () => process.nextTick(() => server.emit('error', new Error('fixture listen failed')));
      server.close = () => {};
      return server;
    } };
  }
  return load.call(this, name, ...args);
};`);
    const result = spawnSync(process.execPath, ['--require', preload, path.join(__dirname, 'i18n-browser.cjs')], {
      env: { ...process.env, I18N_TEST_OUTPUT: output }, encoding: 'utf8', timeout: 10000,
    });
    assert.ifError(result.error);
    assert.equal(result.status, 1, result.stderr);
    const results = JSON.parse(fs.readFileSync(path.join(output, 'browser-results.json'), 'utf8'));
    assert.equal(results.length, 1);
    assert.equal(results[0].status, 'failed');
    assert.match(results[0].error, failure === 'missing-playwright' ? /fixture missing playwright/ : /fixture listen failed/);
  });
}
