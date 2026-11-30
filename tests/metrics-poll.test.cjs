const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/insights.js'), 'utf8');

function fixture(hidden = false, abortAware = true) {
  const requests = [], deadlines = new Map(), listeners = new Map();
  let tick, paints = 0, timerId = 0, now = 0;
  const document = { hidden, addEventListener: (name, fn) => listeners.set(name, fn) };
  const ctx = vm.createContext({
    document, AbortController, performance: { now: () => now },
    esc: value => String(value), uiIcon: () => '', t: (key, params) => key === 'metrics.ramValue' ? `${params.used}/${params.total}` : key,
    addEventListener() {},
    whenVisible: fn => () => { if (!document.hidden) return fn(); },
    setInterval(fn, ms) { assert.equal(ms, 2000); tick = fn; return 1; },
    setTimeout(fn, ms) { assert.equal(ms, 8000); deadlines.set(++timerId, fn); return timerId; },
    clearTimeout(id) { assert.ok(deadlines.delete(id)); },
    api(method, url, body, signal) {
      assert.equal(method, 'GET'); assert.equal(url, '/api/metrics'); assert.equal(body, undefined);
      return new Promise((resolve, reject) => {
        requests.push({ resolve, signal });
        if (abortAware) signal?.addEventListener('abort', () => reject(new Error('Aborted')), { once: true });
      });
    },
  });
  ctx.window = ctx;
  const metrics = vm.runInContext(source + '\nMetrics;', ctx);
  metrics.paint = () => paints++;
  return { metrics, document, requests, deadlines, tick: () => tick(), paints: () => paints,
    advance(ms) { now += ms; },
    strip: () => vm.runInContext('resStripHtml()', ctx),
    card: id => vm.runInContext(`metricsInner({ id: ${JSON.stringify(id)} })`, ctx),
    spark: values => vm.runInContext(`sparkline(${JSON.stringify(values)}, 'spark-cpu')`, ctx),
    sparkRaw: values => {
      ctx.sparkValues = values;
      return vm.runInContext("sparkline(sparkValues, 'spark-cpu')", ctx);
    },
    visible() { document.hidden = false; listeners.get('visibilitychange')(); },
    hide() { document.hidden = true; listeners.get('visibilitychange')(); },
    expire() { assert.equal(deadlines.size, 1); [...deadlines.values()][0](); } };
}
const sample = cpu => ({ cpu, gpu: null, gpuEncode: null, memUsedGb: 1, memTotalGb: 2, sessions: {} });
const response = value => ({ ok: true, json: async () => value });
const settle = () => new Promise(resolve => setImmediate(resolve));

test('metrics timer and visibility refresh share a single in-flight sample', async () => {
  const f = fixture(); f.metrics.start(); f.metrics.start();
  f.tick(); f.visible(); await f.metrics.poll();
  assert.equal(f.requests.length, 1);
  f.requests[0].resolve(response(sample(15))); await settle();
  assert.equal(f.metrics.last.cpu, 15); assert.equal(f.paints(), 1);
  assert.equal(f.deadlines.size, 0);
  f.advance(2000); f.tick(); assert.equal(f.requests.length, 2);
  f.requests[1].resolve(response(sample(20))); await settle();
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [15, 20]);
});

test('hidden metrics page does not start sampling or paint late responses', async () => {
  const f = fixture(true); f.metrics.start(); f.tick(); await f.metrics.poll();
  assert.equal(f.requests.length, 0);
  f.visible(); assert.equal(f.requests.length, 1);
  f.document.hidden = true; f.requests[0].resolve(response(sample(15))); await settle();
  assert.equal(f.metrics.last, null); assert.equal(f.paints(), 0);
  f.visible(); f.requests[1].resolve(response(sample(20))); await settle();
  assert.equal(f.metrics.last.cpu, 20); assert.equal(f.paints(), 1);
});

