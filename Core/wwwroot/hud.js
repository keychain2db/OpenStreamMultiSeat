'use strict';
// HUD de una sesión (Services/Hud/HudWindow.cs lo muestra con Ctrl+Alt+H o Guía + Back).
// Lee /api/hud cada 2 s mientras está abierto. Se maneja con teclado o mando: cruceta o flechas
// para moverse, A o Enter para pulsar, B o Esc para cerrar. El tema es el que se eligió en el panel
// (lo dice el servicio) y el fondo, la pantalla de debajo desenfocada (/hud-backdrop.jpg, que sirve
// la propia ventana del HUD).

const POLL_MS = 2000;
const POLL_DEADLINE_MS = 8000;
let pollTimer = null;
let pollRequest = null;
let localized = false;
let open = true;
let lastPcHtml = null;
let lastSessionHtml = null;

const byId = id => document.getElementById(id);
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const pct = v => Number.isFinite(v) && v >= 0 && v <= 100 ? v : null;
const fmt = v => v === null ? '—' : `${Math.round(v)}%`;

function setBackdrop(version) {
  byId('hud-backdrop').style.backgroundImage = `url("/hud-backdrop.jpg?v=${encodeURIComponent(version ?? Date.now())}")`;
}

function meter(label, value, extra) {
  const v = pct(value);
  const level = v === null ? '' : v >= 90 ? ' hud-bad' : v >= 70 ? ' hud-warn' : '';
  return `<div class="hud-meter">
      <div class="hud-meter-top"><span>${esc(label)}</span><b>${extra ?? fmt(v)}</b></div>
      <div class="hud-bar${level}"><i style="width:${v ?? 0}%"></i></div>
    </div>`;
}

function deviceLabel(d) {
  if (d.source === 'moonlight') return t('hud.moonlightPad', { n: d.number });
  return d.label || t('hud.kind.' + d.kind);
}

function renderSystemMeters(pc) {
  // Como en el panel, 0/0 indica que todavía no hay una muestra de memoria.
  const validMemory = Number.isFinite(pc.memUsedGb) && Number.isFinite(pc.memTotalGb) &&
    pc.memTotalGb > 0 && pc.memUsedGb >= 0 && pc.memUsedGb <= pc.memTotalGb;
  const memPct = validMemory ? pc.memUsedGb / pc.memTotalGb * 100 : null;
  const pcHtml =
    meter(t('hud.cpu'), pc.cpu) +
    meter(t('hud.gpu'), pc.gpu) +
    meter(t('hud.encode'), pc.gpuEncode) +
    meter(t('hud.memory'), memPct, validMemory
      ? esc(t('hud.memValue', { used: pc.memUsedGb.toFixed(1), total: pc.memTotalGb.toFixed(0) })) : undefined);
  // No reconstruir los medidores si las lecturas y los textos no cambiaron.
  if (lastPcHtml !== pcHtml) {
    byId('hud-pc').innerHTML = pcHtml;
    lastPcHtml = pcHtml;
  }
}

function render(data) {
  window.Theme?.preview(data.theme, { accent: data.accent, light: data.lightTheme });
  renderSystemMeters(data.pc);

  const mine = data.sessions.find(s => s.isMine);
  byId('hud-me').innerHTML = mine
    ? esc(t('hud.this')) + ': <b>' + esc(mine.name) + '</b>' + (mine.seat ? ' · ' + esc(t('hud.seat', { name: mine.seat })) : '')
    : '';

  byId('hud-power').hidden = !data.powerAllowed;
  byId('hud-restart-session').hidden = data.restartBlocked === 'none' || !!data.restartBlocked;
  const note = data.restartBlocked === 'keyboard' ? t('hud.restartBlockedKeyboard', { name: data.restartBlockedBy })
             : data.restartBlocked === 'seat' ? t('hud.restartBlockedSeat', { name: data.restartBlockedBy }) : '';
  byId('hud-restart-note').textContent = note;
  byId('hud-restart-note').hidden = !note;

  // Al redibujar la lista solo se recoloca el foco si estaba en ella (no en los botones).
  const list = byId('hud-list');
  const sessionHtml = data.sessions.map(s => `
    <article class="hud-sess hud-nav${s.isMine ? ' hud-mine' : ''}" tabindex="0" data-id="${esc(s.id)}">
      <div class="hud-sess-name">${esc(s.name)}
        ${s.isMine ? `<span class="hud-chip hud-me-chip">${esc(t('hud.this'))}</span>` : ''}
        ${s.seat ? `<span class="hud-chip">${esc(t('hud.seat', { name: s.seat }))}</span>` : ''}
        ${s.composite ? `<span class="hud-chip">${esc(t('hud.composite', { name: s.composite }))}</span>` : ''}
        ${s.software ? `<span class="hud-chip hud-warn-chip">${esc(t('hud.software'))}</span>` : ''}
        ${s.keyboardHere ? `<span class="hud-chip hud-kb-chip">${esc(t('hud.keyboardHere'))}</span>` : ''}
      </div>
      ${s.canTakeKeyboard ? `<button type="button" class="hud-btn hud-nav hud-take-kb" data-id="kb-${esc(s.id)}" data-session="${esc(s.id)}">${esc(t('hud.takeKeyboard'))}</button>` : ''}
      <div class="hud-sess-meters">
        ${meter(t('hud.cpu'), s.cpu)}${meter(t('hud.gpu'), s.gpu)}${meter(t('hud.encode'), s.gpuEncode)}
      </div>
      <ul class="hud-devs">
        ${s.devices.length ? s.devices.map(d => `
          <li><span class="hud-k">${esc(t('hud.kind.' + d.kind))}</span><span>${esc(deviceLabel(d))}</span></li>`).join('')
          : `<li class="hud-none">${esc(t('hud.noDevices'))}</li>`}
      </ul>
    </article>`).join('');

  const changed = lastSessionHtml !== sessionHtml;
  const inList = list.contains(document.activeElement);
  const onBody = document.activeElement === document.body;
  const focused = document.activeElement?.dataset?.id;
  // Conservar los nodos y el foco cuando la lista no ha cambiado.
  if (changed) {
    list.innerHTML = sessionHtml;
    lastSessionHtml = sessionHtml;
  }
  if (!onBody && (!changed || !inList)) return;
  const again = focused && list.querySelector(`[data-id="${CSS.escape(focused)}"]`);
  (again || list.querySelector('.hud-sess.hud-mine') || list.querySelector('.hud-sess'))?.focus({ preventScroll: false });
}

