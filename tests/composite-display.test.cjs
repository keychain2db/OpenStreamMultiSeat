const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/composites.js'), 'utf8');

function chip(member, composite) {
  const context = vm.createContext({
    sessions: composite ? [composite] : [], member,
    t: (key, args) => `${key}:${args.n ?? ''}:${args.name}`,
    esc: value => String(value),
  });
  return vm.runInContext(source + '\ncompositeMemberChip(member);', context);
}

const member = { id: 'member-b', compositeOf: 'composite-fixture' };
const composite = { id: 'composite-fixture', name: 'Fixture', composite: [
  { session: 'member-a', area: 'Left' }, { session: 'member-b', area: 'Right' },
] };

test('confirmed membership preserves actual slot order and highlighted area', () => {
  const html = chip(member, composite);
  assert.match(html, /comp.memberChip_title:2:Fixture/);
  assert.match(html, /class="used" style="grid-area:1\/1\/3\/2"/);
  assert.match(html, /class="own" style="grid-area:1\/2\/3\/3"/);
});

test('unconfirmed membership does not display a slot or paused-stream claim', () => {
  for (const slots of [[], [composite.composite[0]], null, undefined, {}]) {
    assert.equal(chip(member, { ...composite, composite: slots }), '');
  }
});

test('missing composite or absent membership remains undisplayed', () => {
  assert.equal(chip(member, null), '');
  assert.equal(chip({ id: member.id }, composite), '');
});

// A select rejects a value that is absent from its options, just as the browser does.
function resolutionEditor(additional = []) {
  const elements = new Map();
  const requests = [], notices = [];
  let visible = false, loads = 0;
  const makeOption = () => ({ value: '', textContent: '' });
  const select = {
    options: ['1280x720', '1920x1080', '2560x1440', '3840x2160'].map(value => ({ value })),
    selected: '',
    get value() { return this.selected; },
    set value(value) { this.selected = this.options.some(o => o.value === value) ? value : ''; },
    replaceChildren(...options) { this.options = options; this.selected = options[0]?.value || ''; },
  };
  elements.set('comp-res', select);
  elements.set('comp-submit', { disabled: false });
  const fixtures = [
    { ...composite, rdpWidth: 3440, rdpHeight: 1440 },
    { ...composite, id: 'other', name: 'Other', rdpWidth: 1600, rdpHeight: 900 },
    { ...composite, id: 'preset', rdpWidth: 2560, rdpHeight: 1440 },
    { ...composite, id: 'invalid', rdpWidth: 0, rdpHeight: 1440 },
  ];
  const context = vm.createContext({
    sessions: [...fixtures, ...additional, { id: 'member-a' }, { id: 'member-b' }],
    byId(id) {
      if (!elements.has(id)) elements.set(id, { style: {}, value: '', focus() {} });
      return elements.get(id);
    },
    document: { createElement: makeOption },
    t: (key, args) => key === 'comp.pad' ? `${key}:${args.n}` : key, esc: String, uiIcon: () => '',
    show() { visible = true; }, hide() { visible = false; }, stopRefresh() {}, startRefresh() {},
    toast: (...args) => notices.push(args), loadSessions() { loads++; },
    api: () => new Promise(resolve => requests.push(resolve)),
    I18n: { responseError: res => res.text() },
  });
  vm.runInContext(source, context);
  return { select, elements, requests, notices, get visible() { return visible; }, get loads() { return loads; },
    open: id => vm.runInContext(`openCompositeModal(${JSON.stringify(id)})`, context),
    close: () => vm.runInContext('closeCompositeModal()', context),
    submit: () => vm.runInContext('submitComposite({ preventDefault() {} })', context) };
}

test('editing a composite preserves its existing non-preset resolution without leaking options', () => {
  const { select, open } = resolutionEditor();
  open(composite.id);
  assert.equal(select.value, '3440x1440');
  assert.equal(select.options.length, 5);
  assert.equal(select.options[4].textContent, '3440×1440');
  open('other');
  assert.equal(select.value, '1600x900');
  assert.equal(select.options.length, 5);
  assert.ok(!select.options.some(o => o.value === '3440x1440'));
  open('preset');
  assert.equal(select.value, '2560x1440');
  assert.equal(select.options.length, 4);
  open('invalid');
  assert.equal(select.value, '1920x1080');
  open(null);
  assert.equal(select.value, '1920x1080');
  assert.equal(select.options.length, 4);
});