test('metrics deadline retires a stalled request and permits a fresh poll', async () => {
  const f = fixture(); const first = f.metrics.poll();
  f.expire(); await first;
  assert.equal(f.requests[0].signal.aborted, true); assert.equal(f.deadlines.size, 0);
  const second = f.metrics.poll(); f.requests[1].resolve(response(sample(30))); await second;
  assert.equal(f.metrics.last.cpu, 30); assert.equal(f.paints(), 1);
  assert.equal(f.deadlines.size, 0);
});

test('metrics body decoding failure or cancellation preserves the previous sample', async () => {
  const f = fixture(); let pending = f.metrics.poll();
  f.requests[0].resolve(response(sample(10))); await pending;
  pending = f.metrics.poll(); f.requests[1].resolve({ ok: true, json: async () => { throw new Error('Invalid JSON'); } }); await pending;
  assert.equal(f.metrics.last.cpu, 10);
  pending = f.metrics.poll();
  const signal = f.requests[2].signal;
  f.requests[2].resolve({ ok: true, json: () => new Promise((resolve, reject) => {
    signal.addEventListener('abort', () => reject(new Error('Aborted')), { once: true });
  }) });
  await settle(); f.expire(); await pending;
  assert.equal(f.metrics.last.cpu, 10); assert.equal(f.paints(), 1); assert.equal(f.deadlines.size, 0);
  pending = f.metrics.poll(); f.requests[3].resolve(response(sample(40))); await pending;
  assert.equal(f.metrics.last.cpu, 40);
});

const sessionId = 'b44a7d60-c6db-46f4-845b-b64a18d49811';
const sessionSample = cpu => ({ cpu, gpu: null, gpuEncode: null, encoder: null,
  encoderFamily: null, software: false, encoderActive: false });

test('malformed metrics samples leave the entire previous snapshot and history intact', async () => {
  const f = fixture();
  async function deliver(value) {
    const pending = f.metrics.poll(); f.requests.at(-1).resolve(response(value)); await pending;
  }
  const valid = { ...sample(10), sessions: { [sessionId]: sessionSample(5) } };
  await deliver(valid);
  const history = JSON.stringify(f.metrics.hist);
  const invalid = [
    {}, { ...sample(20), cpu: '20' }, { ...sample(20), gpu: Infinity },
    { ...sample(20), memUsedGb: null }, { ...sample(20), memTotalGb: '2' },
    { ...sample(20), sessions: null }, { ...sample(20), sessions: [] },
    { ...sample(20), sessions: { [sessionId]: null } },
    { ...sample(20), sessions: { [sessionId]: { ...sessionSample(6), encoder: 1 } } },
    { ...sample(20), sessions: { [sessionId]: { ...sessionSample(6), software: 'false' } } },
    { ...sample(20), sessions: { [sessionId]: { ...sessionSample(6), encoderActive: null } } },
    { ...sample(20), sessions: { [sessionId]: { ...sessionSample(6), encoderFamily: [] } } },
    { ...sample(20), sessions: { [sessionId]: { ...sessionSample(6), gpu: {} } } },
    { ...sample(20), sessions: { invalid: sessionSample(6) } },
  ];
  for (const value of invalid) {
    await deliver(value);
    assert.equal(f.metrics.last, valid);
    assert.equal(JSON.stringify(f.metrics.hist), history);
    assert.equal(f.paints(), 1);
    assert.equal(f.deadlines.size, 0);
  }
  const recovered = { ...sample(25), sessions: { [sessionId]: sessionSample(7) } };
  f.advance(2000); await deliver(recovered);
  assert.equal(f.metrics.last, recovered);
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [10, 25]);
  assert.deepEqual(Array.from(f.metrics.hist[sessionId].cpu), [5, 7]);
});

