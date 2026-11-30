const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/theme.js'), 'utf8');

function fixture(hidden = false, getContext = () => ({}), appearance = {}) {
  const timers = new Map(), listeners = new Map(), windowListeners = new Map();
  const canvases = new Set();
  const storage = new Map([['openstreamms.theme', 'matrix']]);
  let nextTimer = 0, accentWrites = 0;
  const accentProperties = new Map();
  const document = {
    hidden, documentElement: { dataset: {}, style: {
      setProperty(name, value) { accentWrites++; accentProperties.set(name, value); },
      removeProperty(name) { accentWrites++; accentProperties.delete(name); },
    } },
    body: { prepend: canvas => canvases.add(canvas) },
    head: { appendChild() {} }, querySelector: () => null,
    createElement(tag) {
      if (tag !== 'canvas') return {};
      const canvas = { setAttribute() {}, getContext, remove: () => canvases.delete(canvas) };
      return canvas;
    },
    addEventListener: (type, fn) => listeners.set(type, fn),
    dispatchEvent() {},
  };
  const context = vm.createContext({ document, innerWidth: 800, innerHeight: 600,
    localStorage: { getItem: k => storage.get(k), setItem: (k, v) => storage.set(k, v) },
    getComputedStyle: () => ({ backgroundColor: '#000' }),
    addEventListener: (type, fn) => windowListeners.set(type, fn),
    removeEventListener: (type, fn) => { assert.equal(windowListeners.get(type), fn); windowListeners.delete(type); },
    setInterval: (fn, ms) => { assert.equal(ms, 50); timers.set(++nextTimer, fn); return nextTimer; },
    clearInterval: id => { assert.ok(timers.delete(id)); },
    ...appearance,
  });
  context.window = context;
  vm.runInContext(source, context);
  function visibility(value) { document.hidden = value; listeners.get('visibilitychange')(); }
  function check(active) {
    assert.equal(timers.size, Number(active));
    assert.equal(canvases.size, Number(active));
    assert.equal(windowListeners.has('resize'), active);
  }
  return { theme: context.Theme, visibility, check, document, accentProperties, accentWrites: () => accentWrites,
    storageChange(key, value) { storage.set(key, value); windowListeners.get('storage')({ key }); },
  };
}

test('Matrix theme releases timer, canvas and resize listener while hidden', () => {
  const f = fixture(); f.check(true);
  f.visibility(true); f.check(false);
  f.visibility(true); f.check(false);
  f.visibility(false); f.check(true);
  f.visibility(false); f.check(true);
  f.theme.setTheme('dark'); f.check(false);
});

test('initially hidden page and hidden theme changes defer Matrix effects', () => {
  const f = fixture(true); f.check(false);
  f.theme.setTheme('dark'); f.theme.setTheme('matrix'); f.check(false);
  f.visibility(false); f.check(true);
});

test('automatic reduced effects during streaming prevent hidden-tab restart', () => {
  const f = fixture(); f.check(true);
  f.visibility(true); f.theme.setBusy(true); f.check(false);
  f.visibility(false); f.check(false);
  f.theme.setBusy(false); f.check(true);
  f.theme.setEffects('reduced'); f.check(false);
  f.visibility(true); f.visibility(false); f.check(false);
  f.theme.setEffects('full'); f.check(true);
});


test('unavailable Canvas 2D keeps the static Matrix theme without allocating animation resources', () => {
  for (const getContext of [() => null, () => { throw new Error('Canvas unavailable'); }]) {
    const f = fixture(false, getContext);
    assert.equal(f.document.documentElement.dataset.theme, 'matrix');
    f.check(false);
    f.visibility(true); f.visibility(false); f.check(false);
    f.theme.setTheme('dark'); f.theme.setTheme('matrix'); f.check(false);
  }
});

test('Matrix effects can recover when Canvas 2D becomes available', () => {
  let available = false;
  const f = fixture(false, () => available ? {} : null);
  f.check(false);
  available = true;
  f.visibility(true); f.visibility(false); f.check(true);
  f.theme.setTheme('dark'); f.check(false);
});

