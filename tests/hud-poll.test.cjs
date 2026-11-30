const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/hud.js'), 'utf8');
const settle = () => new Promise(resolve => setImmediate(resolve));
const response = value => ({ ok: true, json: async () => value });

function fixture(realRender = false) {
  const requests = [], renders = [], timers = new Map(), intervals = new Map(), nodes = new Map();
  const listeners = new Map();
  let message, ready, nextId = 0;
  const document = {
    getElementById(id) {
      if (!nodes.has(id)) nodes.set(id, { style: {}, innerHTML: '', addEventListener() {}, contains: () => false });
      return nodes.get(id);
    },
    querySelectorAll: () => [], addEventListener() {}, activeElement: {},
  };
  const context = vm.createContext({
    document, AbortController, I18n: { ready: new Promise(resolve => { ready = resolve; }) },
    t: key => key,
    window: { chrome: { webview: { addEventListener: (_, fn) => { message = fn; } } },
      addEventListener: (name, fn) => listeners.set(name, fn) },
    setInterval(fn, ms) { intervals.set(++nextId, { fn, ms }); return nextId; },
    clearInterval(id) { intervals.delete(id); },
    setTimeout(fn, ms) { timers.set(++nextId, { fn, ms }); return nextId; },
    clearTimeout(id) { timers.delete(id); },
    fetch(url, options) {
      assert.equal(url, '/api/hud');
      assert.equal(options.method, undefined);
      return new Promise((resolve, reject) => requests.push({ resolve, reject, signal: options.signal }));
    },
    record: value => renders.push(value),
  });
  vm.runInContext(source + (realRender ? '' : '\nrender = record;'), context);
  return { requests, renders, timers, intervals, ready,
    host: type => message({ data: { type } }),
    tick: () => [...intervals.values()].forEach(({ fn }) => fn()),
    language: () => listeners.get('langchange')?.(),
    error: () => document.getElementById('hud-list').innerHTML,
    meters: () => document.getElementById('hud-pc').innerHTML,
    node: id => document.getElementById(id),
    expire() {
      const item = [...timers].find(([, timer]) => timer.ms === 8000);
      assert.ok(item, 'expected HUD read deadline');
      timers.delete(item[0]); item[1].fn();
    },
  };
}

async function started() {
  const f = fixture(); f.ready(true); await settle(); return f;
}

test('HUD polling and language refresh share one active read', async () => {
  const f = await started();
  f.tick(); f.language(); f.tick();
  assert.equal(f.requests.length, 1);
  f.requests[0].resolve(response('first')); await settle();
  assert.deepEqual(f.renders, ['first']);
  f.tick(); assert.equal(f.requests.length, 2);
  f.requests[1].resolve(response('second')); await settle();
  assert.deepEqual(f.renders, ['first', 'second']);
  assert.equal(f.timers.size, 0);
});

test('closing the HUD retires old results and reopening starts a new read', async () => {
  const f = await started();
  f.host('close'); await settle();
  assert.equal(f.requests[0].signal?.aborted, true);
  assert.equal(f.intervals.size, 0); assert.equal(f.timers.size, 0);
  f.language(); assert.equal(f.requests.length, 1);
  f.host('open'); assert.equal(f.requests.length, 2);
  f.requests[1].resolve(response('new')); await settle();
  f.requests[0].resolve(response('old')); await settle();
  assert.deepEqual(f.renders, ['new']); assert.equal(f.error(), '');
});

test('close during localization initialization does not restart polling', async () => {
  const f = fixture(); f.host('close'); f.ready(true); await settle();
  f.language(); assert.equal(f.requests.length, 0); assert.equal(f.intervals.size, 0);
  f.host('open'); assert.equal(f.requests.length, 1); assert.equal(f.intervals.size, 1);
});

test('HUD read deadline retires cancellation-insensitive transport and permits retry', async () => {
  const f = await started(); f.expire(); await settle();
  assert.equal(f.requests[0].signal?.aborted, true);
  assert.match(f.error(), /hud\.error/);
  f.tick(); assert.equal(f.requests.length, 2);
  f.requests[1].resolve(response('recovered')); await settle();
  f.requests[0].resolve(response('late')); await settle();
  assert.deepEqual(f.renders, ['recovered']); assert.equal(f.timers.size, 0);
});

test('HUD deadline also bounds response decoding; late failure cannot repaint after close', async () => {
  const f = await started(); let reject;
  f.requests[0].resolve({ ok: true, json: () => new Promise((_, fail) => { reject = fail; }) });
  await settle(); assert.equal(typeof reject, 'function');
  f.expire(); await settle(); assert.match(f.error(), /hud\.error/);
  f.tick(); f.requests[1].resolve(response('recovered')); await settle();
  f.host('close'); f.host('open'); f.host('close'); await settle();
  const before = f.error();
  reject(new Error('late decoding failure')); f.requests[2].reject(new Error('late network failure')); await settle();
  assert.equal(f.error(), before); assert.deepEqual(f.renders, ['recovered']);
  assert.equal(f.timers.size, 0);
});

