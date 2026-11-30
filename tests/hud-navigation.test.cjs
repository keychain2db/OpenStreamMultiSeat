const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/hud.js'), 'utf8');

function fixture() {
  const focusCalls = [], listeners = new Map(), nodes = new Map();
  const document = {
    activeElement: {},
    getElementById(id) {
      if (!nodes.has(id)) nodes.set(id, { style: {}, addEventListener() {} });
      return nodes.get(id);
    },
    querySelectorAll: selector => selector === '.hud-nav' ? items : [],
    addEventListener: (name, fn) => listeners.set(name, fn),
  };
  function item(id, { hidden = false, noLayout = false } = {}) {
    return { id, offsetParent: noLayout ? null : {}, closest: () => hidden ? {} : null,
      focus() { document.activeElement = this; focusCalls.push(id); } };
  }
  const first = item('first'), last = item('last'), hidden = item('hidden', { hidden: true });
  const items = [item('no-layout', { noLayout: true }), first, hidden, last];
  let message;
  const context = vm.createContext({ document, I18n: { ready: Promise.resolve(false) },
    window: { chrome: { webview: { addEventListener: (_, fn) => { message = fn; } } } } });
  vm.runInContext(source, context);
  return { first, last, hidden, items, focusCalls, focus: el => { document.activeElement = el; },
    key(key) { let prevented = false; listeners.get('keydown')({ key, preventDefault() { prevented = true; } }); assert.equal(prevented, true); },
    pad: button => message({ data: { type: 'pad', button } }),
  };
}

test('HUD forward navigation enters at the first visible item when focus is outside the list', () => {
  const f = fixture();
  f.key('ArrowDown');
  f.focus({}); f.key('ArrowRight');
  f.focus(f.hidden); f.pad('down');
  f.focus({}); f.pad('right');
  assert.deepEqual(f.focusCalls, ['first', 'first', 'first', 'first']);
});

test('HUD backward entry and cyclic navigation skip hidden and unlaid items', () => {
  const f = fixture();
  f.key('ArrowUp'); f.key('ArrowUp'); f.key('ArrowUp');
  f.pad('right'); f.pad('right');
  f.focus({}); f.pad('left');
  assert.deepEqual(f.focusCalls, ['last', 'first', 'last', 'first', 'last', 'last']);
});

test('HUD navigation tolerates no eligible items or a single eligible item', () => {
  const f = fixture();
  f.items.splice(0, f.items.length, f.hidden);
  f.key('ArrowDown'); f.pad('up');
  assert.deepEqual(f.focusCalls, []);
  f.items.push(f.first);
  f.key('ArrowDown'); f.pad('up');
  assert.deepEqual(f.focusCalls, ['first', 'first']);
});
