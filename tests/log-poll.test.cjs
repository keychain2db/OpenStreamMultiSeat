const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/app.js'), 'utf8');
const settle = () => new Promise(resolve => setImmediate(resolve));
const response = lines => ({ ok: true, json: async () => ({ lines }) });

function fixture() {
  const requests = [], renders = [], timers = new Map(), intervals = new Map(), nodes = new Map();
  const listeners = new Map();
  let nextId = 0;
  const document = {
    hidden: false,
    getElementById(id) {
      if (!nodes.has(id)) nodes.set(id, { value: id === 'log-lines' ? '100' : '',
        classList: { add() {}, remove() {}, toggle() {} }, setAttribute() {} });
      return nodes.get(id);
    },
    addEventListener(name, fn) { listeners.set(name, fn); },
  };
  const context = vm.createContext({ document, AbortController, t: key => key, esc: String,
    byId: id => document.getElementById(id), show() {}, hide() {}, startRefresh() {}, stopRefresh() {},
    loadSessions() {}, retireSessionPoll() {}, whenVisible: fn => () => { if (!document.hidden) fn(); },
    setTimeout(fn, ms) { timers.set(++nextId, { fn, ms }); return nextId; },
    clearTimeout(id) { timers.delete(id); },
    setInterval(fn) { intervals.set(++nextId, fn); return nextId; },
    clearInterval(id) { intervals.delete(id); },
    api(method, url, body, signal) {
      assert.equal(method, 'GET');
      return new Promise(resolve => requests.push({ url, signal, resolve }));
    },
    record: lines => renders.push([...lines]),
  });
  const globals = source.slice(0, source.indexOf('// ── Inicialización'));
  const visibility = source.slice(source.indexOf("document.addEventListener('visibilitychange'"), source.indexOf('// ── API helper'));
  const modal = source.slice(source.indexOf('function openLogModal('), source.indexOf('// ── Puerto derivado'));
  vm.runInContext(globals + visibility + modal + '\nshowLogLevelNote = () => {}; renderLogs = () => record(logLines);', context);
  return { requests, renders, timers, intervals,
    open: id => context.openLogModal(id, id), close: () => context.closeLogModal(),
    fetch: () => context.fetchLogs(), pause: () => context.toggleLogPause(),
    lines: n => { document.getElementById('log-lines').value = n; return context.fetchLogs(); },
    visible: value => { document.hidden = !value; listeners.get('visibilitychange')(); },
    expire() { const entry = [...timers].find(([, t]) => t.ms === 8000); assert.ok(entry); timers.delete(entry[0]); entry[1].fn(); },
  };
}

test('log reads coalesce and a changed line count retires the previous read', async () => {
  const f = fixture(); f.open('one'); f.fetch(); f.fetch();
  assert.equal(f.requests.length, 1);
  f.lines('200'); assert.equal(f.requests.length, 2); assert.equal(f.requests[0].signal?.aborted, true);
  f.requests[1].resolve(response(['new'])); await settle();
  f.requests[0].resolve(response(['old'])); await settle();
  assert.deepEqual(f.renders, [['new']]); assert.equal(f.timers.size, 0);
});

test('closing or replacing the log viewer retires its previous result', async () => {
  const f = fixture(); f.open('one'); f.close(); f.open('two'); f.open('three');
  assert.equal(f.intervals.size, 1);
  assert.equal(f.requests[0].signal?.aborted, true); assert.equal(f.requests[1].signal?.aborted, true);
  f.requests[2].resolve(response(['third'])); await settle();
  f.requests[0].resolve(response(['first'])); f.requests[1].resolve(response(['second'])); await settle();
  assert.deepEqual(f.renders, [['third']]);
  f.close(); assert.equal(f.intervals.size, 0); assert.equal(f.timers.size, 0);
});

test('pausing keeps the displayed snapshot and resuming refreshes it', async () => {
  const f = fixture(); f.open('one'); f.requests[0].resolve(response(['valid'])); await settle();
  f.fetch(); f.pause(); assert.equal(f.requests[1].signal?.aborted, true);
  f.requests[1].resolve(response(['late'])); await settle();
  assert.deepEqual(f.renders, [['valid'], ['valid']]);
  f.pause(); f.requests[2].resolve(response(['resumed'])); await settle();
  assert.deepEqual(f.renders.at(-1), ['resumed']);
});

test('hidden viewer retires reads and does not poll until visible', async () => {
  const f = fixture(); f.open('one'); f.visible(false); f.fetch();
  assert.equal(f.requests[0].signal?.aborted, true); assert.equal(f.requests.length, 1);
  f.requests[0].resolve(response(['hidden'])); await settle(); assert.deepEqual(f.renders, []);
  f.visible(true); f.requests[1].resolve(response(['visible'])); await settle();
  assert.deepEqual(f.renders, [['visible']]);
});