async function refresh() {
  if (!open || !localized || pollRequest) return;
  const controller = new AbortController();
  pollRequest = controller;
  const cancelled = new Promise(resolve => {
    controller.signal.addEventListener('abort', () => resolve(), { once: true });
  });
  const deadline = setTimeout(() => controller.abort(), POLL_DEADLINE_MS);
  try {
    const read = async () => {
      const res = await fetch('/api/hud', { cache: 'no-store', signal: controller.signal });
      if (controller.signal.aborted) return;
      if (!res.ok) throw new Error(res.status);
      return res.json();
    };
    // Retire both stalled fetches and stalled decoding, even if abort is ignored.
    const data = await Promise.race([read(), cancelled]);
    if (pollRequest !== controller || !open) return;
    if (controller.signal.aborted) throw new Error('HUD read deadline');
    render(data);
  } catch {
    if (pollRequest === controller && open) {
      // No mostrar lecturas anteriores como si fueran una muestra actual.
      renderSystemMeters({});
      byId('hud-me').innerHTML = '';
      // Sin una muestra actual, ocultar los controles y el aviso que dependen de ella.
      byId('hud-power').hidden = true;
      byId('hud-restart-session').hidden = true;
      byId('hud-restart-note').textContent = '';
      byId('hud-restart-note').hidden = true;
      lastSessionHtml = null;
      byId('hud-list').innerHTML = `<p class="hud-error">${esc(t('hud.error'))}</p>`;
    }
  } finally {
    clearTimeout(deadline);
    if (pollRequest === controller) pollRequest = null;
  }
}

function startPolling() {
  stopPolling();
  if (!open || !localized) return;
  refresh();
  pollTimer = setInterval(refresh, POLL_MS);
}

function stopPolling() {
  if (pollTimer !== null) clearInterval(pollTimer);
  pollTimer = null;
  const previous = pollRequest;
  pollRequest = null;
  previous?.abort();
}

function close() {
  window.chrome?.webview?.postMessage('close');
}

// ── Apagar / reiniciar (solo si la sesión tiene permiso) ────────────────────

const CONFIRM_MS = 4000;
let confirmTimer = null;
let countdownTimer = null;

function resetConfirm() {
  clearTimeout(confirmTimer);
  document.querySelectorAll('#hud-power .hud-btn').forEach(b => {
    b.classList.remove('hud-confirm');
    b.textContent = t('hud.' + b.dataset.action);
  });
}

// Primera pulsación: pide confirmación; segunda (en 4 s): lo hace.
async function powerPressed(btn) {
  if (!btn.classList.contains('hud-confirm')) {
    resetConfirm();
    btn.classList.add('hud-confirm');
    btn.textContent = t('hud.confirm');
    confirmTimer = setTimeout(resetConfirm, CONFIRM_MS);
    return;
  }
  resetConfirm();
  const action = btn.dataset.action;
  try {
    const res = await fetch('/api/hud/power/' + action, { method: 'POST' });
    if (!res.ok) throw new Error(res.status);
    const { delaySeconds } = await res.json();
    showPending(action, delaySeconds);
  } catch {
    showPendingText(t('hud.powerError'), false);
  }
}

