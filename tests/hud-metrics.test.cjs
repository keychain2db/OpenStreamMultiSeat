const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/hud.js'), 'utf8');

function metricsFixture() {
  const nodes = new Map();
  let language = '';
  const focusCalls = [];
  const body = {};
  const card = { dataset: { id: 'fixture' }, focus() { document.activeElement = this; focusCalls.push(this); } };
  const document = {
    getElementById(id) {
      if (!nodes.has(id)) nodes.set(id, { style: {}, html: '', writes: 0,
        get innerHTML() { return this.html; },
        set innerHTML(value) { this.html = value; this.writes++; },
        addEventListener() {}, contains: el => id === 'hud-list' && el === card,
        querySelector: () => id === 'hud-list' ? card : null });
      return nodes.get(id);
    },
    querySelectorAll: () => [], addEventListener() {}, activeElement: {}, body,
  };
  const context = vm.createContext({
    document, window: {}, CSS: { escape: value => value }, I18n: { ready: Promise.resolve(false) },
    t: (key, args) => language + (args ? `${key}: ${args.used ?? ''}/${args.total ?? ''}` : key),
  });
  vm.runInContext(source, context);
  return { nodes, focusCalls, body, focus: el => { document.activeElement = el; }, language: value => { language = value; },
    render(pc, sessions = []) {
      context.pc = pc; context.sessions = sessions;
      vm.runInContext('render({pc, sessions});', context);
      return { pc: nodes.get('hud-pc').innerHTML, sessions: nodes.get('hud-list').innerHTML };
    } };
}

function renderMetrics(pc, sessions = []) {
  return metricsFixture().render(pc, sessions);
}

const validPc = { cpu: 0, gpu: 70, gpuEncode: 90, memUsedGb: 8, memTotalGb: 16 };

test('HUD preserves valid zero, threshold and memory readings', () => {
  const html = renderMetrics(validPc).pc;
  assert.match(html, /<b>0%<\/b>/);
  assert.match(html, /<b>70%<\/b>.*?hud-bar hud-warn/s);
  assert.match(html, /<b>90%<\/b>.*?hud-bar hud-bad/s);
  assert.match(html, /<b>hud\.memValue: 8\.0\/16<\/b>.*?width:50%/s);
  const idle = renderMetrics({ ...validPc, memUsedGb: 0 }).pc;
  assert.match(idle, /<b>hud\.memValue: 0\.0\/16<\/b>/);
});

test('HUD does not coerce invalid utilization to numeric observations', () => {
  for (const invalid of [null, undefined, '50', false, NaN, Infinity, -1, 101]) {
    const { pc, sessions } = renderMetrics({ ...validPc, cpu: invalid, gpu: invalid, gpuEncode: invalid }, [
      { id: 'fixture', name: 'Fixture', devices: [], cpu: invalid, gpu: invalid, gpuEncode: invalid },
    ]);
    assert.equal((pc.match(/<b>—<\/b>/g) || []).length, 3, String(invalid));
    assert.equal((sessions.match(/<b>—<\/b>/g) || []).length, 3, String(invalid));
    assert.doesNotMatch(pc + sessions, /NaN%|Infinity%/);
  }
});

test('HUD renders unavailable or inconsistent memory without inventing capacity', () => {
  for (const [used, total] of [[0, 0], [1, 0], [17, 16], [-1, 16], [NaN, 16], [1, Infinity], [null, 16], ['8', 16], [undefined, undefined]]) {
    const html = renderMetrics({ ...validPc, memUsedGb: used, memTotalGb: total }).pc;
    assert.match(html, /hud\.memory<\/span><b>—<\/b>.*?width:0%/s, `${used}/${total}`);
    assert.doesNotMatch(html, /hud\.memValue/);
    assert.match(html, /<b>70%<\/b>/);
  }
});


test('HUD does not replace unchanged system meter markup on repeated samples', () => {
  const f = metricsFixture();
  const first = f.render(validPc).pc;
  const node = f.nodes.get('hud-pc');
  for (let i = 0; i < 29; i++) assert.equal(f.render({ ...validPc }).pc, first);
  assert.equal(node.writes, 1);
});

test('HUD updates system meters when values, availability or translated labels change', () => {
  const f = metricsFixture();
  f.render(validPc);
  const node = f.nodes.get('hud-pc');
  assert.match(f.render({ ...validPc, cpu: 12 }).pc, /<b>12%<\/b>/);
  assert.match(f.render({ ...validPc, cpu: null }).pc, /<b>—<\/b>/);
  f.language('translated:');
  assert.match(f.render({ ...validPc, cpu: null }).pc, /translated:hud\.cpu/);
  assert.equal(node.writes, 4);
});

test('HUD preserves unchanged session markup across repeated observations', () => {
  const f = metricsFixture();
  const session = { id: 'fixture', name: 'Fixture', devices: [], cpu: 25 };
  const first = f.render(validPc, [session]).sessions;
  const node = f.nodes.get('hud-list');
  for (let i = 0; i < 29; i++) assert.equal(f.render(validPc, [{ ...session }]).sessions, first);
  assert.equal(node.writes, 1);
  assert.match(f.render(validPc, [{ ...session, cpu: 26 }]).sessions, /<b>26%<\/b>/);
  f.language('translated:');
  assert.match(f.render(validPc, [{ ...session, cpu: 26 }]).sessions, /translated:hud\.cpu/);
  assert.equal(node.writes, 3);
  assert.equal(f.render(validPc, []).sessions, '');
  assert.equal(node.writes, 4);
});

test('HUD leaves existing focus alone on unchanged observations and restores it after changes', () => {
  const f = metricsFixture();
  const session = { id: 'fixture', name: 'Fixture', devices: [], cpu: 25 };
  f.focus(f.body);
  f.render(validPc, [session]);
  assert.equal(f.focusCalls.length, 1);
  f.render(validPc, [session]);
  assert.equal(f.focusCalls.length, 1);
  f.render(validPc, [{ ...session, cpu: 26 }]);
  assert.equal(f.focusCalls.length, 2);
  f.focus(f.body);
  f.render(validPc, [{ ...session, cpu: 26 }]);
  assert.equal(f.focusCalls.length, 3);
  f.focus({});
  f.render(validPc, [{ ...session, cpu: 27 }]);
  assert.equal(f.focusCalls.length, 3);
});