test('metrics accepts nullable counters and encoder metadata, and retires absent session history', async () => {
  const f = fixture();
  async function deliver(value) {
    const pending = f.metrics.poll(); f.requests.at(-1).resolve(response(value)); await pending;
  }
  const initial = { cpu: null, gpu: null, gpuEncode: null, memUsedGb: 0, memTotalGb: 0,
    sessions: { [sessionId]: sessionSample(null) } };
  await deliver(initial);
  assert.equal(f.metrics.last, initial);
  assert.deepEqual(Array.from(f.metrics.hist[sessionId].cpu), [null]);
  const encoded = { ...sample(15), sessions: { [sessionId]: { ...sessionSample(2),
    encoder: 'h264_nvenc', encoderFamily: 'nvenc', encoderActive: true } } };
  f.advance(2000); await deliver(encoded);
  assert.equal(f.metrics.session(sessionId).encoder, 'h264_nvenc');
  f.advance(2000); await deliver(sample(20));
  assert.equal(f.metrics.hist[sessionId], undefined);
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [null, 15, 20]);
  assert.equal(f.paints(), 3);
});


test('resource strip shows available RAM or encoder data even when CPU and GPU counters are unavailable', () => {
  const f = fixture();
  f.metrics.last = { ...sample(null), memUsedGb: 0, memTotalGb: 0 };
  assert.equal(f.strip(), '');
  f.metrics.last = sample(null);
  assert.match(f.strip(), /class="res-item res-ram"/);
  assert.match(f.strip(), /1\.0\/2/);
  f.metrics.last = { ...sample(null), memUsedGb: 0, memTotalGb: 0, gpuEncode: 0 };
  assert.match(f.strip(), /metrics\.enc/);
  assert.match(f.strip(), /0%/);
  assert.doesNotMatch(f.strip(), /res-ram/);
  f.metrics.last = { ...sample(0), memUsedGb: 0, memTotalGb: 0 };
  assert.match(f.strip(), /0%/);
});


test('metrics sparklines preserve gaps instead of interpolating missing measurements', () => {
  const f = fixture();
  assert.equal(f.spark([null, null, null]), '');
  assert.equal(f.spark([]), '');
  const graph = f.spark([0, 25, null, 75, 100]);
  const path = graph.match(/<path d="([^"]+)"/)[1];
  assert.deepEqual(path.match(/[ML]/g), ['M', 'L', 'M', 'L']);
  assert.match(path, /L64\.0,1\.0$/);
  assert.deepEqual(f.spark([0, 100]).match(/[ML](?=\d)/g), ['M', 'L']);
});


test('metrics sparklines retain isolated zero and maximum observations without joining gaps', () => {
  const f = fixture();
  const graph = f.spark([0, null, 100]);
  assert.doesNotMatch(graph, /<path/);
  assert.deepEqual([...graph.matchAll(/<circle cx="([^"]+)" cy="([^"]+)" r="1"\/>/g)].map(m => m.slice(1)),
    [['61.8', '17.0'], ['64.0', '1.0']]);
  const mixed = f.spark([0, 25, null, 50, null, 75, 100]);
  assert.deepEqual(mixed.match(/<path d="([^"]+)"/)[1].match(/[ML]/g), ['M', 'L', 'M', 'L']);
  assert.equal((mixed.match(/<circle /g) || []).length, 1);
  assert.match(f.spark([null, 0, null]), /<circle cx="62\.9" cy="17\.0" r="1"\/>/);
});

test('isolated sparkline observations age and leave the graph at the history boundary', () => {
  const f = fixture();
  assert.match(f.spark([50]), /<circle cx="64\.0" cy="9\.0" r="1"\/>/);
  f.metrics.graphAgeSlots = 2;
  assert.match(f.spark([50]), /<circle cx="61\.8" cy="9\.0" r="1"\/>/);
  f.metrics.graphAgeSlots = 59;
  assert.match(f.spark([50]), /<circle cx="0\.0" cy="9\.0" r="1"\/>/);
  f.metrics.graphAgeSlots = 60;
  assert.equal(f.spark([50]), '');
});


