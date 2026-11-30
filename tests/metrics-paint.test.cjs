const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/insights.js'), 'utf8');

function fixture(sessions, ids) {
  const cards = ids.map(id => ({ dataset: { metrics: id }, html: 'old', writes: 0,
    get innerHTML() { return this.html; },
    set innerHTML(value) { this.html = value; this.writes++; } }));
  const context = vm.createContext({ sessions,
    document: { addEventListener() {}, querySelectorAll: () => cards },
    window: { addEventListener() {} }, byId: () => null });
  vm.runInContext(source + '\nmetricsInner = s => s.name;', context);
  return { cards, paint: () => vm.runInContext('Metrics.paint()', context),
    replace: value => { context.sessions = value; } };
}

test('metrics repaint indexes session identifiers once for many visible cards', () => {
  let reads = 0;
  const count = 128;
  const sessions = Array.from({ length: count }, (_, i) => ({
    get id() { reads++; return String(i); }, name: `Session ${i}` }));
  const f = fixture(sessions, sessions.map((_, i) => String(count - 1 - i)));
  f.paint();
  assert.deepEqual(f.cards.map(c => c.html), sessions.map(s => s.name).reverse());
  assert.equal(reads, count);
});

test('metrics repaint preserves first matches, clears absent cards and avoids unchanged writes', () => {
  const f = fixture([{ id: 'a', name: 'first' }, { id: 'a', name: 'duplicate' },
    { id: 'b', name: 'second' }], ['a', 'b', 'missing']);
  f.paint();
  assert.deepEqual(f.cards.map(c => c.html), ['first', 'second', '']);
  f.paint();
  assert.deepEqual(f.cards.map(c => c.writes), [1, 1, 1]);
  f.replace([{ id: 'b', name: 'updated' }]);
  f.paint();
  assert.deepEqual(f.cards.map(c => c.html), ['', 'updated', '']);
  assert.deepEqual(f.cards.map(c => c.writes), [2, 2, 1]);
});

test('metrics repaint does not scan sessions when no metrics cards exist', () => {
  const f = fixture([{ get id() { assert.fail('unnecessary session lookup'); } }], []);
  f.paint();
});

function encoderLabels(names) {
  const context = vm.createContext({ names, document: { addEventListener() {} },
    window: { addEventListener() {} } });
  return Array.from(vm.runInContext(source + '\nnames.map(encoderLabel);', context));
}

test('encoder display preserves established labels and identifies declared Apollo encoder names', () => {
  const cases = [['h264_nvenc', 'H.264 · NVENC'], ['HEVC_QSV', 'HEVC · Quick Sync'],
    ['av1_amf', 'AV1 · AMF'], ['h264_mf', 'H.264 · Media Foundation'],
    ['libx264', 'H.264 · CPU'], ['libx265', 'HEVC · CPU'], ['libsvtav1', 'AV1 · CPU'],
    ['h264_vaapi', 'H.264 · VAAPI'], ['hevc_videotoolbox', 'HEVC · VideoToolbox']];
  assert.deepEqual(encoderLabels(cases.map(([name]) => name)), cases.map(([, label]) => label));
});

test('encoder display does not infer a codec or hardware family from an unknown name', () => {
  const names = ['nvenc', 'software', 'libunknown', 'vp9_qsv', 'custom265', 'av1_future', 'custom_nvenc', '', null];
  assert.deepEqual(encoderLabels(names), [...names.slice(0, -2), '', '']);
});

function encoderCard(observation) {
  const context = vm.createContext({ observation, document: { addEventListener() {} },
    window: { addEventListener() {} }, esc: String, uiIcon: () => '',
    t: (key, args) => args ? `${key}:${args.name}` : key });
  return vm.runInContext(source + '\nMetrics.last = { sessions: { fixture: observation } };\nmetricsInner({ id: "fixture" });', context);
}

test('detected software encoder retains its warning chip without claiming active CPU encoding', () => {
  const html = encoderCard({ cpu: 0, gpu: null, gpuEncode: null, encoder: 'libx264',
    software: true, encoderActive: false });
  assert.match(html, /chip-encoder warn/);
  assert.match(html, /metrics\.encoderFound:libx264/);
  assert.doesNotMatch(html, /metrics\.software|role="alert"/);
});

test('active software encoder keeps the existing alert while hardware encoding does not', () => {
  const sample = { cpu: 20, gpu: 5, gpuEncode: null, encoder: 'libx264',
    software: true, encoderActive: true };
  const software = encoderCard(sample);
  assert.match(software, /metrics\.encoderActive:libx264/);
  assert.match(software, /role="alert"/);
  assert.match(software, /metrics\.software:libx264/);
  const hardware = encoderCard({ ...sample, encoder: 'h264_nvenc', software: false });
  assert.match(hardware, /metrics\.encoderActive:h264_nvenc/);
  assert.doesNotMatch(hardware, /role="alert"|chip-encoder warn/);
});
