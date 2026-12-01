const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/seats.js'), 'utf8');

function fixture() {
  function element() {
    const classes = new Set();
    return { style: {}, textContent: '', attributes: {}, classList: {
      add: name => classes.add(name), remove: name => classes.delete(name),
      contains: name => classes.has(name),
      toggle(name, on) { if (on) classes.add(name); else classes.delete(name); },
    }, setAttribute(name, value) { this.attributes[name] = value; } };
  }
  const form = { AudioIn: { value: 'fixture-mic' } };
  const meter = element(), bar = element(), status = element(), button = element(), modal = element();
  meter.classList.add('hidden');
  const elements = { 'seat-form': form, 'seat-mic-meter': meter, 'seat-mic-bar': bar,
    'seat-mic-status': status, 'seat-mic-test': button, 'seat-modal': modal };
  const timers = new Map(), requests = [];
  let now = 1000, next = 0;
  const ctx = vm.createContext({
    window: { addEventListener() {} }, document: { addEventListener() {}, getElementById: id => elements[id] },
    Date: { now: () => now }, t: key => key, I18n: { message: value => value },
    setInterval(fn) { timers.set(++next, fn); return next; }, clearInterval(id) { timers.delete(id); },
    api: () => new Promise((resolve, reject) => requests.push(Object.assign(resolve, { reject }))),
  });
  vm.runInContext(source, ctx);
  return { form, meter, bar, status, button, modal, timers, requests,
    start: () => vm.runInContext('toggleMicMeter()', ctx), stop: () => vm.runInContext('stopMicMeter()', ctx),
    tick: () => [...timers.values()].at(-1)(), advance: ms => { now += ms; } };
}
const reply = value => ({ ok: true, json: async () => value });

test('retired microphone test results cannot update or stop a replacement meter', async () => {
  const f = fixture();
  f.start();
  const old = f.tick();
  f.stop();
  f.start();
  const fresh = f.tick();
  f.requests[1](reply({ level: 0.01 }));
  await fresh;
  const width = f.bar.style.width;
  f.requests[0](reply({ error: 'fixture error' }));
  await old;
  assert.equal(f.timers.size, 1);
  assert.equal(f.meter.classList.contains('hidden'), false);
  assert.equal(f.status.textContent, 'seat.micSpeak');
  assert.equal(f.bar.style.width, width);
  const retired = f.tick();
  f.stop();
  f.requests[2](reply({ level: 1 }));
  await retired;
  assert.equal(f.status.textContent, 'seat.micHint');
  assert.equal(f.bar.style.width, width);
});

test('meter expires even while a synthetic result is pending', async () => {
  const f = fixture();
  f.start();
  const pending = f.tick();
  f.advance(20001);
  await f.tick();
  assert.equal(f.timers.size, 0);
  assert.equal(f.meter.classList.contains('hidden'), true);
  f.requests[0](reply({ level: 1 }));
  await pending;
  assert.equal(f.bar.style.width, undefined);
  assert.equal(f.status.textContent, 'seat.micHint');
});

test('late decoding does not publish a result after the selected device changes', async () => {
  const f = fixture();
  f.start();
  const pending = f.tick();
  let finish, entered;
  const started = new Promise(resolve => { entered = resolve; });
  f.requests[0]({ ok: true, json: () => new Promise(resolve => { finish = resolve; entered(); }) });
  await started;
  f.form.AudioIn.value = 'different-fixture';
  finish({ level: 1 });
  await pending;
  assert.equal(f.timers.size, 0);
  assert.equal(f.bar.style.width, undefined);
  assert.equal(f.status.textContent, 'seat.micHint');
});


test('failed meter reads stop the display with a generic error and permit retry', async () => {
  for (const fail of [r => r(null), r => r({ ok: false }), r => r.reject(new Error('transport')),
    r => r({ ok: true, json: async () => { throw new Error('decode'); } })]) {
    const f = fixture();
    f.start();
    const pending = f.tick();
    fail(f.requests[0]);
    await pending;
    assert.equal(f.timers.size, 0);
    assert.equal(f.status.textContent, 'error.request');
    assert.equal(f.status.classList.contains('error'), true);
    assert.equal(f.bar.style.width, undefined);
    f.start();
    const retry = f.tick();
    f.requests[1](reply({ level: 0 }));
    await retry;
    assert.equal(f.timers.size, 1);
    assert.equal(f.bar.style.width, '0%');
    assert.equal(f.status.textContent, 'seat.micSpeak');
  }
});

test('invalid meter values are not rendered as silence or successful observations', async () => {
  for (const value of [null, [], {}, { level: null }, { level: '1' }, { level: -1 },
    { level: NaN }, { level: Infinity }, { level: 1, error: {} }]) {
    const f = fixture();
    f.start();
    const pending = f.tick();
    f.requests[0](reply(value));
    await pending;
    assert.equal(f.timers.size, 0);
    assert.equal(f.status.textContent, 'error.request');
    assert.equal(f.bar.style.width, undefined);
  }
  const f = fixture();
  f.start();
  const pending = f.tick();
  f.requests[0](reply({ level: 1, error: null }));
  await pending;
  assert.equal(f.bar.style.width, '100%');
  assert.equal(f.meter.attributes['aria-valuenow'], '100');
  assert.equal(f.status.textContent, 'seat.micOk');
});

test('a retired decoding rejection does not stop a replacement display', async () => {
  const f = fixture();
  f.start();
  const old = f.tick();
  let reject, entered;
  const started = new Promise(resolve => { entered = resolve; });
  f.requests[0]({ ok: true, json: () => new Promise((resolve, fail) => { reject = fail; entered(); }) });
  await started;
  f.stop();
  f.start();
  reject(new Error('retired decode'));
  await old;
  assert.equal(f.timers.size, 1);
  assert.equal(f.status.textContent, 'seat.micSpeak');
});