function appearanceFixture(cooperative = true) {
  const requests = [], deadlines = new Map();
  let nextDeadline = 0;
  const f = fixture(false, () => ({}), {
    AbortController,
    CustomEvent: class {},
    setTimeout(fn, ms) { assert.equal(ms, 8000); deadlines.set(++nextDeadline, fn); return nextDeadline; },
    clearTimeout(id) { assert.ok(deadlines.delete(id)); },
    fetch(url, options) {
      return new Promise((resolve, reject) => {
        if (cooperative) options.signal.addEventListener('abort', () => reject(new Error('Aborted')), { once: true });
        requests.push({ url, options, resolve });
      });
    },
  });
  return { ...f, requests, deadlines, expire() { assert.equal(deadlines.size, 1); [...deadlines.values()][0](); } };
}

test('stalled Windows appearance request expires and a subsequent refresh can recover', async () => {
  const f = appearanceFixture();
  const first = f.theme.refreshWindows(true);
  assert.equal(f.theme.refreshWindows(true), first);
  await Promise.resolve();
  assert.equal(f.requests.length, 1);
  f.expire(); await first;
  assert.equal(f.requests[0].options.signal.aborted, true);
  assert.equal(f.deadlines.size, 0);
  const retry = f.theme.refreshWindows(true);
  await Promise.resolve();
  assert.equal(f.requests.length, 2);
  f.requests[1].resolve({ ok: true, json: async () => ({ accent: '#123456', lightTheme: true }) });
  await retry;
  assert.equal(f.theme.windows.accent, '#123456');
  assert.equal(f.theme.windows.light, true);
  assert.equal(f.deadlines.size, 0);
  assert.equal(f.requests[1].options.signal.aborted, false);
});

test('Windows appearance deadline includes body decoding and retains the last usable appearance', async () => {
  const f = appearanceFixture();
  const first = f.theme.refreshWindows(true);
  await Promise.resolve();
  f.requests[0].resolve({ ok: true, json: async () => ({ accent: '#abcdef', lightTheme: false }) });
  await first;
  const stalled = f.theme.refreshWindows(true);
  await Promise.resolve();
  const signal = f.requests[1].options.signal;
  let markReading;
  const reading = new Promise(resolve => { markReading = resolve; });
  f.requests[1].resolve({ ok: true, json: () => new Promise((resolve, reject) => {
    markReading();
    signal.addEventListener('abort', () => reject(new Error('Aborted')), { once: true });
  }) });
  await reading;
  f.expire(); await stalled;
  assert.equal(f.theme.windows.accent, '#abcdef');
  assert.equal(f.theme.windows.light, false);
  assert.equal(f.deadlines.size, 0);
});


test('invalid Windows appearance payloads preserve the last usable appearance', async () => {
  const f = appearanceFixture();
  async function refresh(payload) {
    const request = f.theme.refreshWindows(true);
    await Promise.resolve();
    f.requests.at(-1).resolve({ ok: true, json: async () => payload });
    await request;
    assert.equal(f.deadlines.size, 0);
  }
  await refresh({ accent: '#123456', lightTheme: true });
  for (const invalid of [null, [], {}, true, 'invalid', { accent: '#abcdef' },
    { lightTheme: false }, { accent: 'bad', lightTheme: false },
    { accent: '#abcdef', lightTheme: 'false' }]) {
    await refresh(invalid);
    assert.equal(f.theme.windows.accent, '#123456');
    assert.equal(f.theme.windows.light, true);
  }
  // Both fields are nullable in WindowsAppearanceResponse; a valid null
  // response intentionally clears the cached Windows appearance.
  await refresh({ accent: null, lightTheme: null });
  assert.equal(f.theme.windows.accent, null);
  assert.equal(f.theme.windows.light, null);
});


test('appearance fetch ignoring cancellation releases the refresh slot and cannot publish late data', async () => {
  const f = appearanceFixture(false);
  const stalled = f.theme.refreshWindows(true);
  await Promise.resolve();
  let settled = false; stalled.then(() => { settled = true; });
  f.expire();
  await new Promise(setImmediate);
  assert.equal(settled, true);
  await stalled;
  assert.equal(f.requests[0].options.signal.aborted, true);
  assert.equal(f.deadlines.size, 0);
  const retry = f.theme.refreshWindows(true);
  await Promise.resolve();
  assert.equal(f.requests.length, 2);
  f.requests[1].resolve({ ok: true, json: async () => ({ accent: '#123456', lightTheme: true }) });
  await retry;
  let decoded = false;
  f.requests[0].resolve({ ok: true, json: async () => { decoded = true; return { accent: '#abcdef', lightTheme: false }; } });
  await new Promise(setImmediate);
  assert.equal(decoded, false);
  assert.equal(f.theme.windows.accent, '#123456');
  assert.equal(f.theme.windows.light, true);
  assert.equal(f.deadlines.size, 0);
});

