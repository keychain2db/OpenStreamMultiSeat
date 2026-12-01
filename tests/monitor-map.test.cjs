const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/seats.js'), 'utf8');
const appSource = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/app.js'), 'utf8');

function map(inventory, assigned) {
  const box = { classList: { toggle() {} }, innerHTML: '' };
  const context = vm.createContext({
    window: { addEventListener() {} },
    document: { addEventListener() {}, getElementById: () => box },
    t: key => key, esc: value => String(value),
    renderInto: (el, html) => { el.innerHTML = html; },
    inventory, assigned,
  });
  vm.runInContext(source + '\nmapMonitors = inventory; seats = assigned; renderMonitorMap();', context);
  return box.innerHTML;
}

function monitor(width, height) {
  return { devicePath: 'display-fixture', friendlyName: 'Fixture display', width, height, primary: false, active: true };
}
function seat(width, height, area = 'Full') {
  return { id: 'fixture', name: 'Fixture seat', state: 'Stopped', devices: [], monitor: { ...monitor(width, height), area } };
}

test('known monitor geometry takes precedence over configured session geometry', () => {
  const html = map([monitor(3440, 1440)], [seat(1920, 1080)]);
  assert.match(html, /aspect-ratio:3440 \/ 1440/);
  assert.match(html, /3440×1440/);
});

test('missing full monitor uses configured aspect ratio only as a preview estimate', () => {
  const html = map([], [seat(1080, 1920)]);
  assert.match(html, /aspect-ratio:1080 \/ 1920/);
  assert.doesNotMatch(html, /1080×1920/);
});

test('split or automatic session geometry is not assumed to be full monitor geometry', () => {
  for (const assigned of [[seat(800, 1600, 'Left')], [seat(0, 0)], [seat(800, 1600), seat(1280, 720)]]) {
    const html = map([], assigned);
    assert.match(html, /aspect-ratio:16 \/ 9/);
    assert.doesNotMatch(html, /\d+×\d+/);
  }
});

test('incomplete or invalid inventory dimensions do not produce a resolution label', () => {
  for (const [w, h] of [[1920, 0], [0, 1080], [1920, undefined], [Infinity, 1080], ['1920', 1080], [1920.5, 1080]]) {
    const html = map([monitor(w, h)], []);
    assert.match(html, /aspect-ratio:16 \/ 9/);
    assert.match(html, /class="monitor-meta">&nbsp;/);
  }
});

function inventoryFixture() {
  const requests = [], signals = [], timers = new Map(), intervals = new Map(), listeners = new Map();
  let nextTimer = 0;
  const context = vm.createContext({
    window: { addEventListener() {} }, document: { hidden: false, addEventListener(name, fn) { listeners.set(name, [...(listeners.get(name) || []), fn]); } },
    AbortController,
    setInterval(fn, ms) { intervals.set(++nextTimer, { fn, ms }); return nextTimer; },
    clearInterval(id) { intervals.delete(id); },
    setTimeout(fn, ms) { timers.set(++nextTimer, { fn, ms }); return nextTimer; },
    clearTimeout(id) { timers.delete(id); },
    api: (_method, _path, _body, signal) => new Promise(resolve => { requests.push(resolve); signals.push(signal); }),
    renders: [],
  });
  vm.runInContext(source + `\nrenderMonitorMap = () => renders.push(mapMonitors.map(m => m.width).join(','));
    renderHardwarePool = () => {}; globalThis.refresh = loadMonitorMap;`, context);
  return { context, requests, signals, timers, intervals, listeners, refresh: context.refresh,
    expire() {
      const item = [...timers].find(([, timer]) => timer.ms === 8000);
      assert.ok(item, 'expected inventory deadline');
      timers.delete(item[0]); item[1].fn();
    },
  };
}
function inventoryResponse(width) {
  return { ok: true, json: async () => ({ monitors: [monitor(width, 1080)], devices: [], audioOutputs: [] }) };
}

test('an older inventory response cannot replace a newer snapshot', async () => {
  const e = inventoryFixture();
  const older = e.refresh(), newer = e.refresh();
  e.requests[1](inventoryResponse(3440)); await newer;
  e.requests[0](inventoryResponse(1920)); await older;
  assert.deepEqual(e.context.renders, ['3440']);
});

test('inventory ordering is enforced after asynchronous JSON decoding', async () => {
  const e = inventoryFixture();
  let decode, started;
  const decoding = new Promise(resolve => { started = resolve; });
  const older = e.refresh();
  e.requests[0]({ ok: true, json: () => new Promise(resolve => { decode = resolve; started(); }) });
  await decoding;
  const newer = e.refresh();
  e.requests[1](inventoryResponse(2560)); await newer;
  decode({ monitors: [monitor(1280, 720)] }); await older;
  assert.deepEqual(e.context.renders, ['2560']);
});

test('failed latest inventory refresh preserves the previous successful snapshot', async () => {
  const e = inventoryFixture();
  const first = e.refresh(); e.requests[0](inventoryResponse(3440)); await first;
  const older = e.refresh(), newer = e.refresh();
  e.requests[2](null); await newer;
  e.requests[1](inventoryResponse(1920)); await older;
  assert.deepEqual(e.context.renders, ['3440', '3440']);
});


test('superseded inventory transport is retired without awaiting its response', async () => {
  const e = inventoryFixture();
  const older = e.refresh(), newer = e.refresh();
  assert.equal(e.signals[0]?.aborted, true);
  await older;
  e.requests[1](inventoryResponse(3440)); await newer;
  assert.equal(e.timers.size, 0);
  assert.deepEqual(e.context.renders, ['3440']);
  e.requests[0](inventoryResponse(1920));
});

test('inventory deadline retains the last accepted snapshot and allows a fresh read', async () => {
  const e = inventoryFixture();
  const first = e.refresh(); e.requests[0](inventoryResponse(3440)); await first;
  const stalled = e.refresh(); e.expire(); await stalled;
  assert.equal(e.signals[1]?.aborted, true);
  assert.deepEqual(e.context.renders, ['3440', '3440']);
  const retry = e.refresh(); e.requests[2](inventoryResponse(2560)); await retry;
  e.requests[1](inventoryResponse(1920));
  assert.deepEqual(e.context.renders, ['3440', '3440', '2560']);
  assert.equal(e.timers.size, 0);
});

