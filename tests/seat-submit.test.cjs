const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Core/wwwroot/seats.js'), 'utf8');

function fixture(running = false) {
  const button = { disabled: false };
  const form = { Id: { value: 'fixture-a' }, Name: { value: 'Fixture A' },
    Width: { value: '' }, Height: { value: '' }, RefreshHz: { value: '' },
    SessionId: { value: '' }, AudioOut: { value: '', selectedOptions: [] },
    AudioIn: { value: '' }, ExclusiveSession: { checked: true }, AutoStart: { checked: true },
    querySelector: () => button };
  const error = { textContent: '', style: { display: 'none' } };
  const requests = [], notices = [], refreshes = [], confirmations = [];
  const modal = { visible: true };
  const elements = { 'seat-form': form, 'seat-error': error, 'seat-refresh': { disabled: false } };
  const context = vm.createContext({
    window: { addEventListener() {} }, document: { addEventListener() {},
      getElementById: id => elements[id], querySelectorAll: () => [] },
    hide: () => { modal.visible = false; }, t: key => key,
    toast: (...args) => notices.push(args), I18n: { responseError: res => res.text() },
    api: () => new Promise(resolve => requests.push(resolve)),
    ask: () => new Promise(resolve => confirmations.push(resolve)), refreshes, form, running,
  });
  vm.runInContext(source + `\nselectedSeatMonitor = () => null;
    if (running) { seats = [{ id: "fixture-a", state: "Running", name: "Fixture A" }]; hardwareChanged = () => true; }
    stopIdentify = () => {}; stopMicMeter = () => {}; setMicStatus = () => {};
    loadSeats = () => refreshes.push('seats'); loadMonitorMap = () => refreshes.push('map');`, context);
  return { button, form, error, requests, notices, refreshes, modal, confirmations,
    submit: () => vm.runInContext('submitSeat({ target: form, preventDefault() {} })', context),
    replace() {
      vm.runInContext('closeSeatModal()', context);
      modal.visible = true;
      form.Id.value = 'fixture-b'; form.Name.value = 'Fixture B';
      error.style.display = 'none'; error.textContent = '';
    } };
}

test('retired save success refreshes shared data without closing a replacement editor', async () => {
  const e = fixture();
  const first = e.submit();
  e.replace();
  e.requests[0]({ ok: true });
  await first;
  assert.equal(e.modal.visible, true);
  assert.equal(e.form.Id.value, 'fixture-b');
  assert.deepEqual(e.refreshes, ['seats', 'map']);
  assert.equal(e.notices.length, 1);
});

test('retired save failure cannot modify the replacement error or submit button', async () => {
  const e = fixture();
  const first = e.submit();
  e.replace();
  const second = e.submit();
  e.requests[0]({ ok: false, text: async () => 'Previous save failed' });
  await first;
  assert.equal(e.error.style.display, 'none');
  assert.equal(e.button.disabled, true);
  assert.deepEqual(e.notices, [['Previous save failed', true]]);
  e.requests[1]({ ok: false, text: async () => 'Current save failed' });
  await second;
  assert.equal(e.error.textContent, 'Current save failed');
  assert.equal(e.error.style.display, 'block');
  assert.equal(e.button.disabled, false);
});


test('an existing save disables duplicate submissions from the same editor', async () => {
  const e = fixture();
  const first = e.submit(), second = e.submit();
  const count = e.requests.length;
  for (const resolve of e.requests) resolve({ ok: true });
  await Promise.all([first, second]);
  assert.equal(count, 1);
  assert.equal(e.button.disabled, false);
});

test('a retired confirmation cannot initiate a save and a declined confirmation unlocks the form', async () => {
  const e = fixture(true);
  const declined = e.submit();
  assert.equal(e.button.disabled, true);
  e.confirmations[0](false);
  await declined;
  assert.equal(e.button.disabled, false);
  const retired = e.submit();
  e.replace();
  e.confirmations[1](true);
  await retired;
  assert.equal(e.requests.length, 0);
  assert.equal(e.modal.visible, true);
  assert.equal(e.button.disabled, false);
});
