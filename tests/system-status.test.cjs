const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/app.js'), 'utf8');

function fixture() {
  const nodes = new Map();
  for (const id of ['rdp-pill', 'vigem-pill', 'hidhide-pill', 'sys-pill', 'sys-pill-state']) {
    const classes = new Set(['status-pill']);
    classes.contains = c => classes.has(c);
    classes.remove = (...cs) => cs.forEach(c => classes.delete(c));
    nodes.set(id, { classList: classes, textContent: '' });
  }
  const context = vm.createContext({ document: { getElementById: id => nodes.get(id) },
    t: (key, args) => args ? `${key}:${args.n}` : key });
  const start = source.indexOf('function updateSystemPill()');
  vm.runInContext(source.slice(start, source.indexOf('\n// ── Pestañas:', start)), context);
  return {
    set(id, status) {
      const c = nodes.get(`${id}-pill`).classList;
      c.clear(); c.add('status-pill');
      if (status) c.add(`status-pill-${status}`);
    },
    remove(id) { nodes.delete(`${id}-pill`); },
    update() {
      context.updateSystemPill();
      return { classes: [...nodes.get('sys-pill').classList].filter(c => c !== 'status-pill'),
        text: nodes.get('sys-pill-state').textContent };
    },
  };
}

function healthy(f) { for (const id of ['rdp', 'vigem', 'hidhide']) f.set(id, 'ok'); }

test('system status remains pending until every component is ready', () => {
  const f = fixture(); healthy(f); f.set('rdp', 'pending');
  assert.deepEqual(f.update(), { classes: ['status-pill-pending'], text: 'rdp.state.pending' });
  f.set('rdp', 'ok');
  assert.deepEqual(f.update(), { classes: ['status-pill-ok'], text: 'nav.systemOk' });
});

test('unknown or missing component clears previous aggregate status', () => {
  const f = fixture(); healthy(f); f.update(); f.set('rdp', 'future');
  assert.deepEqual(f.update(), { classes: [], text: '…' });
  f.set('rdp', 'ok'); f.update(); f.remove('vigem');
  assert.deepEqual(f.update(), { classes: [], text: '…' });
});

test('working and known issues retain existing precedence over pending', () => {
  const f = fixture(); healthy(f); f.set('rdp', 'pending'); f.set('vigem', 'missing');
  assert.deepEqual(f.update(), { classes: ['status-pill-warn'], text: 'nav.systemIssues:1' });
  f.set('hidhide', 'broken');
  assert.deepEqual(f.update(), { classes: ['status-pill-warn'], text: 'nav.systemIssues:2' });
  f.set('hidhide', 'working');
  assert.deepEqual(f.update(), { classes: ['status-pill-working'], text: 'rdp.state.working' });
});

test('unknown state clears a previously pending or healthy indicator', () => {
  const f = fixture(); healthy(f); f.set('rdp', 'pending'); f.update(); f.set('vigem', null);
  assert.deepEqual(f.update(), { classes: [], text: '…' });
});