test('inventory decoding deadline and rejected reads preserve accepted data', async () => {
  const e = inventoryFixture();
  const first = e.refresh(); e.requests[0](inventoryResponse(3440)); await first;
  let reject, started;
  const decoding = new Promise(resolve => { started = resolve; });
  const stalled = e.refresh();
  e.requests[1]({ ok: true, json: () => new Promise((_, fail) => { reject = fail; started(); }) });
  await decoding; e.expire(); await stalled;
  reject(new Error('late fixture decoding failure'));
  const broken = e.refresh(); e.requests[2]({ ok: true, json: async () => { throw new Error('invalid fixture JSON'); } });
  await broken;
  assert.deepEqual(e.context.renders, ['3440', '3440', '3440']);
  assert.equal(e.timers.size, 0);
});


function displayedInventory(e) {
  return JSON.parse(vm.runInContext('JSON.stringify({ monitors: mapMonitors, ...hwFree, loaded: hwLoaded })', e.context));
}
function fixtureInventory(width = 3440) {
  return { monitors: [monitor(width, 1080)],
    devices: [{ kind: 'Keyboard', usbPort: 'fixture-port', name: 'Fixture keyboard' }],
    audioOutputs: [{ id: 'fixture-audio', name: 'Fixture speaker' }] };
}
async function deliverInventory(e, payload) {
  const refresh = e.refresh();
  e.requests.at(-1)({ ok: true, json: async () => payload });
  await refresh;
}

test('incomplete inventory collections do not partially replace accepted display data', async () => {
  const e = inventoryFixture();
  await deliverInventory(e, fixtureInventory());
  const accepted = displayedInventory(e);
  for (const payload of [[], {}, { ...fixtureInventory(1280), monitors: null },
    { ...fixtureInventory(1280), devices: undefined }, { ...fixtureInventory(1280), audioOutputs: {} },
    { ...fixtureInventory(1280), monitors: {} }]) {
    await deliverInventory(e, payload);
    assert.deepEqual(displayedInventory(e), accepted);
  }
  assert.equal(e.timers.size, 0);
});

test('malformed inventory entries cannot replace any of the displayed collections', async () => {
  const e = inventoryFixture();
  await deliverInventory(e, fixtureInventory());
  const accepted = displayedInventory(e);
  for (const [field, entries] of [
    ['monitors', [null]], ['monitors', [{ ...monitor(1280, 720), devicePath: '' }]],
    ['monitors', [{ ...monitor(1280, 720), primary: 'false' }]],
    ['devices', [null]], ['devices', [{ kind: 'Keyboard', name: 'Fixture keyboard' }]],
    ['audioOutputs', [null]], ['audioOutputs', [{ id: 'fixture', name: 42 }]],
  ]) {
    await deliverInventory(e, { ...fixtureInventory(1280), [field]: entries });
    assert.deepEqual(displayedInventory(e), accepted);
  }
});

test('valid empty inventory and unavailable geometry remain supported after a failed initial refresh', async () => {
  const e = inventoryFixture();
  await deliverInventory(e, {});
  assert.deepEqual(displayedInventory(e), { monitors: [], devices: [], audioOutputs: [], loaded: false });
  const valid = fixtureInventory(0);
  await deliverInventory(e, valid);
  assert.deepEqual(displayedInventory(e), { ...valid, loaded: true });
  const empty = { monitors: [], devices: [], audioOutputs: [] };
  await deliverInventory(e, empty);
  assert.deepEqual(displayedInventory(e), { ...empty, loaded: true });
});


test('monitor map groups seat display lookups once per repaint', () => {
  const count = 64;
  let reads = 0;
  const inventory = Array.from({ length: count }, (_, i) => ({ ...monitor(1920, 1080),
    devicePath: `display-${i}`, friendlyName: `Display ${i}` }));
  const assigned = inventory.map((m, i) => ({ ...seat(1920, 1080), id: `seat-${i}`, name: `Seat ${i}`,
    monitor: { ...m, area: 'Full', get devicePath() { reads++; return m.devicePath; } } }));
  const html = map(inventory, assigned);
  for (let i = 0; i < count; i++) assert.match(html, new RegExp(`data-seat="seat-${i}"`));
  assert.equal(reads, count, 'one identifier read per assigned seat');
});

test('monitor map preserves primary precedence, occupied ordering and seat order', () => {
  const display = (id, primary = false) => ({ ...monitor(1920, 1080), devicePath: id, friendlyName: id, primary });
  const a = display('Display-A'), b = display('Display-B'), c = display('Display-C', true), d = display('Display-D');
  const assigned = [
    { ...seat(960, 1080, 'Left'), id: 'first', monitor: { ...b, area: 'Left' } },
    { ...seat(1920, 1080), id: 'single', monitor: { ...a, area: 'Full' } },
    { ...seat(960, 1080, 'Right'), id: 'second', monitor: { ...b, area: 'Right' } },
    { ...seat(1920, 1080), id: 'missing', monitor: { ...d, area: 'Full' } },
    { ...seat(1920, 1080), id: 'unassigned', monitor: null },
  ];
  const html = map([a, b, c], assigned);
  assert.deepEqual([...html.matchAll(/class="monitor-name">([^<]+)/g)].map(m => m[1]),
    ['Display-C', 'Display-B', 'Display-A', 'Display-D']);
  assert.deepEqual([...html.matchAll(/data-seat="([^"]+)"/g)].map(m => m[1]),
    ['first', 'second', 'single', 'missing']);
  assert.match(html, /data-monitor="Display-C"/);
  assert.doesNotMatch(html, /data-seat="unassigned"/);
});

test('only intentionally omitted running full-screen monitors retain cached inventory geometry', async () => {
  const e = inventoryFixture();
  const displays = ['running-full', 'stopped-full', 'running-split', 'starting-full', 'unassigned']
    .map(id => ({ ...monitor(3440, 1440), devicePath: id, friendlyName: id }));
  e.context.assigned = [
    { state: 'Running', monitor: { devicePath: 'running-full', area: 'Full' } },
    { state: 'Stopped', monitor: { devicePath: 'stopped-full', area: 'Full' } },
    { state: 'Running', monitor: { devicePath: 'running-split', area: 'Left' } },
    { state: 'Starting', monitor: { devicePath: 'starting-full', area: 'Full' } },
  ];
  vm.runInContext('seats = assigned', e.context);
  await deliverInventory(e, { ...fixtureInventory(), monitors: displays });
  await deliverInventory(e, { ...fixtureInventory(), monitors: [] });
  assert.deepEqual(displayedInventory(e).monitors, [displays[0]]);
  // The formerly omitted monitor reappears with fresh geometry.
  const returned = { ...displays[0], width: 1920, height: 1080 };
  await deliverInventory(e, { ...fixtureInventory(), monitors: [returned] });
  assert.deepEqual(displayedInventory(e).monitors, [returned]);
  // A later successful inventory after the seat stops no longer carries old geometry.
  e.context.assigned[0].state = 'Stopped';
  await deliverInventory(e, { ...fixtureInventory(), monitors: [] });
  assert.deepEqual(displayedInventory(e).monitors, []);
});