test('out-of-range utilization and inconsistent memory leave metrics history intact', async () => {
  const f = fixture();
  async function deliver(value) {
    const pending = f.metrics.poll(); f.requests.at(-1).resolve(response(value)); await pending;
  }
  const valid = { ...sample(100), gpu: 0, gpuEncode: 100,
    sessions: { [sessionId]: sessionSample(0) } };
  await deliver(valid);
  const history = JSON.stringify(f.metrics.hist);
  for (const invalid of [
    { ...valid, cpu: -1 }, { ...valid, gpu: 101 }, { ...valid, gpuEncode: -0.1 },
    { ...valid, memUsedGb: -1 }, { ...valid, memTotalGb: -1 },
    { ...valid, memUsedGb: 3, memTotalGb: 2 },
    { ...valid, sessions: { [sessionId]: sessionSample(101) } },
    { ...valid, sessions: { [sessionId]: { ...sessionSample(10), gpuEncode: -1 } } },
  ]) {
    await deliver(invalid);
    assert.equal(f.metrics.last, valid);
    assert.equal(JSON.stringify(f.metrics.hist), history);
  }
  await deliver(sample(0));
  assert.equal(f.metrics.last.cpu, 0);
  assert.equal(f.paints(), 2);
});


test('hiding the metrics page cancels an in-flight request and releases its deadline', async () => {
  const f = fixture(); f.metrics.start();
  f.hide(); await settle();
  assert.equal(f.requests[0].signal.aborted, true);
  assert.equal(f.deadlines.size, 0);
  assert.equal(f.paints(), 0);
  f.visible();
  assert.equal(f.requests.length, 2);
  f.requests[1].resolve(response(sample(40))); await settle();
  assert.equal(f.metrics.last.cpu, 40);
});

test('a rapid hide/show starts a fresh metrics sample without waiting for old decoding', async () => {
  const f = fixture(); f.metrics.start();
  let finishBody;
  f.requests[0].resolve({ ok: true, json: () => new Promise(resolve => { finishBody = resolve; }) });
  await settle();
  f.hide(); f.visible();
  assert.equal(f.requests.length, 2);
  assert.equal(f.requests[0].signal.aborted, true);
  finishBody(sample(10)); await settle();
  assert.equal(f.metrics.last, null);
  assert.equal(f.paints(), 0);
  assert.equal(f.metrics.request.signal, f.requests[1].signal);
  assert.equal(f.deadlines.size, 1);
  f.tick();
  assert.equal(f.requests.length, 2);
  f.requests[1].resolve(response(sample(20))); await settle();
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [20]);
  assert.equal(f.deadlines.size, 0);
});

test('repeated rapid visibility changes leave only the newest metrics request active', async () => {
  const f = fixture(false, false); f.metrics.start();
  for (let i = 0; i < 3; i++) { f.hide(); f.visible(); }
  assert.equal(f.requests.length, 4);
  assert.ok(f.requests.slice(0, 3).every(r => r.signal.aborted));
  await settle();
  assert.equal(f.deadlines.size, 1);
  assert.equal(f.metrics.request.signal, f.requests[3].signal);
  f.requests[3].resolve(response(sample(40))); await settle();
  for (const r of f.requests.slice(0, 3)) r.resolve(response(sample(10)));
  await settle();
  assert.equal(f.metrics.last.cpu, 40);
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [40]);
  assert.equal(f.paints(), 1);
  assert.equal(f.deadlines.size, 0);
});


test('metrics history leaves gaps for missed sampling intervals', async () => {
  const f = fixture();
  async function deliver(value) {
    const pending = f.metrics.poll(); f.requests.at(-1).resolve(response(value)); await pending;
  }
  await deliver({ ...sample(10), sessions: { [sessionId]: sessionSample(5) } });
  f.advance(2000);
  await deliver({ ...sample(20), sessions: { [sessionId]: sessionSample(6) } });
  f.advance(2000);
  await deliver({}); // A failed sample must not update the history or its clock.
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [10, 20]);
  f.advance(2000);
  await deliver({ ...sample(30), sessions: { [sessionId]: sessionSample(7) } });
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [10, 20, null, 30]);
  assert.deepEqual(Array.from(f.metrics.hist[sessionId].cpu), [5, 6, null, 7]);
});