const validTelemetry = { pc: { cpu: 25, gpu: 40, gpuEncode: 10, memUsedGb: 8, memTotalGb: 16 }, sessions: [] };

function assertUnavailable(f) {
  assert.equal((f.meters().match(/<b>—<\/b>/g) || []).length, 4);
  assert.match(f.error(), /hud\.error/);
}

test('HUD failed reads mark system meters unavailable and recovery restores readings', async () => {
  const f = fixture(true); f.ready(true); await settle();
  f.requests[0].resolve(response(validTelemetry)); await settle();
  assert.match(f.meters(), /<b>25%<\/b>/);
  f.tick(); f.requests[1].reject(new Error('fixture transport failure')); await settle();
  assertUnavailable(f);
  f.tick(); f.requests[2].resolve(response(validTelemetry)); await settle();
  assert.match(f.meters(), /<b>25%<\/b>/);
  assert.doesNotMatch(f.error(), /hud\.error/);
  f.tick(); f.requests[3].resolve({ ok: true, json: async () => { throw new Error('fixture decoding failure'); } }); await settle();
  assertUnavailable(f);
});

test('HUD deadline clears stale meters without allowing a retired read to clear recovered readings', async () => {
  const f = fixture(true); f.ready(true); await settle();
  f.requests[0].resolve(response(validTelemetry)); await settle();
  f.tick(); f.expire(); await settle(); assertUnavailable(f);
  f.tick(); f.requests[2].resolve(response(validTelemetry)); await settle();
  const recovered = f.meters(); assert.match(recovered, /<b>25%<\/b>/);
  f.requests[1].reject(new Error('late fixture failure')); await settle();
  assert.equal(f.meters(), recovered);
  assert.doesNotMatch(f.error(), /hud\.error/);
});

test('HUD restores identical session markup after a failed read', async () => {
  const f = fixture(true); f.ready(true); await settle();
  const snapshot = { ...validTelemetry, sessions: [{ id: 'fixture', name: 'Fixture', devices: [] }] };
  f.requests[0].resolve(response(snapshot)); await settle();
  const initial = f.error(); assert.match(initial, /Fixture/);
  f.tick(); f.requests[1].reject(new Error('fixture failure')); await settle();
  assertUnavailable(f);
  f.tick(); f.requests[2].resolve(response(snapshot)); await settle();
  assert.equal(f.error(), initial);
});


test('HUD clears stale identity and hides snapshot-dependent controls on a failed read', async () => {
  const f = fixture(true); f.ready(true); await settle();
  const snapshot = { ...validTelemetry, powerAllowed: true, restartBlocked: null,
    sessions: [{ id: 'fixture', name: 'Fixture', isMine: true, devices: [] }] };
  f.requests[0].resolve(response(snapshot)); await settle();
  assert.match(f.node('hud-me').innerHTML, /Fixture/);
  assert.equal(f.node('hud-power').hidden, false);
  assert.equal(f.node('hud-restart-session').hidden, false);
  // An already displayed pending operation remains independently cancellable.
  f.node('hud-pending').hidden = false;
  f.node('hud-cancel').hidden = false;
  f.tick(); f.requests[1].reject(new Error('fixture failure')); await settle();
  assertUnavailable(f);
  assert.equal(f.node('hud-me').innerHTML, '');
  assert.equal(f.node('hud-power').hidden, true);
  assert.equal(f.node('hud-restart-session').hidden, true);
  assert.equal(f.node('hud-restart-note').hidden, true);
  assert.equal(f.node('hud-pending').hidden, false);
  assert.equal(f.node('hud-cancel').hidden, false);
  f.tick(); f.requests[2].resolve(response(snapshot)); await settle();
  assert.match(f.node('hud-me').innerHTML, /Fixture/);
  assert.equal(f.node('hud-power').hidden, false);
  assert.equal(f.node('hud-restart-session').hidden, false);
  f.tick(); f.requests[3].resolve(response({ ...snapshot, restartBlocked: 'seat', restartBlockedBy: 'Fixture' })); await settle();
  assert.equal(f.node('hud-restart-note').hidden, false);
  f.tick(); f.requests[4].resolve({ ok: true, json: async () => { throw new Error('fixture decoding failure'); } }); await settle();
  assertUnavailable(f);
  assert.equal(f.node('hud-restart-note').hidden, true);
  assert.equal(f.node('hud-restart-note').textContent, '');
});