test('seat refresh retires omitted geometry when the running full-screen assignment ends', async () => {
  const e = inventoryFixture();
  const cached = { ...monitor(3440, 1440), devicePath: 'cached' };
  const fresh = { ...monitor(2560, 1440), devicePath: 'fresh' };
  const returned = { ...monitor(1920, 1080), devicePath: 'returned' };
  const running = m => ({ ...seat(1920, 1080), id: m.devicePath, state: 'Running', monitor: { ...m, area: 'Full' } });
  e.context.assigned = [running(cached), running(fresh), running(returned)];
  vm.runInContext('seats = assigned; renderSeats = () => {}', e.context);
  await deliverInventory(e, { ...fixtureInventory(), monitors: [cached, fresh, returned] });
  await deliverInventory(e, { ...fixtureInventory(), monitors: [fresh] });
  await deliverInventory(e, { ...fixtureInventory(), monitors: [fresh, returned] });
  assert.deepEqual(displayedInventory(e).monitors, [fresh, returned, cached]);
  const refreshSeats = vm.runInContext('loadSeats', e.context);
  const refresh = refreshSeats();
  const stopped = e.context.assigned.map(s => ({ ...s, state: 'Stopped' }));
  e.requests.at(-1)({ ok: true, json: async () => stopped });
  await refresh;
  assert.deepEqual(displayedInventory(e).monitors, [fresh, returned]);
  const restart = refreshSeats();
  e.requests.at(-1)({ ok: true, json: async () => e.context.assigned });
  await restart;
  assert.deepEqual(displayedInventory(e).monitors, [fresh, returned], 'retired geometry does not reappear');
});

test('late seat responses cannot retire geometry belonging to a newer accepted running seat', async () => {
  for (const delayedDecode of [false, true]) {
    const e = inventoryFixture();
    const display = monitor(3440, 1440);
    const running = [{ ...seat(1920, 1080), state: 'Running' }];
    const stopped = [{ ...running[0], state: 'Stopped' }];
    e.context.assigned = running;
    vm.runInContext('seats = assigned; renderSeats = () => {}', e.context);
    await deliverInventory(e, { ...fixtureInventory(), monitors: [display] });
    await deliverInventory(e, { ...fixtureInventory(), monitors: [] });
    const refresh = vm.runInContext('loadSeats', e.context);
    const older = refresh();
    const oldResponse = e.requests.at(-1);
    let finishDecode;
    if (delayedDecode) {
      let started;
      const decoding = new Promise(resolve => { started = resolve; });
      oldResponse({ ok: true, json: () => new Promise(resolve => { finishDecode = resolve; started(); }) });
      await decoding;
    }
    const newer = refresh();
    e.requests.at(-1)({ ok: true, json: async () => running });
    await newer;
    if (delayedDecode) finishDecode(stopped);
    else oldResponse({ ok: true, json: async () => stopped });
    await older;
    assert.equal(vm.runInContext('seats[0].state', e.context), 'Running');
    assert.deepEqual(displayedInventory(e).monitors, [display]);
  }
});

test('seat refresh retains accepted data on failed reads and does not starve an earlier valid response', async () => {
  const e = inventoryFixture();
  const running = [{ ...seat(1920, 1080), state: 'Running' }];
  vm.runInContext('renderSeats = () => {}', e.context);
  const refresh = vm.runInContext('loadSeats', e.context);
  const earlier = refresh();
  const respond = e.requests.at(-1);
  const later = refresh();
  e.requests.at(-1)({ ok: false, json: async () => [] });
  await later;
  respond({ ok: true, json: async () => running });
  await earlier;
  assert.equal(vm.runInContext('seats[0].state', e.context), 'Running');
  for (const response of [null, { ok: false, json: async () => [] },
    { ok: true, json: async () => ({}) }, { ok: true, json: async () => { throw new Error('fixture'); } }]) {
    const attempt = refresh();
    e.requests.at(-1)(response);
    await attempt;
    assert.equal(vm.runInContext('seats[0].state', e.context), 'Running');
  }
  const empty = refresh();
  e.requests.at(-1)({ ok: true, json: async () => [] });
  await empty;
  assert.equal(vm.runInContext('seats.length', e.context), 0);
});

function installSessionReader(e) {
  const marker = appSource.indexOf('const SESSION_READ_DEADLINE_MS');
  const start = marker >= 0 ? marker : appSource.indexOf('async function loadSessions(');
  const end = appSource.indexOf('// El aviso de emparejamiento', start);
  assert.ok(start >= 0 && end > start);
  vm.runInContext(`let sessions = [], sessionsLoaded = false;
    function renderSessions() {} function openPairFromHash() {}
    activeTab = 'seats'; renderSeats = () => {};
    ${appSource.slice(start, end)}`, e.context);
  return vm.runInContext('loadSessions', e.context);
}

test('session dashboard seat reads share ordering and monitor retirement with seat-tab reads', async () => {
  const e = inventoryFixture();
  const sessionRefresh = installSessionReader(e);
  const display = monitor(3440, 1440);
  const running = [{ ...seat(1920, 1080), state: 'Running' }];
  const stopped = [{ ...running[0], state: 'Stopped' }];
  e.context.assigned = running;
  vm.runInContext('seats = assigned', e.context);
  await deliverInventory(e, { ...fixtureInventory(), monitors: [display] });
  await deliverInventory(e, { ...fixtureInventory(), monitors: [] });
  const old = sessionRefresh();
  const [oldSession, oldSeat] = e.requests.slice(-2);
  oldSession({ ok: true, json: async () => [] });
  const newer = vm.runInContext('loadSeats()', e.context);
  e.requests.at(-1)({ ok: true, json: async () => running });
  await newer;
  oldSeat({ ok: true, json: async () => stopped });
  await old;
  assert.equal(vm.runInContext('seats[0].state', e.context), 'Running');
  assert.deepEqual(displayedInventory(e).monitors, [display]);
  const stoppedRefresh = sessionRefresh();
  const [session, seatRead] = e.requests.slice(-2);
  session({ ok: true, json: async () => [] });
  seatRead({ ok: true, json: async () => stopped });
  await stoppedRefresh;
  assert.equal(vm.runInContext('seats[0].state', e.context), 'Stopped');
  assert.deepEqual(displayedInventory(e).monitors, []);
});