test('metrics history expires after its full retention window', async () => {
  const f = fixture(); f.metrics.start();
  f.requests[0].resolve(response({ ...sample(10), sessions: { [sessionId]: sessionSample(5) } }));
  await settle();
  f.hide(); f.advance(120000); f.visible();
  f.requests[1].resolve(response(sample(40))); await settle();
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [40]);
  assert.equal(f.metrics.hist[sessionId], undefined);
  assert.equal(f.metrics.last.cpu, 40);
});


test('metrics deadline releases a cancellation-insensitive fetch and discards its late response', async () => {
  const f = fixture(false, false);
  const first = f.metrics.poll();
  f.expire(); await settle();
  assert.equal(f.metrics.request, null);
  assert.equal(f.deadlines.size, 0);
  const second = f.metrics.poll();
  f.requests[1].resolve(response(sample(40))); await second;
  f.requests[0].resolve(response(sample(10))); await first;
  assert.equal(f.metrics.last.cpu, 40);
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [40]);
  assert.equal(f.paints(), 1);
});

test('metrics deadline releases a cancellation-insensitive body without disturbing a new request', async () => {
  const f = fixture();
  const first = f.metrics.poll();
  let finishBody;
  f.requests[0].resolve({ ok: true, json: () => new Promise(resolve => { finishBody = resolve; }) });
  await settle(); f.expire(); await settle();
  assert.equal(f.metrics.request, null);
  assert.equal(f.deadlines.size, 0);
  const second = f.metrics.poll();
  finishBody(sample(10)); await first; await settle();
  assert.equal(f.metrics.last, null);
  assert.equal(f.metrics.request.signal, f.requests[1].signal);
  assert.equal(f.deadlines.size, 1);
  f.requests[1].resolve(response(sample(40))); await second;
  assert.equal(f.metrics.last.cpu, 40);
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [40]);
  assert.equal(f.deadlines.size, 0);
});

test('hiding the dashboard releases a cancellation-insensitive metrics body', async () => {
  const f = fixture(); f.metrics.start();
  let finishBody;
  f.requests[0].resolve({ ok: true, json: () => new Promise(resolve => { finishBody = resolve; }) });
  await settle(); f.hide(); await settle();
  assert.equal(f.metrics.request, null);
  assert.equal(f.deadlines.size, 0);
  f.visible();
  f.requests[1].resolve(response(sample(30))); await settle();
  finishBody(sample(10)); await settle();
  assert.equal(f.metrics.last.cpu, 30);
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [30]);
  assert.equal(f.paints(), 1);
});


test('expired metrics disappear even when replacement samples fail', async () => {
  const f = fixture(); f.metrics.start();
  f.requests[0].resolve(response({ ...sample(10), sessions: { [sessionId]: sessionSample(5) } }));
  await settle();
  f.advance(119999); f.tick();
  f.requests[1].resolve(response({})); await settle();
  assert.equal(f.metrics.last.cpu, 10);
  assert.equal(f.paints(), 2); // failed slot also ages the graph
  f.advance(1); f.tick();
  assert.equal(f.metrics.last, null);
  assert.equal(f.metrics.historyAt, null);
  assert.deepEqual(Object.keys(f.metrics.hist), []);
  assert.equal(f.metrics.session(sessionId), null);
  assert.equal(f.strip(), '');
  assert.equal(f.paints(), 3);
  f.requests[2].resolve(response({})); await settle();
  f.advance(2000); f.tick();
  assert.equal(f.paints(), 3);
  f.requests[3].resolve(response(sample(40))); await settle();
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [40]);
  assert.equal(f.paints(), 4);
});

test('returning to a visible page retires old metrics before a new request settles', async () => {
  const f = fixture(); f.metrics.start();
  f.requests[0].resolve(response(sample(15))); await settle();
  f.hide(); f.advance(120000); f.tick();
  assert.equal(f.paints(), 1);
  f.visible();
  assert.equal(f.metrics.last, null);
  assert.equal(f.strip(), '');
  assert.equal(f.paints(), 2);
  f.requests[1].resolve(response(sample(25))); await settle();
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [25]);
});