test('appearance body ignoring cancellation cannot overwrite a successful retry', async () => {
  const f = appearanceFixture(false);
  const first = f.theme.refreshWindows(true);
  await Promise.resolve();
  f.requests[0].resolve({ ok: true, json: async () => ({ accent: '#111111', lightTheme: false }) });
  await first;
  const stalled = f.theme.refreshWindows(true);
  await Promise.resolve();
  let finishBody, markReading;
  const reading = new Promise(resolve => { markReading = resolve; });
  f.requests[1].resolve({ ok: true, json: () => new Promise(resolve => { finishBody = resolve; markReading(); }) });
  await reading;
  let settled = false; stalled.then(() => { settled = true; });
  f.expire();
  await new Promise(setImmediate);
  assert.equal(settled, true);
  await stalled;
  assert.equal(f.theme.windows.accent, '#111111');
  assert.equal(f.deadlines.size, 0);
  const retry = f.theme.refreshWindows(true);
  await Promise.resolve();
  f.requests[2].resolve({ ok: true, json: async () => ({ accent: '#222222', lightTheme: true }) });
  await retry;
  finishBody({ accent: '#333333', lightTheme: false });
  await new Promise(setImmediate);
  assert.equal(f.theme.windows.accent, '#222222');
  assert.equal(f.theme.windows.light, true);
  assert.equal(f.deadlines.size, 0);
});


test('Windows theme selected in another tab refreshes appearance without waiting for visibility changes', async () => {
  const f = appearanceFixture();
  f.storageChange('openstreamms.theme', 'windows');
  assert.equal(f.theme.theme, 'windows');
  await Promise.resolve();
  assert.equal(f.requests.length, 1);
  const pending = f.theme.refreshWindows();
  f.storageChange('openstreamms.effects', 'reduced');
  assert.equal(f.theme.effects, 'reduced');
  await Promise.resolve();
  assert.equal(f.requests.length, 1);
  f.requests[0].resolve({ ok: true, json: async () => ({ accent: '#123456', lightTheme: true }) });
  await pending;
  assert.equal(f.theme.windows.accent, '#123456');
  assert.equal(f.document.documentElement.dataset.theme, 'light');
  assert.equal(f.deadlines.size, 0);
  f.storageChange('openstreamms.theme', 'dark');
  await Promise.resolve();
  assert.equal(f.requests.length, 1);
  assert.equal(f.document.documentElement.dataset.theme, 'dark');
});


test('unchanged HUD theme previews avoid redundant accent writes while changed appearance is applied', () => {
  const f = fixture();
  const appearance = { accent: '#224466', light: false };
  const initial = f.accentWrites();
  for (let i = 0; i < 30; i++) f.theme.preview('windows', { ...appearance });
  assert.equal(f.accentWrites() - initial, 9);
  assert.equal(f.document.documentElement.dataset.accent, 'windows');
  const dark = f.accentProperties.get('--accent-text');
  f.theme.preview('windows', { ...appearance, light: true });
  assert.equal(f.accentWrites() - initial, 18);
  assert.equal(f.document.documentElement.dataset.theme, 'light');
  assert.notEqual(f.accentProperties.get('--accent-text'), dark);
  const light = f.accentProperties.get('--accent-text');
  f.theme.preview('windows', { accent: '#aa4422', light: true });
  assert.equal(f.accentWrites() - initial, 27);
  assert.notEqual(f.accentProperties.get('--accent-text'), light);
  f.theme.preview('windows', { accent: null, light: true });
  assert.equal(f.accentProperties.size, 0);
  assert.equal(f.document.documentElement.dataset.accent, 'windows');
  f.theme.preview('dark');
  assert.equal(f.document.documentElement.dataset.accent, undefined);
  const cleared = f.accentWrites();
  f.theme.preview('light');
  assert.equal(f.accentWrites(), cleared);
  f.theme.preview('windows', appearance);
  assert.equal(f.accentProperties.size, 9);
  assert.equal(f.accentProperties.get('--accent-text'), dark);
});