test('seat reads retire stalled transport and decoding at the deadline and ignore late results', async () => {
  const e = inventoryFixture();
  vm.runInContext('renderSeats = () => {}', e.context);
  const refresh = vm.runInContext('loadSeats', e.context);
  const running = [{ ...seat(1920, 1080), state: 'Running' }];
  const initial = refresh();
  e.requests.at(-1)({ ok: true, json: async () => running });
  await initial;
  const stalled = refresh();
  const stalledResponse = e.requests.at(-1);
  const signal = e.signals.at(-1);
  assert.ok(signal, 'seat read must provide an abort signal');
  e.expire(); await stalled;
  assert.equal(signal.aborted, true);
  const decoding = refresh();
  let finish, started;
  const decoderStarted = new Promise(resolve => { started = resolve; });
  e.requests.at(-1)({ ok: true, json: () => new Promise(resolve => { finish = resolve; started(); }) });
  await decoderStarted;
  const decodeSignal = e.signals.at(-1);
  e.expire(); await decoding;
  assert.equal(decodeSignal.aborted, true);
  const retry = refresh();
  e.requests.at(-1)({ ok: true, json: async () => running });
  await retry;
  stalledResponse({ ok: true, json: async () => [] }); finish([]);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(vm.runInContext('seats[0].state', e.context), 'Running');
  assert.equal(e.timers.size, 0);
});

test('a stalled seat read does not hold up the session dashboard beyond its deadline', async () => {
  const e = inventoryFixture();
  const sessionRefresh = installSessionReader(e);
  vm.runInContext("activeTab = 'sessions'; renderSeats = () => { throw new Error('hidden seat view rendered'); };", e.context);
  const running = [{ ...seat(1920, 1080), state: 'Running' }];
  const first = sessionRefresh();
  const [initialSession, initialSeat] = e.requests.slice(-2);
  initialSession({ ok: true, json: async () => [] });
  initialSeat({ ok: true, json: async () => running });
  await first;
  const retry = sessionRefresh();
  const [session, seatRead] = e.requests.slice(-2);
  session({ ok: true, json: async () => [{ id: 'fixture-session', name: 'Fixture session', state: 'Running' }] });
  assert.ok(e.signals.at(-1), 'session reader must use the bounded seat read');
  await new Promise(resolve => setImmediate(resolve));
  e.expire(); await retry;
  assert.equal(vm.runInContext('sessions[0].id', e.context), 'fixture-session');
  seatRead({ ok: true, json: async () => [] });
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(vm.runInContext('seats[0].state', e.context), 'Running');
  assert.equal(e.timers.size, 0);
});


test('malformed seat entries cannot replace the accepted snapshot or retire its geometry', async () => {
  const e = inventoryFixture();
  const running = { ...seat(1920, 1080), state: 'Running' };
  e.context.assigned = [running];
  vm.runInContext('seats = assigned; renderSeats = () => {}', e.context);
  const display = monitor(3440, 1440);
  await deliverInventory(e, { ...fixtureInventory(), monitors: [display] });
  await deliverInventory(e, { ...fixtureInventory(), monitors: [] });
  const refresh = vm.runInContext('loadSeats', e.context);
  for (const invalid of [null, [], {}, { ...running, id: null }, { ...running, state: null },
    { ...running, devices: null }, { ...running, devices: [null] },
    { ...running, devices: [{ kind: 'Mouse', usbPort: null, label: 'Fixture' }] },
    { ...running, monitor: [] }, { ...running, monitor: { devicePath: null, friendlyName: 'Fixture' } }]) {
    const attempt = refresh();
    e.requests.at(-1)({ ok: true, json: async () => [{ ...running, state: 'Stopped' }, invalid] });
    await attempt;
    assert.equal(vm.runInContext('seats.length', e.context), 1);
    assert.equal(vm.runInContext('seats[0].state', e.context), 'Running');
    assert.deepEqual(displayedInventory(e).monitors, [display]);
  }
  const accepted = refresh();
  e.requests.at(-1)({ ok: true, json: async () => [{ ...running, state: 'Stopped', monitor: null,
    devices: [{ kind: 'Mouse', usbPort: 'fixture-port', label: 'Fixture' }] }] });
  await accepted;
  assert.equal(vm.runInContext('seats[0].state', e.context), 'Stopped');
  assert.deepEqual(displayedInventory(e).monitors, []);
});


test('background seat reads coalesce across dashboard views without delaying explicit refreshes', async () => {
  const e = inventoryFixture();
  const sessionRefresh = installSessionReader(e);
  const poll = vm.runInContext('typeof pollSeats === "function" ? pollSeats : () => loadSeats(false)', e.context);
  const refresh = vm.runInContext('loadSeats', e.context);
  const running = [{ ...seat(1920, 1080), state: 'Running' }];
  const stopped = [{ ...running[0], state: 'Stopped' }];
  const background = sessionRefresh(true);
  const [sessionResponse, oldSeatResponse] = e.requests;
  sessionResponse({ ok: true, json: async () => [] });
  await new Promise(resolve => setImmediate(resolve));
  const joined = Array.from({ length: 8 }, () => poll());
  assert.equal(e.requests.length, 2, 'both dashboard pollers share one seat request');
  assert.equal(e.timers.size, 1);
  const explicit = refresh();
  assert.equal(e.requests.length, 3, 'an explicit refresh starts a new read');
  e.requests.at(-1)({ ok: true, json: async () => running });
  await explicit;
  oldSeatResponse({ ok: true, json: async () => stopped });
  await Promise.all([background, ...joined]);
  assert.equal(vm.runInContext('seats[0].state', e.context), 'Running');
  assert.equal(e.timers.size, 0);
  const next = poll();
  assert.equal(e.requests.length, 4, 'settled polling slot can be reused');
  e.requests.at(-1)({ ok: true, json: async () => running });
  await next;
});