test('a slow replacement request does not prevent expiry on a visible timer tick', async () => {
  const f = fixture(); f.metrics.start();
  f.requests[0].resolve(response(sample(15))); await settle();
  f.advance(118000); f.tick();
  assert.equal(f.metrics.last.cpu, 15);
  f.advance(2000); f.tick();
  assert.equal(f.requests.length, 2);
  assert.equal(f.metrics.last, null);
  assert.equal(f.paints(), 2);
  f.requests[1].resolve(response(sample(25))); await settle();
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [25]);
});


test('rapid valid metrics refreshes replace the current graph slot', async () => {
  const f = fixture();
  async function deliver(cpu) {
    const pending = f.metrics.poll();
    f.requests.at(-1).resolve(response({ ...sample(cpu), sessions: { [sessionId]: sessionSample(cpu / 2) } }));
    await pending;
  }
  await deliver(10);
  f.advance(100); await deliver(20);
  f.advance(1899); await deliver(30);
  assert.equal(f.metrics.last.cpu, 30);
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [30]);
  assert.deepEqual(Array.from(f.metrics.hist[sessionId].cpu), [15]);
  f.advance(1); await deliver(40);
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [30, 40]);
  assert.deepEqual(Array.from(f.metrics.hist[sessionId].cpu), [15, 20]);
});

test('metrics slot boundaries preserve missed intervals despite response jitter', async () => {
  const f = fixture();
  async function deliver(cpu) {
    const pending = f.metrics.poll();
    f.requests.at(-1).resolve(response({ ...sample(cpu), sessions: { [sessionId]: sessionSample(cpu / 2) } }));
    await pending;
  }
  f.advance(1900); await deliver(10);
  f.advance(2101); await deliver(20);
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [10, null, 20]);
  assert.deepEqual(Array.from(f.metrics.hist[sessionId].cpu), [5, null, 10]);
  f.advance(3998); await deliver(30);
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [10, null, 20, 30]);
});

test('metrics graph keeps only the latest sixty nominal slots', async () => {
  const f = fixture();
  async function deliver(cpu) {
    const pending = f.metrics.poll(); f.requests.at(-1).resolve(response(sample(cpu))); await pending;
  }
  for (let i = 0; i < 65; i++) {
    await deliver(i);
    f.advance(100); await deliver(i + 1);
    f.advance(1900);
  }
  const expected = Array.from({ length: 60 }, (_, i) => i + 6);
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), expected);
  assert.equal(f.metrics.hist.system.gpu.length, 60);
});


test('failed polls age graph rendering without changing the last accepted sample', async () => {
  const f = fixture();
  async function deliver(value) {
    const pending = f.metrics.poll(); f.requests.at(-1).resolve(response(value)); await pending;
  }
  await deliver(sample(10));
  f.advance(2000); await deliver(sample(20));
  const before = JSON.stringify(f.metrics.hist);
  const acceptedAt = f.metrics.historyAt;
  assert.match(f.strip(), /L64\.0,13\.8/);
  f.advance(2000); await deliver({});
  assert.match(f.strip(), /L62\.9,13\.8/);
  assert.equal(f.metrics.last.cpu, 20);
  assert.equal(f.metrics.historyAt, acceptedAt);
  assert.equal(JSON.stringify(f.metrics.hist), before);
  const paints = f.paints();
  await deliver({});
  assert.equal(f.paints(), paints);
  await deliver(sample(30));
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [10, 20, 30]);
  assert.match(f.strip(), /L64\.0,12\.2/);
});

test('a pending metrics request advances graph gaps on subsequent visible ticks', async () => {
  const f = fixture(); f.metrics.start();
  f.requests[0].resolve(response(sample(10))); await settle();
  f.advance(2000); f.tick();
  f.requests[1].resolve(response(sample(20))); await settle();
  f.advance(2000); f.tick(); // replacement request remains pending
  f.advance(2000); f.tick();
  assert.equal(f.requests.length, 3);
  assert.match(f.strip(), /L61\.8,13\.8/);
  assert.equal(f.metrics.last.cpu, 20);
  f.advance(2000); f.tick();
  assert.match(f.strip(), /L60\.7,13\.8/);
  f.requests[2].resolve(response(sample(40))); await settle();
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [10, 20, null, null, 40]);
  assert.match(f.strip(), /L60\.7,13\.8/);
});