test('duplicate submissions from one composite editor are suppressed', async () => {
  const e = resolutionEditor();
  e.open(composite.id);
  const first = e.submit(), second = e.submit();
  const count = e.requests.length;
  for (const resolve of e.requests) resolve({ ok: true });
  await Promise.all([first, second]);
  assert.equal(count, 1);
  assert.equal(e.elements.get('comp-submit').disabled, false);
});

test('retired composite save success does not close a replacement editor', async () => {
  const e = resolutionEditor();
  e.open(composite.id);
  const first = e.submit();
  e.close();
  e.open('other');
  e.requests[0]({ ok: true });
  await first;
  assert.equal(e.visible, true);
  assert.equal(e.elements.get('comp-name').value, 'Other');
  assert.equal(e.select.value, '1600x900');
  assert.equal(e.loads, 1);
});

test('retired composite save failure does not change the replacement editor or unlock its save', async () => {
  const e = resolutionEditor();
  e.open(composite.id);
  const first = e.submit();
  e.close();
  e.open('other');
  const second = e.submit();
  e.requests[0]({ ok: false, text: async () => 'Previous save failed' });
  await first;
  const error = e.elements.get('comp-error'), button = e.elements.get('comp-submit');
  assert.equal(error.style.display, 'none');
  assert.equal(button.disabled, true);
  assert.deepEqual(e.notices, [['Previous save failed', true]]);
  e.requests[1]({ ok: false, text: async () => 'Current save failed' });
  await second;
  assert.equal(error.textContent, 'Current save failed');
  assert.equal(error.style.display, '');
  assert.equal(button.disabled, false);
});


test('editing an unsupported saved layout does not replace the current editor', () => {
  const unsupported = { ...composite, id: 'unsupported', name: 'Unsupported', composite: [
    { session: 'member-a', area: 'TopLeft' }, { session: 'member-b', area: 'Right' },
  ] };
  const e = resolutionEditor([unsupported]);
  e.open('other');
  e.open(unsupported.id);
  assert.equal(e.visible, true);
  assert.equal(e.elements.get('comp-name').value, 'Other');
  assert.equal(e.select.value, '1600x900');
  assert.deepEqual(e.notices, [['error.request', true]]);
  assert.equal(e.requests.length, 0);
});

test('editing a saved layout with noncanonical slot order does not silently reorder it', () => {
  const reversed = { ...composite, id: 'reversed', composite: [...composite.composite].reverse() };
  const e = resolutionEditor([reversed]);
  e.open(reversed.id);
  assert.equal(e.visible, false);
  assert.deepEqual(e.notices, [['error.request', true]]);
  assert.equal(e.requests.length, 0);
});

test('canonical sparse layouts remain editable', () => {
  const sparse = { ...composite, id: 'sparse', composite: [
    { session: 'member-a', area: 'TopLeft' }, { session: 'member-b', area: 'BottomRight' },
  ] };
  const e = resolutionEditor([sparse]);
  e.open(sparse.id);
  assert.equal(e.visible, true);
  assert.deepEqual(e.notices, []);
  assert.match(e.elements.get('comp-grid').innerHTML, /value="member-a" selected/);
  assert.match(e.elements.get('comp-grid').innerHTML, /value="member-b" selected/);
});

test('sparse composite controller labels follow occupied member order', () => {
  const sparse = { ...composite, id: 'sparse', composite: [
    { session: 'member-a', area: 'TopLeft' }, { session: 'member-b', area: 'BottomRight' },
  ] };
  const e = resolutionEditor([sparse]);
  e.open(sparse.id);
  const grid = e.elements.get('comp-grid').innerHTML;
  const labels = [...grid.matchAll(/class="comp-slot-pad">([^<]*)<\/span>/g)].map(m => m[1]);
  assert.deepEqual(labels, ['comp.pad:1', 'comp.pad:2']);
});

test('controller labels on a full layout retain consecutive numbering', () => {
  const e = resolutionEditor();
  e.open(composite.id);
  const grid = e.elements.get('comp-grid').innerHTML;
  const labels = [...grid.matchAll(/class="comp-slot-pad">([^<]*)<\/span>/g)].map(m => m[1]);
  assert.deepEqual(labels, ['comp.pad:1', 'comp.pad:2']);
});