test('stalled transport or decoding retires at deadline and malformed data preserves display', async () => {
  const f = fixture(); f.open('one'); f.expire(); await settle(); f.fetch();
  assert.equal(f.requests[0].signal?.aborted, true);
  let late; f.requests[1].resolve({ ok: true, json: () => new Promise(resolve => { late = resolve; }) }); await settle();
  f.expire(); await settle(); f.fetch(); f.requests[2].resolve(response(['valid'])); await settle();
  late({ lines: ['late'] }); f.requests[0].resolve(response(['old'])); await settle();
  f.fetch(); f.requests[3].resolve(response([42])); await settle();
  assert.deepEqual(f.renders, [['valid']]); assert.equal(f.timers.size, 0);
});

function renderFixture() {
  const nodes = new Map();
  let writes = 0, escapes = 0;
  const document = {
    getElementById(id) {
      if (!nodes.has(id)) nodes.set(id, { value: id === 'log-level' ? 'all' : '',
        textContent: '', scrollHeight: 100, scrollTop: 90, clientHeight: 10,
        classList: { add() {}, remove() {}, toggle() {} }, setAttribute() {} });
      return nodes.get(id);
    },
  };
  let markup = '';
  Object.defineProperty(document.getElementById('log-box'), 'innerHTML', {
    get: () => markup, set: value => { markup = value; writes++; },
  });
  const context = vm.createContext({ document, byId: id => document.getElementById(id),
    I18n: { lang: 'en' }, t: (key, p) => key + (p ? JSON.stringify(p) : ''),
    esc: value => { escapes++; return String(value); }, show() {}, hide() {}, stopRefresh() {}, startRefresh() {},
    setInterval: () => 1, clearInterval() {}, whenVisible: fn => fn,
  });
  const globals = source.slice(0, source.indexOf('// ── Inicialización'));
  const modal = source.slice(source.indexOf('function openLogModal('), source.indexOf('// ── Puerto derivado'));
  vm.runInContext(globals + modal + '\nfetchLogs = () => {}; showLogLevelNote = () => {};', context);
  return { writes: () => writes, escapes: () => escapes, markup: () => markup, status: () => document.getElementById('log-status').textContent,
    render(lines, time = 0) {
      context.lines = lines; context.time = time;
      vm.runInContext('logLines = lines; logUpdated = new Date(time); renderLogs();', context);
    },
    filter(value) { document.getElementById('log-search').value = value; vm.runInContext('renderLogs()', context); },
    level(value) { document.getElementById('log-level').value = value; vm.runInContext('renderLogs()', context); },
    open: () => context.openLogModal('one', 'one'), close: () => context.closeLogModal(),
  };
}

test('unchanged log markup is retained while observation status advances', () => {
  const f = renderFixture(); f.open();
  const sample = ['[00:00:00.000] [INFO] example'];
  f.render(sample); const first = f.writes(), status = f.status();
  for (let i = 1; i <= 30; i++) f.render([...sample], i * 1000);
  assert.equal(f.writes(), first);
  assert.notEqual(f.status(), status);
  f.filter('example'); assert.match(f.markup(), /<mark>example<\/mark>/);
  assert.equal(f.writes(), first + 1);
  f.filter('missing'); assert.match(f.markup(), /log.noMatches/);
  const empty = f.writes(); f.render(sample, 32000); assert.equal(f.writes(), empty);
});

test('a reopened log viewer renders even when the snapshot matches its predecessor', () => {
  const f = renderFixture(); const sample = ['example'];
  f.open(); f.render(sample); f.close(); f.open();
  assert.match(f.markup(), /log.loading/);
  const before = f.writes(); f.render(sample);
  assert.equal(f.writes(), before + 1); assert.match(f.markup(), /example/);
});

function noteFixture() {
  const nodes = new Map(), requests = [];
  const document = {
    getElementById(id) {
      if (!nodes.has(id)) {
        const classes = new Set();
        nodes.set(id, { value: '', innerHTML: '', textContent: '', classes,
          classList: { add: c => classes.add(c), remove: c => classes.delete(c) }, setAttribute() {} });
      }
      return nodes.get(id);
    },
  };
  const context = vm.createContext({ document, byId: id => document.getElementById(id),
    t: (key, p) => key + (p ? JSON.stringify(p) : ''), esc: String,
    show() {}, hide() {}, startRefresh() {}, stopRefresh() {}, whenVisible: fn => fn,
    setInterval: () => 1, clearInterval() {},
    api(method, url) {
      assert.equal(method, 'GET'); assert.equal(url, '/api/settings');
      return new Promise((resolve, reject) => requests.push({ resolve, reject }));
    },
  });
  const globals = source.slice(0, source.indexOf('// ── Inicialización'));
  const modal = source.slice(source.indexOf('function openLogModal('), source.indexOf('// ── Puerto derivado'));
  vm.runInContext(globals + modal + '\nfetchLogs = () => {};', context);
  const note = document.getElementById('log-level-note');
  return { requests, note, open: () => context.openLogModal('one', 'one'),
    close: () => context.closeLogModal(), read: () => context.showLogLevelNote() };
}