test('returning to a visible metrics page ages graph history before replacement arrives', async () => {
  const f = fixture(); f.metrics.start();
  f.requests[0].resolve(response(sample(10))); await settle();
  f.advance(2000); f.tick();
  f.requests[1].resolve(response(sample(20))); await settle();
  f.hide(); f.advance(4000); f.visible();
  assert.match(f.strip(), /L61\.8,13\.8/);
  assert.equal(f.metrics.last.cpu, 20);
  f.requests[2].resolve(response(sample(30))); await settle();
  assert.deepEqual(Array.from(f.metrics.hist.system.cpu), [10, 20, null, 30]);
});

test('metrics batches gap insertion for full history without changing retained observations', () => {
  const f = fixture();
  const m = f.metrics;
  m.historyAt = 0;
  const original = Array.from({ length: m.MAX }, (_, i) => i);
  for (const id of ['system', sessionId])
    for (const value of original) m.push(id, value, value + 1);
  const arrays = Object.values(m.hist).flatMap(h => [h.cpu, h.gpu]);
  let frontRemovals = 0;
  for (const values of arrays) {
    const shift = values.shift, splice = values.splice;
    values.shift = function () { frontRemovals++; return shift.call(this); };
    values.splice = function (...args) { frontRemovals++; return splice.apply(this, args); };
  }
  assert.equal(m.advanceHistory(59 * m.INTERVAL), false);
  assert.equal(m.historyAt, 59 * m.INTERVAL);
  assert.deepEqual(Array.from(m.hist.system.cpu), [58, 59, ...Array(58).fill(null)]);
  assert.deepEqual(Array.from(m.hist[sessionId].gpu), [59, 60, ...Array(58).fill(null)]);
  assert.ok(Object.values(m.hist).flatMap(h => [h.cpu, h.gpu]).every((a, i) => a === arrays[i]));
  assert.equal(frontRemovals, 4); // one trim per full array, not one per gap
  m.push('system', 99, 98);
  assert.deepEqual(Array.from(m.hist.system.cpu), [59, ...Array(58).fill(null), 99]);
});

test('metrics gap insertion matches the sequential reference for partial and full histories', () => {
  for (const length of [1, 2, 30, 59, 60]) {
    for (const slots of [0, 1, 2, 30, 59, 60, 61]) {
      const f = fixture();
      const m = f.metrics;
      m.historyAt = 0;
      const initial = Array.from({ length }, (_, i) => i);
      for (const value of initial) m.push('system', value, value + 1);
      const replace = m.advanceHistory(slots * m.INTERVAL);
      assert.equal(replace, slots === 0);
      m.push('system', 100, 99, replace);
      const expected = slots >= m.MAX ? [100] : slots === 0
        ? [...initial.slice(0, -1), 100]
        : [...initial, ...Array(slots - 1).fill(null), 100].slice(-m.MAX);
      assert.deepEqual(Array.from(m.hist.system.cpu), expected, `length=${length}, slots=${slots}`);
      assert.deepEqual(Array.from(m.hist.system.gpu), expected.map(v => v === null ? null : v === 100 ? 99 : v + 1));
    }
  }
});


test('aged sparklines match explicitly padded and trimmed history without changing observations', () => {
  const f = fixture();
  for (const length of [0, 1, 2, 15, 59, 60]) {
    for (const age of [0, 1, 2, 15, 30, 58, 59, 60]) {
      const values = Array.from({ length }, (_, i) => i % 4 === 0 ? null : (i * 13) % 101);
      const before = values.slice();
      f.metrics.graphAgeSlots = 0;
      const expected = f.spark(values.concat(Array(age).fill(null)).slice(-f.metrics.MAX));
      f.metrics.graphAgeSlots = age;
      assert.equal(f.sparkRaw(values), expected, `length=${length}, age=${age}`);
      assert.deepEqual(values, before);
    }
  }
});

