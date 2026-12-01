const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/updates.js'), 'utf8');
const status = { currentVersion: '2.1.0', devBuild: false, checkEnabled: true,
  latest: { version: '2.2.0', url: 'https://example.test/release' }, updateAvailable: true, dismissed: '' };
function fixture({ ignoreAbort = false } = {}) {
  const box = { dataset: {}, innerHTML: '' };
  const calls = [], toasts = [], timers = new Map();
  let nextTimer = 0;
  const context = vm.createContext({
    window: { addEventListener() {} }, document: { addEventListener() {} },
    byId: id => id === 'about-update' ? box : null,
    t: key => key, esc: s => String(s), toast: (...args) => toasts.push(args),
    I18n: { responseError: async () => 'error' },
    AbortController,
    setTimeout: (callback, delay) => { const id = ++nextTimer; timers.set(id, { callback, delay }); return id; },
    clearTimeout: id => timers.delete(id),
    api: (...args) => new Promise(resolve => {
      calls.push({ args, resolve });
      if (!ignoreAbort) args[3]?.addEventListener('abort', () => resolve(null), { once: true });
    }),
  });
  vm.runInContext(source, context);
  const reply = (index, data = status) => calls[index].resolve({ ok: true, json: async () => data });
  async function start() { const p = context.loadUpdateStatus(false); reply(0); await p; }
  return { context, box, calls, toasts, timers, reply, start };
}