test('coalesced seat polling releases its slot on deadline and failed reads', async () => {
  const e = inventoryFixture();
  vm.runInContext('renderSeats = () => {}', e.context);
  const poll = vm.runInContext('typeof pollSeats === "function" ? pollSeats : () => loadSeats(false)', e.context);
  const first = poll(), joined = poll();
  assert.equal(e.requests.length, 1);
  const oldResponse = e.requests[0], signal = e.signals[0];
  e.expire();
  await Promise.all([first, joined]);
  assert.equal(signal.aborted, true);
  assert.equal(e.timers.size, 0);
  const failed = poll();
  e.requests.at(-1)({ ok: false, json: async () => [] });
  await failed;
  const next = poll();
  assert.equal(e.requests.length, 3);
  e.requests.at(-1)({ ok: true, json: async () => [seat(1920, 1080)] });
  await next;
  oldResponse({ ok: true, json: async () => [] });
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(vm.runInContext('seats.length', e.context), 1);
  assert.equal(e.timers.size, 0);
});


function session(id) { return { id, name: 'Fixture session', state: 'Running' }; }

test('session reads reject obsolete responses, including delayed decoding', async () => {
  const e = inventoryFixture();
  const refresh = installSessionReader(e);
  const old = refresh();
  let finish, started;
  const decoding = new Promise(resolve => { started = resolve; });
  e.requests[0]({ ok: true, json: () => new Promise(resolve => { finish = resolve; started(); }) });
  e.requests[1]({ ok: true, json: async () => [] });
  await decoding;
  const newer = refresh();
  e.requests[2]({ ok: true, json: async () => [session('newer')] });
  e.requests[3]({ ok: true, json: async () => [] });
  await newer;
  finish([session('older')]); await old;
  assert.equal(vm.runInContext('sessions[0].id', e.context), 'newer');
  const valid = refresh(), failed = refresh();
  e.requests[6]({ ok: false }); e.requests[7]({ ok: true, json: async () => [] });
  await failed;
  e.requests[4]({ ok: true, json: async () => [session('recovered')] });
  e.requests[5]({ ok: true, json: async () => [] });
  await valid;
  assert.equal(vm.runInContext('sessions[0].id', e.context), 'recovered');
});

test('session read deadlines cover transport and decoding, with retry after timeout', async () => {
  const e = inventoryFixture();
  const refresh = installSessionReader(e);
  const initial = refresh();
  e.requests[0]({ ok: true, json: async () => [session('initial')] });
  e.requests[1]({ ok: true, json: async () => [] }); await initial;
  const stalled = refresh();
  const signal = e.signals[2];
  assert.ok(signal, 'session read must provide an abort signal');
  e.requests[3]({ ok: true, json: async () => [] });
  await new Promise(resolve => setImmediate(resolve));
  e.expire(); await stalled;
  assert.equal(signal.aborted, true);
  const decoding = refresh();
  let finish, started;
  const decoderStarted = new Promise(resolve => { started = resolve; });
  e.requests[4]({ ok: true, json: () => new Promise(resolve => { finish = resolve; started(); }) });
  e.requests[5]({ ok: true, json: async () => [] }); await decoderStarted;
  await new Promise(resolve => setImmediate(resolve));
  e.expire(); await decoding;
  assert.equal(e.signals[4].aborted, true);
  assert.equal(vm.runInContext('sessions[0].id', e.context), 'initial');
  const retry = refresh();
  e.requests[6]({ ok: true, json: async () => [session('retry')] });
  e.requests[7]({ ok: true, json: async () => [] }); await retry;
  e.requests[2]({ ok: true, json: async () => [] }); finish([]);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(vm.runInContext('sessions[0].id', e.context), 'retry');
  assert.equal(e.timers.size, 0);
});

test('background session polling shares a slot but explicit refreshes remain independent', async () => {
  const e = inventoryFixture();
  const refresh = installSessionReader(e);
  const pending = Array.from({ length: 9 }, () => refresh(true));
  assert.equal(e.requests.length, 2, 'nine background callers share one session and one seat read');
  const explicit = refresh();
  assert.equal(e.requests.length, 4);
  e.requests[2]({ ok: true, json: async () => [session('explicit')] });
  e.requests[3]({ ok: true, json: async () => [] }); await explicit;
  e.requests[0]({ ok: true, json: async () => [session('obsolete')] });
  e.requests[1]({ ok: true, json: async () => [] }); await Promise.all(pending);
  assert.equal(vm.runInContext('sessions[0].id', e.context), 'explicit');
  const next = refresh(true);
  assert.equal(e.requests.length, 6);
  e.requests[4]({ ok: false }); e.requests[5]({ ok: true, json: async () => [] }); await next;
  const stalled = refresh(true);
  e.requests[7]({ ok: true, json: async () => [] });
  await new Promise(resolve => setImmediate(resolve));
  e.expire(); await stalled;
  const recovered = refresh(true);
  assert.equal(e.requests.length, 10);
  e.requests[8]({ ok: true, json: async () => [session('recovered')] });
  e.requests[9]({ ok: true, json: async () => [] }); await recovered;
  assert.equal(vm.runInContext('sessions[0].id', e.context), 'recovered');
  assert.equal(e.timers.size, 0);
});


test('malformed session entries preserve the last accepted snapshot', async () => {
  const e = inventoryFixture();
  const refresh = installSessionReader(e);
  const deliver = async snapshot => {
    const pending = refresh();
    e.requests.at(-2)({ ok: true, json: async () => snapshot });
    e.requests.at(-1)({ ok: true, json: async () => [] });
    await pending;
  };
  const accepted = session('accepted');
  await deliver([accepted]);
  assert.equal(vm.runInContext('sessions[0].id', e.context), 'accepted');
  const valid = session('candidate');
  for (const entry of [null, [], {}, { ...valid, id: '' },
    { ...valid, name: null }, { ...valid, state: null }, { ...valid, state: '' },
    { ...valid, gamepads: {} }, { ...valid, gamepads: [null] },
    { ...valid, gamepads: [{ label: 3 }] }, { ...valid, composite: {} },
    { ...valid, composite: [null] }, { ...valid, composite: [{ session: 'member' }] }]) {
    await deliver([valid, entry]);
    assert.equal(vm.runInContext('sessions.length', e.context), 1);
    assert.equal(vm.runInContext('sessions[0].id', e.context), 'accepted');
  }
  await deliver([{ ...valid, state: 'FutureState', gamepads: null, composite: null },
    { ...session('member'), gamepads: [{ usbPort: 'port', label: 'Pad', present: false }] },
    { ...session('combined'), composite: [{ session: 'member', area: 'Full' }] }]);
  assert.equal(vm.runInContext('sessions.length', e.context), 3);
  assert.equal(vm.runInContext('sessions[0].state', e.context), 'FutureState');
  await deliver([]);
  assert.equal(vm.runInContext('sessions.length', e.context), 0);
  assert.equal(vm.runInContext('sessionsLoaded', e.context), true);
});