test('aged sparklines read only retained observations, not expired history', () => {
  const f = fixture();
  let reads = 0;
  const values = new Proxy(Array.from({ length: f.metrics.MAX }, (_, i) => i), {
    get(target, key, receiver) {
      if (typeof key === 'string' && /^\d+$/.test(key)) reads++;
      return Reflect.get(target, key, receiver);
    },
  });
  f.metrics.graphAgeSlots = 59;
  assert.match(f.sparkRaw(values), /<circle cx="0.0" cy="7.6" r="1"\/>/);
  assert.equal(reads, 1);
  f.metrics.graphAgeSlots = 60;
  reads = 0;
  assert.equal(f.sparkRaw(values), '');
  assert.equal(reads, 0);
});


test('aged metrics retain history without presenting old readings as current', async () => {
  const f = fixture();
  const initial = { ...sample(95), gpu: 80, gpuEncode: 70,
    sessions: { [sessionId]: { ...sessionSample(90), gpu: 75, gpuEncode: 60,
      encoder: 'libx264', encoderFamily: 'software', software: true, encoderActive: true } } };
  async function deliver(value) {
    const pending = f.metrics.poll(); f.requests.at(-1).resolve(response(value)); await pending;
  }
  await deliver(initial);
  assert.match(f.strip(), /res-item hot/);
  assert.match(f.strip(), /<b>95%<\/b>/);
  assert.match(f.card(sessionId), /role="alert"/);
  const history = JSON.stringify(f.metrics.hist);
  f.advance(2000); await deliver({});
  const strip = f.strip(), card = f.card(sessionId);
  assert.match(strip, /metrics\.waiting/);
  assert.match(card, /metrics\.waiting/);
  assert.match(strip, /<svg class="spark/);
  assert.match(card, /<svg class="spark/);
  assert.doesNotMatch(strip, /res-item (?:hot|warm)|<b>\d|res-ram|metrics\.enc/);
  assert.doesNotMatch(card, /<b>\d|chip-encoder|role="alert"|metrics\.enc/);
  assert.equal(f.metrics.last, initial);
  assert.equal(JSON.stringify(f.metrics.hist), history);
  await deliver({ ...initial, cpu: 30, sessions: { [sessionId]: sessionSample(15) } });
  assert.match(f.strip(), /<b>30%<\/b>/);
  assert.match(f.card(sessionId), /<b>15%<\/b>/);
  assert.doesNotMatch(f.strip(), /metrics\.waiting/);
  assert.doesNotMatch(f.card(sessionId), /metrics\.waiting/);
});

test('unavailable system counters retain only visible historical observations', async () => {
  const f = fixture();
  async function deliver(value) {
    const pending = f.metrics.poll(); f.requests.at(-1).resolve(response(value)); await pending;
  }
  const unavailable = { ...sample(null), memUsedGb: 0, memTotalGb: 0 };
  await deliver(unavailable);
  assert.equal(f.strip(), '');
  f.advance(2000); await deliver({ ...unavailable, cpu: 0, gpu: 95 });
  f.advance(2000); await deliver(unavailable);
  assert.match(f.strip(), /spark-cpu/);
  assert.match(f.strip(), /spark-gpu/);
  assert.doesNotMatch(f.strip(), /<b>\d|res-item (?:hot|warm)|res-ram|metrics\.enc/);
  for (let i = 0; i < f.metrics.MAX - 2; i++) {
    f.advance(2000); await deliver(unavailable);
  }
  assert.match(f.strip(), /spark-cpu/);
  f.advance(2000); await deliver(unavailable);
  assert.equal(f.strip(), '');
  f.advance(2000); await deliver({ ...unavailable, cpu: 25 });
  assert.match(f.strip(), /<b>25%<\/b>/);
});