test('update check disables settings and excludes overlapping writes', async () => {
  const f = fixture(); await f.start();
  const check = f.context.loadUpdateStatus(true);
  assert.match(f.box.innerHTML, /type="checkbox" checked disabled/);
  assert.match(f.box.innerHTML, /loadUpdateStatus\(true\)" disabled/);
  await f.context.setAutoUpdateCheck(false);
  await f.context.dismissUpdate();
  assert.equal(f.calls.length, 2);
  f.reply(1); await check;
  assert.doesNotMatch(f.box.innerHTML, / disabled/);
});

test('settings write excludes reads and duplicate writes until complete', async () => {
  const f = fixture(); await f.start();
  const save = f.context.setAutoUpdateCheck(false);
  assert.match(f.box.innerHTML, /dismissUpdate\(\)" disabled/);
  assert.match(f.box.innerHTML, /type="checkbox" checked disabled/);
  await f.context.loadUpdateStatus(true);
  await f.context.dismissUpdate();
  assert.equal(f.calls.length, 2);
  f.reply(1, { ...status, checkEnabled: false }); await save;
  assert.match(f.box.innerHTML, /type="checkbox"  onchange/);
  assert.doesNotMatch(f.box.innerHTML, / disabled/);
});

test('validation rejection and malformed check responses release controls and keep previous status', async () => {
  const f = fixture(); await f.start();
  const save = f.context.setAutoUpdateCheck(false);
  f.calls[1].resolve({ ok: false, status: 400 }); await save;
  assert.match(f.box.innerHTML, /type="checkbox" checked onchange/);
  const check = f.context.loadUpdateStatus(true);
  f.calls[2].resolve({ ok: true, json: async () => { throw new SyntaxError('invalid JSON'); } });
  await check;
  assert.doesNotMatch(f.box.innerHTML, / disabled/);
  assert.equal(f.toasts.length, 2);
  const retry = f.context.loadUpdateStatus(true); f.reply(3); await retry;
});

test('enabling automatic checks follows successful save with a status read', async () => {
  const f = fixture(); await f.start();
  const enable = f.context.setAutoUpdateCheck(true);
  f.reply(1);
  await new Promise(setImmediate);
  assert.deepEqual(f.calls.map(c => c.args.slice(0, 2)), [
    ['GET', '/api/updates'], ['PUT', '/api/updates/settings'], ['GET', '/api/updates'],
  ]);
  f.reply(2); await enable;
  assert.doesNotMatch(f.box.innerHTML, / disabled/);
});


test('invalid status shapes cannot replace a previously valid update status', async () => {
  const f = fixture(); await f.start();
  for (const invalid of [null, [], {}, { ...status, checkEnabled: 'false' },
    { ...status, latest: null }, { ...status, latest: { version: '2.2.0' } }]) {
    const check = f.context.loadUpdateStatus(true);
    f.reply(f.calls.length - 1, invalid); await check;
    assert.match(f.box.innerHTML, /type="checkbox" checked onchange/);
    assert.match(f.box.innerHTML, /update.available/);
    assert.doesNotMatch(f.box.innerHTML, / disabled/);
  }
  assert.equal(f.toasts.length, 6);
});

test('invalid settings response leaves status unknown and does not start a follow-up read', async () => {
  const f = fixture(); await f.start();
  const save = f.context.setAutoUpdateCheck(true);
  f.reply(1, {}); await save;
  assert.equal(f.calls.length, 2);
  assert.equal(f.box.dataset.state, 'error');
  assert.doesNotMatch(f.box.innerHTML, /type="checkbox"/);
  assert.equal(f.toasts.length, 1);
});

test('a valid status without a release remains usable', async () => {
  const f = fixture();
  const check = f.context.loadUpdateStatus(false);
  f.reply(0, { ...status, latest: null, updateAvailable: false, checkEnabled: false }); await check;
  assert.match(f.box.innerHTML, /update.off/);
  assert.match(f.box.innerHTML, /type="checkbox"  onchange/);
  assert.equal(f.toasts.length, 0);
});


test('failed initial status request offers a retry without showing unknown settings', async () => {
  for (const failure of [null, { ok: false }, { ok: true, json: async () => null }]) {
    const f = fixture();
    const initial = f.context.loadUpdateStatus(false);
    assert.equal(f.box.dataset.state, 'busy');
    f.calls[0].resolve(failure); await initial;
    assert.equal(f.box.dataset.state, 'error');
    assert.match(f.box.innerHTML, /toast.connectionError/);
    assert.match(f.box.innerHTML, /loadUpdateStatus\(true\)/);
    assert.doesNotMatch(f.box.innerHTML, /type="checkbox"/);
    const retry = f.context.loadUpdateStatus(true);
    assert.equal(f.box.dataset.state, 'busy');
    assert.doesNotMatch(f.box.innerHTML, /loadUpdateStatus\(true\)/);
    f.reply(1); await retry;
    assert.equal(f.box.dataset.state, 'new');
    assert.match(f.box.innerHTML, /type="checkbox" checked onchange/);
  }
});


test('stalled update status fetch releases the controls and permits retry', async () => {
  const f = fixture();
  const initial = f.context.loadUpdateStatus(false);
  const timer = [...f.timers.values()][0];
  assert.equal(timer.delay, 30000);
  assert.equal(f.calls[0].args[3].aborted, false);
  timer.callback(); await initial;
  assert.equal(f.calls[0].args[3].aborted, true);
  assert.equal(f.timers.size, 0);
  assert.equal(f.box.dataset.state, 'error');
  const retry = f.context.loadUpdateStatus(true); f.reply(1); await retry;
  assert.equal(f.box.dataset.state, 'new');
  assert.equal(f.timers.size, 0);
});

test('stalled update response body preserves the last usable status', async () => {
  const f = fixture(); await f.start();
  const check = f.context.loadUpdateStatus(true);
  const signal = f.calls[1].args[3];
  f.calls[1].resolve({ ok: true, json: () => new Promise((resolve, reject) => {
    signal.addEventListener('abort', () => reject(new Error('aborted')), { once: true });
  }) });
  await new Promise(setImmediate);
  [...f.timers.values()][0].callback(); await check;
  assert.equal(f.timers.size, 0);
  assert.equal(f.box.dataset.state, 'new');
  assert.doesNotMatch(f.box.innerHTML, / disabled/);
  const retry = f.context.loadUpdateStatus(true); f.reply(2); await retry;
  assert.equal(f.timers.size, 0);
});


test('uncooperative update fetch releases the initial check and ignores late status', async () => {
  const f = fixture({ ignoreAbort: true });
  const initial = f.context.loadUpdateStatus(false);
  [...f.timers.values()][0].callback();
  await new Promise(setImmediate);
  assert.equal(f.box.dataset.state, 'error');
  await initial;
  assert.equal(f.timers.size, 0);
  const retry = f.context.loadUpdateStatus(true);
  f.reply(1, { ...status, checkEnabled: false }); await retry;
  f.reply(0); await new Promise(setImmediate);
  assert.match(f.box.innerHTML, /type="checkbox"  onchange/);
});

test('uncooperative update decoder cannot overwrite a successful settings write', async () => {
  const f = fixture(); await f.start();
  let finish;
  const check = f.context.loadUpdateStatus(true);
  f.calls[1].resolve({ ok: true, json: () => new Promise(resolve => { finish = resolve; }) });
  await new Promise(setImmediate);
  [...f.timers.values()][0].callback();
  await new Promise(setImmediate);
  assert.doesNotMatch(f.box.innerHTML, / disabled/);
  await check;
  const save = f.context.setAutoUpdateCheck(false);
  f.reply(2, { ...status, checkEnabled: false }); await save;
  finish(status); await new Promise(setImmediate);
  assert.match(f.box.innerHTML, /type="checkbox"  onchange/);
  assert.equal(f.timers.size, 0);
});

test('late update error decoding cannot notify after a newer successful check', async () => {
  const f = fixture(); await f.start();
  let finish;
  f.context.I18n.responseError = () => new Promise(resolve => { finish = resolve; });
  const check = f.context.loadUpdateStatus(true);
  f.calls[1].resolve({ ok: false }); await new Promise(setImmediate);
  [...f.timers.values()][0].callback(); await new Promise(setImmediate);
  assert.doesNotMatch(f.box.innerHTML, / disabled/);
  await check;
  const retry = f.context.loadUpdateStatus(true); f.reply(2); await retry;
  const before = f.toasts.length;
  finish('obsolete error'); await new Promise(setImmediate);
  assert.equal(f.toasts.length, before);
  assert.equal(f.timers.size, 0);
});

test('stalled settings transport leaves preferences unknown until an explicit status check', async () => {
  const f = fixture({ ignoreAbort: true }); await f.start();
  const save = f.context.setAutoUpdateCheck(false);
  const timer = [...f.timers.values()][0];
  assert.equal(timer?.delay, 30000);
  const signal = f.calls[1].args[3];
  assert.equal(signal.aborted, false);
  timer.callback(); await save;
  assert.equal(signal.aborted, true);
  assert.equal(f.timers.size, 0);
  assert.equal(f.box.dataset.state, 'error');
  assert.doesNotMatch(f.box.innerHTML, /type="checkbox"/);
  assert.match(f.box.innerHTML, /loadUpdateStatus\(true\)/);
  assert.deepEqual(f.toasts, [['toast.connectionError', true]]);
  await f.context.setAutoUpdateCheck(true);
  await f.context.dismissUpdate();
  assert.equal(f.calls.length, 2, 'unknown preference must not be written again');
  const retry = f.context.loadUpdateStatus(true);
  f.reply(2, { ...status, checkEnabled: false }); await retry;
  f.reply(1, status); await new Promise(setImmediate);
  assert.match(f.box.innerHTML, /type="checkbox"  onchange/);
  assert.equal(f.toasts.length, 1);
  assert.equal(f.timers.size, 0);
});

test('stalled settings decoders cannot publish a late status or error after recovery', async () => {
  for (const ok of [true, false]) {
    const f = fixture(); await f.start();
    let finish;
    const stalled = () => new Promise(resolve => { finish = resolve; });
    if (!ok) f.context.I18n.responseError = stalled;
    const save = f.context.dismissUpdate();
    f.calls[1].resolve(ok ? { ok, json: stalled } : { ok });
    await new Promise(setImmediate);
    assert.equal(typeof finish, 'function');
    const timer = [...f.timers.values()][0];
    assert.equal(timer?.delay, 30000);
    timer.callback(); await save;
    assert.equal(f.box.dataset.state, 'error');
    assert.equal(f.timers.size, 0);
    const retry = f.context.loadUpdateStatus(true);
    f.reply(2, { ...status, dismissed: status.latest.version }); await retry;
    const markup = f.box.innerHTML;
    assert.doesNotMatch(markup, /dismissUpdate\(\)/);
    finish(ok ? status : 'obsolete error'); await new Promise(setImmediate);
    assert.equal(f.box.innerHTML, markup);
    assert.equal(f.toasts.length, 1);
    assert.equal(f.timers.size, 0);
  }
});


test('lost settings response or server failure requires explicit recovery without replay', async () => {
  for (const response of [null, { ok: false, status: 500 },
    { ok: true, json: async () => { throw new SyntaxError('invalid JSON'); } }]) {
    const f = fixture(); await f.start();
    const save = f.context.setAutoUpdateCheck(false);
    f.calls[1].resolve(response); await save;
    assert.equal(f.box.dataset.state, 'error');
    assert.doesNotMatch(f.box.innerHTML, /type="checkbox"/);
    assert.match(f.box.innerHTML, /loadUpdateStatus\(true\)/);
    await f.context.setAutoUpdateCheck(false);
    await f.context.dismissUpdate();
    assert.equal(f.calls.length, 2);
    assert.equal(f.timers.size, 0);
    const retry = f.context.loadUpdateStatus(true);
    f.reply(2, { ...status, checkEnabled: false }); await retry;
    assert.match(f.box.innerHTML, /type="checkbox"  onchange/);
    assert.equal(f.timers.size, 0);
  }
});

test('manual check timeouts notify once while preserving cached status', async () => {
  for (const phase of ['transport', 'success', 'error']) {
    const f = fixture({ ignoreAbort: true }); await f.start();
    let finish;
    const stalled = () => new Promise(resolve => { finish = resolve; });
    const check = f.context.loadUpdateStatus(true);
    if (phase === 'success') f.calls[1].resolve({ ok: true, json: stalled });
    if (phase === 'error') {
      f.context.I18n.responseError = stalled;
      f.calls[1].resolve({ ok: false });
    }
    await new Promise(setImmediate);
    [...f.timers.values()][0].callback(); await check;
    assert.deepEqual(f.toasts, [['toast.connectionError', true]], phase);
    assert.equal(f.box.dataset.state, 'new');
    assert.doesNotMatch(f.box.innerHTML, / disabled/);
    assert.equal(f.timers.size, 0);
    const retry = f.context.loadUpdateStatus(true);
    f.reply(2, { ...status, checkEnabled: false }); await retry;
    if (phase === 'transport') f.reply(1);
    else finish(phase === 'success' ? status : 'obsolete error');
    await new Promise(setImmediate);
    assert.equal(f.toasts.length, 1);
    assert.match(f.box.innerHTML, /type="checkbox"  onchange/);
    assert.equal(f.timers.size, 0);
  }
});

test('automatic check timeout does not interrupt the user with a toast', async () => {
  const f = fixture({ ignoreAbort: true }); await f.start();
  const check = f.context.loadUpdateStatus(false);
  [...f.timers.values()][0].callback(); await check;
  assert.equal(f.box.dataset.state, 'new');
  assert.deepEqual(f.toasts, []);
  assert.equal(f.timers.size, 0);
});

test('failed upstream checks disclose errors without discarding cached update actions', async () => {
  for (const [error, message] of [['offline', 'update.error'], ['ratelimit', 'update.rateLimit'], ['github', 'update.error']]) {
    const f = fixture(); await f.start();
    const check = f.context.loadUpdateStatus(true);
    f.reply(1, { ...status, error }); await check;
    assert.equal(f.box.dataset.state, 'new');
    assert.match(f.box.innerHTML, /update.available/);
    assert.ok(f.box.innerHTML.includes(message));
    assert.match(f.box.innerHTML, /update.download/);
    assert.match(f.box.innerHTML, /dismissUpdate\(\)/);
    const retry = f.context.loadUpdateStatus(true); f.reply(2); await retry;
    assert.ok(!f.box.innerHTML.includes(message));
  }
});

test('development-build notice retains cached release information and discloses failed upstream checks', async () => {
  const f = fixture();
  const check = f.context.loadUpdateStatus(false);
  f.reply(0, { ...status, devBuild: true, updateAvailable: false, error: 'ratelimit' }); await check;
  assert.equal(f.box.dataset.state, 'dev');
  assert.match(f.box.innerHTML, /update.devBuild/);
  assert.match(f.box.innerHTML, /update.latestIs/);
  assert.match(f.box.innerHTML, /update.rateLimit/);
  assert.doesNotMatch(f.box.innerHTML, /update.download/);
});

test('failed status refresh visibly distinguishes cached information until recovery', async () => {
  for (const response of [null, { ok: false }, { ok: true, json: async () => null }]) {
    const f = fixture(); await f.start();
    const check = f.context.loadUpdateStatus(true);
    f.calls[1].resolve(response); await check;
    assert.equal(f.box.dataset.state, 'new');
    assert.match(f.box.innerHTML, /toast.connectionError/);
    assert.match(f.box.innerHTML, /update.download/);
    assert.match(f.box.innerHTML, /type="checkbox" checked onchange/);
    const retry = f.context.loadUpdateStatus(true);
    assert.doesNotMatch(f.box.innerHTML, /toast.connectionError/);
    f.reply(2); await retry;
    assert.doesNotMatch(f.box.innerHTML, /toast.connectionError/);
  }
});

test('cached status refresh timeout is disclosed even for quiet automatic checks', async () => {
  const f = fixture({ ignoreAbort: true }); await f.start();
  const check = f.context.loadUpdateStatus(false);
  [...f.timers.values()][0].callback(); await check;
  assert.match(f.box.innerHTML, /toast.connectionError/);
  assert.deepEqual(f.toasts, []);
  const save = f.context.setAutoUpdateCheck(false);
  f.reply(2, { ...status, checkEnabled: false }); await save;
  assert.doesNotMatch(f.box.innerHTML, /toast.connectionError/);
  f.reply(1); await new Promise(setImmediate);
  assert.match(f.box.innerHTML, /type="checkbox"  onchange/);
});