function showPending(action, seconds) {
  clearInterval(countdownTimer);
  let left = seconds;
  const tick = () => showPendingText(t(action === 'restart' ? 'hud.restarting' : 'hud.shuttingDown', { s: left }), true);
  tick();
  countdownTimer = setInterval(() => { left = Math.max(0, left - 1); tick(); }, 1000);
  byId('hud-cancel').focus();
}

function showPendingText(text, cancellable) {
  byId('hud-pending-text').textContent = text;
  byId('hud-cancel').hidden = !cancellable;
  byId('hud-pending').hidden = false;
}

async function cancelPower() {
  clearInterval(countdownTimer);
  byId('hud-pending').hidden = true;
  try { await fetch('/api/hud/power/cancel', { method: 'POST' }); } catch { /* el aviso de Windows también deja cancelar */ }
  byId('hud-list').querySelector('.hud-sess.hud-mine, .hud-sess')?.focus();
}

document.querySelectorAll('#hud-power .hud-btn').forEach(b => b.addEventListener('click', () => powerPressed(b)));

// Reiniciar esta sesión: también con doble pulsación. La sesión se cierra y vuelve sola; en una
// compuesta su hueco enseña el logo y "Reconectando" mientras tanto.
let restartConfirmTimer = null;
async function restartSessionPressed(btn) {
  if (!btn.classList.contains('hud-confirm')) {
    btn.classList.add('hud-confirm');
    btn.textContent = t('hud.confirm');
    clearTimeout(restartConfirmTimer);
    restartConfirmTimer = setTimeout(() => { btn.classList.remove('hud-confirm'); btn.textContent = t('hud.restartSession'); }, CONFIRM_MS);
    return;
  }
  clearTimeout(restartConfirmTimer);
  btn.classList.remove('hud-confirm');
  btn.textContent = t('hud.restartSession');
  try {
    const res = await fetch('/api/hud/session/restart', { method: 'POST' });
    if (!res.ok) throw new Error(res.status);
    showPendingText(t('hud.restartingSession'), false);
  } catch {
    showPendingText(t('hud.restartSessionError'), false);
  }
}
byId('hud-restart-session').addEventListener('click', e => restartSessionPressed(e.currentTarget));

// Compuestas: el teclado y el ratón de su Sunshine van a un solo miembro; desde aquí se pasan a otro.
// El HUD se cierra: si se van a otra sesión, en esta ya no llegaría ni Esc.
byId('hud-list').addEventListener('click', async e => {
  const btn = e.target.closest('.hud-take-kb');
  if (!btn) return;
  try {
    const res = await fetch('/api/hud/keyboard/' + encodeURIComponent(btn.dataset.session), { method: 'POST' });
    if (!res.ok) throw new Error(res.status);
    close();
  } catch {
    showPendingText(t('hud.takeKeyboardError'), false);
  }
});
byId('hud-cancel').addEventListener('click', cancelPower);

// ── Navegación ───────────────────────────────────────────────────────────────

function moveFocus(step) {
  const items = [...document.querySelectorAll('.hud-nav')].filter(el => el.offsetParent !== null && !el.closest('[hidden]'));
  if (!items.length) return;
  const i = items.indexOf(document.activeElement);
  // Sin foco navegable, entrar por el primer o último elemento según la dirección.
  const next = i < 0 ? (step > 0 ? 0 : items.length - 1) : (i + step + items.length) % items.length;
  items[next].focus();
}

document.addEventListener('keydown', e => {
  if (e.key === 'Escape') { e.preventDefault(); close(); }
  else if (e.key === 'ArrowDown' || e.key === 'ArrowRight') { e.preventDefault(); moveFocus(1); }
  else if (e.key === 'ArrowUp' || e.key === 'ArrowLeft') { e.preventDefault(); moveFocus(-1); }
});
byId('hud-close').addEventListener('click', close);

// Mando: lo lee la ventana del HUD (XInput y HID; la API Gamepad no ve los mandos de la sesión) y
// manda cada pulsación: cruceta o stick para moverse, A para pulsar el botón con el foco (B cierra
// desde la propia ventana).
function padPressed(button) {
  if (!open) return;
  if (button === 'a') {
    if (document.activeElement?.tagName === 'BUTTON') document.activeElement.click();
    else moveFocus(1);   // sin un botón con el foco, A lleva al siguiente
  }
  else if (button === 'down' || button === 'right') moveFocus(1);
  else if (button === 'up' || button === 'left') moveFocus(-1);
}

window.chrome?.webview?.addEventListener('message', e => {
  const msg = typeof e.data === 'string' ? { type: e.data } : e.data || {};
  if (msg.type === 'pad') padPressed(msg.button);
  else if (msg.type === 'open') { open = true; setBackdrop(msg.backdrop); startPolling(); }
  else if (msg.type === 'close') { open = false; stopPolling(); resetConfirm(); }
});

(async () => {
  setBackdrop();
  if (!await I18n.ready) return;
  localized = true;
  startPolling();
  window.addEventListener('langchange', refresh);
})();
