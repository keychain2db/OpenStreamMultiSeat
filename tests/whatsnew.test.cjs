const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/whatsnew.js'), 'utf8');
const settle = () => new Promise(resolve => setImmediate(resolve));
const response = version => ({ ok: true, json: async () => ({ whatsNewDismissed: version }) });

function fixture() {
  const listeners = new Map(), timers = new Map(), requests = [], classes = new Set();
  let stored, nextTimer = 0, opens = 0;
  const location = { hash: '' };
  const context = vm.createContext({
    AbortController, location, I18n: { ready: Promise.resolve(true) },
    localStorage: { getItem: () => stored, setItem: (_, value) => { stored = value; } },
    byId: () => ({ classList: { add: name => classes.add(name), remove: name => classes.delete(name) } }),
    document: { addEventListener: (name, fn) => listeners.set(name, fn), querySelector: () => null },
    window: { addEventListener() {} }, hide() {},
    setTimeout(fn, ms) { timers.set(++nextTimer, { fn, ms }); return nextTimer; },
    clearTimeout(id) { timers.delete(id); },
    fetch(url, options) {
      assert.equal(url, '/api/settings');
      return new Promise(resolve => requests.push({ resolve, signal: options.signal }));
    },
    openFixture() { opens++; },
  });
  vm.runInContext(source + '\nopenWhatsNew = openFixture;', context);
  return { requests, classes, location, opens: () => opens, stored: () => stored,
    start: () => listeners.get('DOMContentLoaded')(),
    close: () => vm.runInContext('closeWhatsNew()', context),
    hasTimer: ms => [...timers.values()].some(t => t.ms === ms),
    fire(ms) {
      const entry = [...timers].find(([, t]) => t.ms === ms);
      assert.ok(entry, `expected ${ms}ms timer`);
      timers.delete(entry[0]); entry[1].fn();
    },
    timerCount: () => timers.size,
  };
}

test('release notes lookup expires even when fetch ignores cancellation', async () => {
  const f = fixture(), pending = f.start(); await settle();
  assert.equal(f.requests.length, 1);
  f.fire(8000); await pending;
  assert.equal(f.requests[0].signal.aborted, true);
  f.fire(700); assert.equal(f.opens(), 1);
  f.requests[0].resolve(response('2.1')); await settle();
  assert.equal(f.stored(), undefined);
  assert.equal(f.timerCount(), 0);
});

test('release notes lookup deadline also covers stalled JSON decoding', async () => {
  const f = fixture(), pending = f.start(); await settle();
  let finish;
  f.requests[0].resolve({ ok: true, json: () => new Promise(resolve => { finish = resolve; }) });
  await settle(); assert.equal(typeof finish, 'function');
  f.fire(8000); await pending;
  f.fire(700); assert.equal(f.opens(), 1);
  finish({ whatsNewDismissed: '2.1' }); await settle();
  assert.equal(f.stored(), undefined); assert.equal(f.timerCount(), 0);
});

test('closing release notes while server lookup is pending prevents automatic reopening', async () => {
  const f = fixture(), pending = f.start(); await settle();
  f.close(); f.requests[0].resolve(response('old')); await pending;
  assert.equal(f.hasTimer(700), false);
  assert.equal(f.classes.has('wn-badge-new'), false);
  assert.equal(f.opens(), 0);
});

test('automatic prompt rechecks local dismissal and guide navigation before opening', async () => {
  for (const action of [f => f.close(), f => { f.location.hash = '#guide'; }]) {
    const f = fixture(), pending = f.start(); await settle();
    f.requests[0].resolve(response('old')); await pending;
    action(f); f.fire(700);
    assert.equal(f.opens(), 0); assert.equal(f.timerCount(), 0);
  }
});

test('server dismissal and explicit release-notes link retain existing behavior', async () => {
  const f = fixture(), pending = f.start(); await settle();
  f.requests[0].resolve(response('2.1')); await pending;
  assert.equal(f.stored(), '2.1'); assert.equal(f.timerCount(), 0);
  assert.equal(f.opens(), 0);
  const linked = fixture(); linked.location.hash = '#whatsnew'; await linked.start();
  assert.equal(linked.opens(), 1); assert.equal(linked.requests.length, 0);
});