function installSessionPolling(e) {
  const refresh = installSessionReader(e);
  const start = appSource.indexOf('function startRefresh()');
  const end = appSource.indexOf('// ── API helper', start);
  vm.runInContext(`let sessionTimer = null, logTimer = null;
    function retireLogRead() {} function fetchLogs() {}
    ${appSource.slice(start, end)}`, e.context);
  return { refresh, start: e.context.startRefresh, stop: e.context.stopRefresh,
    visible(value) { e.context.document.hidden = !value; for (const fn of e.listeners.get('visibilitychange')) fn(); } };
}

const settle = () => new Promise(resolve => setImmediate(resolve));

test('hiding retires both background dashboard reads without cancelling explicit refreshes', async () => {
  const e = inventoryFixture(), p = installSessionPolling(e);
  p.start();
  const background = p.refresh(true);
  const explicit = p.refresh();
  p.visible(false);
  assert.equal(e.signals[0].aborted, true);
  assert.equal(e.signals[1].aborted, true, 'hidden page retires shared background seats');
  assert.equal(e.signals[2].aborted, false, 'explicit session refresh stays independent');
  assert.equal(e.signals[3].aborted, false, 'explicit seat refresh stays independent');
  await p.refresh(true);
  assert.equal(e.requests.length, 4, 'hidden tab does not start a poll');
  e.requests[2]({ ok: true, json: async () => [session('explicit')] });
  e.requests[3]({ ok: true, json: async () => [] }); await explicit;
  p.visible(true);
  assert.equal(e.requests.length, 6, 'resume immediately starts new session and seat reads');
  const resumed = p.refresh(true);
  e.requests[0]({ ok: true, json: async () => [session('retired')] });
  e.requests[1]({ ok: true, json: async () => [] }); await background;
  const joined = p.refresh(true);
  assert.equal(e.requests.length, 6, 'retired completion must not clear the replacement slots');
  e.requests[4]({ ok: true, json: async () => [session('resumed')] });
  e.requests[5]({ ok: true, json: async () => [seat(1920, 1080)] });
  await Promise.all([resumed, joined]);
  assert.equal(vm.runInContext('sessions[0].id', e.context), 'resumed');
  assert.equal(vm.runInContext('seats.length', e.context), 1);
  p.stop();
  assert.equal(e.timers.size, 0);
  assert.equal(e.intervals.size, 0);
});

test('hidden seat polling retires delayed decoding and preserves the accepted monitor geometry', async () => {
  const e = inventoryFixture();
  const running = { ...seat(1920, 1080), state: 'Running' };
  e.context.assigned = [running];
  vm.runInContext("seats = assigned; activeTab = 'seats'; renderSeats = () => {}; seatTimer = 1;", e.context);
  const display = monitor(3440, 1440);
  await deliverInventory(e, { ...fixtureInventory(), monitors: [display] });
  await deliverInventory(e, { ...fixtureInventory(), monitors: [] });
  const poll = vm.runInContext('pollSeats', e.context);
  const old = poll();
  let finish, started;
  const decoding = new Promise(resolve => { started = resolve; });
  e.requests.at(-1)({ ok: true, json: () => new Promise(resolve => { finish = resolve; started(); }) });
  await decoding;
  const signal = e.signals.at(-1);
  const visible = value => {
    e.context.document.hidden = !value;
    for (const fn of e.listeners.get('visibilitychange')) fn();
  };
  visible(false);
  assert.equal(signal.aborted, true);
  await poll();
  assert.equal(e.requests.length, 3);
  visible(true);
  assert.equal(e.requests.length, 4);
  const replacement = poll();
  finish([{ ...running, state: 'Stopped' }]); await old;
  assert.deepEqual(displayedInventory(e).monitors, [display]);
  const joined = poll();
  assert.equal(e.requests.length, 4, 'retired decode cannot clear the replacement slot');
  e.requests.at(-1)({ ok: true, json: async () => [running] });
  await Promise.all([replacement, joined]);
  assert.deepEqual(displayedInventory(e).monitors, [display]);
  assert.equal(e.timers.size, 0);
});

test('stopping during seat wait suppresses publication and restarting is idempotent', async () => {
  const e = inventoryFixture(), p = installSessionPolling(e);
  p.start(); p.start();
  assert.equal(e.intervals.size, 1);
  const old = p.refresh(true);
  e.requests[0]({ ok: true, json: async () => [session('retired')] });
  await settle();
  assert.equal(e.timers.size, 1, 'session decoding completed; only seat deadline remains');
  p.stop();
  assert.equal(e.signals[0].aborted, true);
  e.requests[1]({ ok: true, json: async () => [] }); await old;
  assert.equal(vm.runInContext('sessionsLoaded', e.context), false);
  p.start();
  const resumed = p.refresh(true);
  e.requests[2]({ ok: true, json: async () => [session('resumed')] });
  e.requests[3]({ ok: true, json: async () => [] }); await resumed;
  assert.equal(vm.runInContext('sessions[0].id', e.context), 'resumed');
  p.stop();
  assert.equal(e.timers.size, 0);
  assert.equal(e.intervals.size, 0);
});

test('hiding during decoding retires the result and hidden initialization waits for visibility', async () => {
  const e = inventoryFixture(), p = installSessionPolling(e);
  p.visible(false); p.start();
  assert.equal(e.requests.length, 0);
  p.visible(true);
  const old = p.refresh(true);
  let finish, started;
  const decoding = new Promise(resolve => { started = resolve; });
  e.requests[0]({ ok: true, json: () => new Promise(resolve => { finish = resolve; started(); }) });
  e.requests[1]({ ok: true, json: async () => [] }); await decoding;
  p.visible(false);
  assert.equal(e.signals[0].aborted, true);
  await old;
  assert.equal(vm.runInContext('sessionsLoaded', e.context), false);
  p.visible(true);
  const resumed = p.refresh(true);
  e.requests[2]({ ok: true, json: async () => [session('resumed')] });
  e.requests[3]({ ok: true, json: async () => [] }); await resumed;
  finish([session('retired')]); await settle();
  assert.equal(vm.runInContext('sessions[0].id', e.context), 'resumed');
  p.stop();
  assert.equal(e.timers.size, 0);
});