const settingsResponse = logLevel => ({ ok: true, json: async () => ({ logLevel }) });

test('a logging notice from a retired viewer cannot overwrite a reopened viewer of the same session', async () => {
  const f = noteFixture(); f.open(); f.close(); f.open();
  f.requests[1].resolve(settingsResponse('Info')); await settle();
  f.requests[0].resolve(settingsResponse('Warning')); await settle();
  assert.equal(f.note.classes.has('hidden'), true);
  assert.equal(f.note.innerHTML, '');
});

test('closing a log viewer retires a settings response still being decoded', async () => {
  const f = noteFixture(); f.open(); let decode;
  f.requests[0].resolve({ ok: true, json: () => new Promise(resolve => { decode = resolve; }) });
  await settle(); f.close(); decode({ logLevel: 'Error' }); await settle();
  assert.equal(f.note.classes.has('hidden'), true);
  assert.equal(f.note.innerHTML, '');
});

test('logging notice accepts supported settings and ignores malformed or failed optional observations', async () => {
  const f = noteFixture(); f.open();
  f.requests[0].resolve(settingsResponse('Off')); await settle();
  assert.equal(f.note.classes.has('hidden'), false);
  assert.match(f.note.innerHTML, /settings\.log\.Off/);
  const invalid = f.read(); f.requests[1].resolve(settingsResponse('unknown')); await invalid;
  assert.equal(f.note.classes.has('hidden'), true);
  const failed = f.read(); f.requests[2].reject(new Error('fixture transport failure'));
  await assert.doesNotReject(failed);
  assert.equal(f.note.classes.has('hidden'), true);
  const malformed = f.read(); f.requests[3].resolve({ ok: true, json: async () => null });
  await assert.doesNotReject(malformed);
  assert.equal(f.note.classes.has('hidden'), true);
});


test('identical nonempty observations reuse escaped markup and update status', () => {
  const f = renderFixture(); f.open();
  const sample = Array.from({ length: 500 }, (_, i) => `[00:00:00.000] [INFO] sample ${i}`);
  f.render(sample); const initial = f.escapes(), status = f.status();
  for (let i = 1; i <= 30; i++) f.render([...sample], i * 1000);
  assert.equal(f.escapes() - initial, 0);
  assert.notEqual(f.status(), status);
});

test('log render reuse invalidates for changed observations, filters and reopening', () => {
  const f = renderFixture(); f.open();
  const sample = ['[00:00:00.000] [INFO] one', '[00:00:00.000] [ERROR] two'];
  f.render(sample);
  f.level('error'); assert.doesNotMatch(f.markup(), /one/); assert.match(f.markup(), /two/);
  f.filter('two'); assert.match(f.markup(), /<mark>two<\/mark>/);
  f.render([sample[0], '[00:00:00.000] [ERROR] three']); assert.match(f.markup(), /log.noMatches/);
  f.filter('three'); assert.match(f.markup(), /<mark>three<\/mark>/);
  f.close(); f.open(); f.filter('three'); f.render([sample[0], '[00:00:00.000] [ERROR] three']);
  assert.match(f.markup(), /<mark>three<\/mark>/);
});

test('search highlighting keeps original offsets after Unicode lowercase expansion', () => {
  const f = renderFixture(); f.open();
  f.render(['İstanbul example', '😀 İSTANBUL example']);
  f.filter('example');
  assert.match(f.markup(), /İstanbul <mark>example<\/mark>/);
  assert.match(f.markup(), /😀 İSTANBUL <mark>example<\/mark>/);
});

test('search highlighting covers original characters when a match spans a lowercase expansion', () => {
  const f = renderFixture(); f.open();
  f.render(['İİ example']);
  f.filter('i');
  assert.match(f.markup(), /<mark>İ<\/mark><mark>İ<\/mark> example/);
  f.filter('i\u0307i');
  assert.match(f.markup(), /<mark>İİ<\/mark> example/);
  f.filter('\u0307');
  assert.match(f.markup(), /<mark>İ<\/mark><mark>İ<\/mark> example/);
});