function seatGeometryEditor() {
  const assigned = seat(960, 1080, 'Left');
  const form = { Area: { value: 'Left' }, Width: { value: 960 }, Height: { value: 1080 },
    SessionId: { value: '', selectedOptions: [] }, Name: { value: 'Fixture' },
    AudioOut: { value: '' }, AudioIn: { value: '' }, Monitor: { selectedOptions: [] } };
  const elements = { 'seat-form': form, 'seat-preview': {}, 'seat-devices': {} };
  const result = {};
  const context = vm.createContext({
    window: { addEventListener() {} },
    document: { addEventListener() {}, getElementById: id => elements[id], querySelectorAll: () => [] },
    t: key => key, esc: String, uiIcon: () => '', assigned, form, result,
    setPreview: (_box, html) => { result.preview = html; },
  });
  vm.runInContext(source + `
    editingSeat = assigned; seats = [assigned];
    fillSelect = (id, options, selected) => {
      if (id !== 'seat-monitor') return;
      const option = options.find(o => o.v === selected);
      result.option = option;
      form.Monitor.selectedOptions = [{ dataset: { info: JSON.stringify(option.data) } }];
    };
    updateSeatModeFields = () => updateSeatModePlaceholders();
    updateSeatTestButtons = () => {}; updateSeatInputHint = () => {};
    globalThis.render = monitors => {
      seatInventory = { monitors, audioOutputs: [], audioInputs: [], devices: [] };
      renderSeatInventory({ monitor: assigned.monitor.devicePath, area: 'Left', devices: new Set() });
    };`, context);
  return { form, result, render: context.render };
}

test('seat editor preserves assigned dimensions without inferring missing full-monitor geometry', () => {
  const { form, result, render } = seatGeometryEditor();
  render([]);
  assert.equal(result.option.v, 'display-fixture');
  assert.equal(form.Width.placeholder, 'seat.modeAuto');
  assert.equal(form.Height.placeholder, 'seat.modeAuto');
  assert.match(result.preview, /width:146px/);
  assert.equal(form.Width.value, 960);
  assert.equal(form.Height.value, 1080);
  render([monitor(3441, 1441)]);
  assert.match(result.option.label, /3441×1441/);
  assert.equal(form.Width.placeholder, 1720);
  assert.equal(form.Height.placeholder, 1441);
  assert.match(result.preview, /width:170px/);
  render([]);
  assert.equal(form.Width.placeholder, 'seat.modeAuto');
  assert.equal(form.Height.placeholder, 'seat.modeAuto');
  assert.equal(form.Width.value, 960);
  assert.equal(form.Height.value, 1080);
});

test('seat editor uses the monitor map geometry checks for labels and previews', () => {
  const { form, result, render } = seatGeometryEditor();
  for (const [w, h] of [[1920, 0], [0, 1080], [-1920, 1080], [1920, undefined], [1920, 1080.5], ['1920', 1080], [Infinity, 1080]]) {
    render([monitor(w, h)]);
    assert.doesNotMatch(result.option.label, /×/);
    assert.equal(form.Width.placeholder, 'seat.modeAuto');
    assert.equal(form.Height.placeholder, 'seat.modeAuto');
    assert.match(result.preview, /width:146px/);
  }
});

function seatInventoryRefreshFixture() {
  const previous = { ...fixtureInventory(), audioInputs: [{ id: 'fixture-mic', name: 'Fixture microphone' }] };
  const form = { Monitor: { value: 'display-fixture' }, Area: { value: 'Left' },
    AudioOut: { value: 'fixture-audio' }, AudioIn: { value: 'fixture-mic' } };
  Object.assign(form, { Id: {}, Name: { focus() {} }, ExclusiveSession: {}, AutoStart: {}, Width: {}, Height: {}, RefreshHz: {} });
  const button = { disabled: false };
  form.querySelector = () => ({ disabled: false });
  const elements = { 'seat-form': form, 'seat-refresh': button, 'seat-modal-title': {}, 'seat-error': { style: {} },
    'seat-running-note': { classList: { toggle() {} } } };
  const renders = [], notices = [], requests = [], signals = [], timers = new Map(), paths = [];
  const modal = { visible: false };
  const a = { ...seat(1920, 1080), id: 'seat-a', name: 'Seat A' };
  const b = { ...seat(2560, 1440), id: 'seat-b', name: 'Seat B' };
  let nextTimer = 0;
  const checked = [{ value: 'fixture-port' }];
  const context = vm.createContext({
    window: { addEventListener() {} },
    document: { addEventListener() {}, getElementById: id => elements[id],
      querySelectorAll: () => checked },
    show: () => { modal.visible = true; }, hide: () => { modal.visible = false; },
    sessions: [{ id: 'session-fixture', name: 'Fixture session' }], a, b,
    AbortController,
    setTimeout(fn, ms) { timers.set(++nextTimer, { fn, ms }); return nextTimer; },
    clearTimeout(id) { timers.delete(id); },
    api: (_method, path, _body, signal) => new Promise(resolve => { requests.push(resolve); signals.push(signal); paths.push(path); }),
    toast: (...args) => notices.push(args), t: key => key,
    previous, renders,
  });
  vm.runInContext(source + `\nseatInventory = previous; seats = [a, b];
    fillSelect = () => {}; startIdentify = () => {}; stopIdentify = () => {}; stopMicMeter = () => {}; setMicStatus = () => {};
    renderSeatInventory = keep => renders.push({ inventory: seatInventory, keep });`, context);
  return { button, form, previous, renders, notices, requests, signals, timers, checked, modal, paths,
    open: id => vm.runInContext('openSeatModal(' + JSON.stringify(id) + ')', context),
    close: () => vm.runInContext('closeSeatModal()', context),
    editing: () => vm.runInContext('editingSeat?.id', context),
    expire() {
      const item = [...timers].find(([, timer]) => timer.ms === 8000);
      assert.ok(item, 'expected editor inventory deadline');
      timers.delete(item[0]); item[1].fn();
    },
    snapshot: () => vm.runInContext('seatInventory', context),
    refresh: () => vm.runInContext('refreshSeatInventory()', context),
    initial: () => vm.runInContext('loadSeatInventory()', context),
  };
}

test('failed editor inventory refresh preserves the accepted inventory and unsaved selections', async () => {
  const e = seatInventoryRefreshFixture();
  for (const response of [null, { ok: false }, { ok: true, json: async () => { throw new Error('decode failure'); } },
    { ok: true, json: async () => ({ monitors: [], devices: [] }) }]) {
    const pending = e.refresh();
    assert.equal(e.button.disabled, true);
    e.requests.at(-1)(response);
    await pending;
    assert.equal(e.button.disabled, false);
    assert.equal(e.snapshot(), e.previous);
    assert.equal(e.renders.length, 0);
  }
  const pending = e.refresh();
  const fresh = { monitors: [], devices: [], audioOutputs: [], audioInputs: [] };
  e.requests.at(-1)({ ok: true, json: async () => fresh });
  await pending;
  assert.equal(e.snapshot(), fresh);
  assert.equal(e.button.disabled, false);
  assert.equal(e.renders.length, 1);
  assert.equal(e.renders[0].keep.monitor, 'display-fixture');
  assert.equal(e.renders[0].keep.mic, 'fixture-mic');
  assert.deepEqual([...e.renders[0].keep.devices], ['fixture-port']);
});

test('initial editor inventory failure does not reuse an earlier editor inventory', async () => {
  const e = seatInventoryRefreshFixture();
  const pending = e.initial();
  e.requests.at(-1)({ ok: true, json: async () => { throw new Error('decode failure'); } });
  await pending;
  assert.deepEqual(JSON.parse(JSON.stringify(e.snapshot())), { monitors: [], devices: [], audioOutputs: [], audioInputs: [] });
});


test('editor inventory deadlines cover transport and decoding and allow retry', async () => {
  const e = seatInventoryRefreshFixture();
  const stalled = e.refresh();
  e.expire();
  await stalled;
  assert.equal(e.signals[0].aborted, true);
  assert.equal(e.button.disabled, false);
  assert.equal(e.snapshot(), e.previous);
  assert.equal(e.renders.length, 0);
  assert.equal(e.notices.length, 1);
  const decoding = e.refresh();
  let finish, started;
  const entered = new Promise(resolve => { started = resolve; });
  e.requests[1]({ ok: true, json: () => new Promise(resolve => { finish = resolve; started(); }) });
  await entered;
  e.expire();
  await decoding;
  assert.equal(e.signals[1].aborted, true);
  assert.equal(e.button.disabled, false);
  assert.equal(e.snapshot(), e.previous);
  const retry = e.refresh();
  const fresh = { monitors: [], devices: [], audioOutputs: [] };
  e.requests[2]({ ok: true, json: async () => fresh });
  await retry;
  finish(e.previous);
  e.requests[0](inventoryResponse(1920));
  await settle();
  assert.equal(e.snapshot(), fresh);
  assert.equal(e.renders.length, 1);
  assert.equal(e.timers.size, 0);
});

test('successful inventory refresh reads the latest unsaved choices', async () => {
  const e = seatInventoryRefreshFixture();
  const pending = e.refresh();
  e.form.Monitor.value = 'new-display';
  e.form.Area.value = 'Right';
  e.form.AudioOut.value = 'new-audio';
  e.form.AudioIn.value = 'new-mic';
  e.checked[0].value = 'new-port';
  e.requests[0]({ ok: true, json: async () => e.previous });
  await pending;
  const keep = e.renders[0].keep;
  assert.equal(keep.monitor, 'new-display');
  assert.equal(keep.area, 'Right');
  assert.equal(keep.audio, 'new-audio');
  assert.equal(keep.mic, 'new-mic');
  assert.deepEqual([...keep.devices], ['new-port']);
});


test('superseded editor openings cannot publish stale inventory or form identity', async () => {
  const e = seatInventoryRefreshFixture();
  const first = e.open('seat-a');
  const second = e.open('seat-b');
  const fresh = { monitors: [], audioOutputs: [], devices: [] };
  assert.deepEqual(e.paths, ['/api/seats/inventory?seatId=seat-a', '/api/seats/inventory?seatId=seat-b']);
  e.requests[1]({ ok: true, json: async () => fresh });
  await second;
  e.requests[0]({ ok: true, json: async () => e.previous });
  await first;
  assert.equal(e.form.Id.value, 'seat-b');
  assert.equal(e.editing(), 'seat-b');
  assert.equal(e.snapshot(), fresh);
  assert.equal(e.renders.length, 1);
  assert.equal(e.signals[0].aborted, true);
  assert.equal(e.timers.size, 0);
});

test('closing a pending editor opening prevents it from reopening after decoding', async () => {
  const e = seatInventoryRefreshFixture();
  const opening = e.open('seat-a');
  let finish, started;
  const entered = new Promise(resolve => { started = resolve; });
  e.requests[0]({ ok: true, json: () => new Promise(resolve => { finish = resolve; started(); }) });
  await entered;
  e.close();
  finish(e.previous);
  await opening;
  assert.equal(e.modal.visible, false);
  assert.equal(e.editing(), undefined);
  assert.equal(e.renders.length, 0);
  assert.equal(e.signals[0].aborted, true);
  assert.equal(e.notices.length, 0);
  assert.equal(e.timers.size, 0);
});

test('retired editor refresh cannot repaint or release a replacement refresh button', async () => {
  const e = seatInventoryRefreshFixture();
  const opened = e.open('seat-a');
  e.requests[0]({ ok: true, json: async () => e.previous });
  await opened;
  const old = e.refresh();
  e.close();
  const reopened = e.open('seat-b');
  const fresh = { monitors: [], audioOutputs: [], devices: [] };
  e.requests[2]({ ok: true, json: async () => fresh });
  await reopened;
  const current = e.refresh();
  e.requests[1]({ ok: true, json: async () => e.previous });
  await old;
  assert.equal(e.button.disabled, true);
  assert.equal(e.snapshot(), fresh);
  assert.equal(e.renders.length, 2);
  assert.equal(e.signals[1].aborted, true);
  e.requests[3]({ ok: true, json: async () => fresh });
  await current;
  assert.equal(e.button.disabled, false);
  assert.equal(e.renders.length, 3);
  assert.equal(e.notices.length, 0);
  assert.equal(e.timers.size, 0);
});
