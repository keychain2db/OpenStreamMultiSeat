'use strict';
// ── Versión instalada y actualizaciones ──────────────────────────────────────
// «Acerca de» enseña la versión y si hay una nueva en GitHub. Lo mira el servicio
// (UpdateChecker: caché de 6 h, se puede desactivar). Con una versión nueva aparece una píldora
// en la barra hasta que se instala o se pide no avisar de esa versión.
// Depende de app.js (api, t, esc, byId, show, toast) e i18n.js.

let updateStatus = null;
let updateChecking = false;
let updateSaving = false;
let updateLoadFailed = false;
const UPDATE_REQUEST_TIMEOUT_MS = 30000;

// Only replace the last usable status after validating the response shape.
async function readUpdateStatus(res) {
  const st = await res.json();
  if (!st || typeof st.currentVersion !== 'string' ||
      typeof st.devBuild !== 'boolean' || typeof st.checkEnabled !== 'boolean' ||
      typeof st.updateAvailable !== 'boolean' || typeof st.dismissed !== 'string' ||
      (st.latest != null && (typeof st.latest.version !== 'string' || typeof st.latest.url !== 'string')) ||
      (st.updateAvailable && !st.latest)) {
    throw new Error('Invalid update status');
  }
  return st;
}

async function loadUpdateStatus(force) {
  if (updateChecking || updateSaving) return;
  updateChecking = true;
  // A cached status remains usable, but only a valid response clears this failure marker.
  updateLoadFailed = true;
  renderUpdate();
  const controller = new AbortController();
  const cancelled = new Promise(resolve => {
    controller.signal.addEventListener('abort', () => resolve(null), { once: true });
  });
  const timeout = setTimeout(() => controller.abort(), UPDATE_REQUEST_TIMEOUT_MS);
  try {
    // Keep decoding free of UI side effects so a retired check cannot publish.
    const read = async () => {
      const res = await api(force ? 'POST' : 'GET', force ? '/api/updates/check' : '/api/updates', undefined, controller.signal);
      if (controller.signal.aborted || !res) return null;
      if (res.ok) return { status: await readUpdateStatus(res) };
      if (force) return { error: await I18n.responseError(res) || t('toast.connectionError') };
      return null;
    };
    const result = await Promise.race([read(), cancelled]);
    if (controller.signal.aborted) {
      // The API helper suppresses abort notifications. Report a manual timeout
      // even when cached status remains usable; keep automatic timeouts quiet.
      if (force) toast(t('toast.connectionError'), true);
      return;
    }
    if (!result) return;
    if (result.status) {
      updateStatus = result.status;
      updateLoadFailed = false;
    } else toast(result.error, true);
  } catch {
    if (!controller.signal.aborted || force) toast(t('toast.connectionError'), true);
  } finally {
    clearTimeout(timeout);
    updateChecking = false;
    renderUpdate();
  }
}

function openAbout() {
  document.querySelectorAll('.nav-pop').forEach(p => p.classList.add('hidden'));
  renderUpdate();
  show('about-modal');
}

// A write may have reached the server even if its response was lost or invalid.
// Do not replay the write or treat the previous preference as authoritative.
function invalidateUpdateStatus() {
  updateStatus = null;
  updateLoadFailed = true;
}

async function saveUpdateSettings(body) {
  if (updateChecking || updateSaving || !updateStatus) return false;
  updateSaving = true;
  renderUpdate();
  const controller = new AbortController();
  const cancelled = new Promise(resolve => {
    controller.signal.addEventListener('abort', () => resolve(null), { once: true });
  });
  const timeout = setTimeout(() => controller.abort(), UPDATE_REQUEST_TIMEOUT_MS);
  try {
    const read = async () => {
      const res = await api('PUT', '/api/updates/settings', body, controller.signal);
      if (controller.signal.aborted || !res) return null;
      if (res.ok) return { status: await readUpdateStatus(res) };
      // The settings endpoint rejects invalid versions before changing configuration.
      return { error: await I18n.responseError(res) || t('toast.connectionError'), rejected: res.status === 400 };
    };
    const result = await Promise.race([read(), cancelled]);
    if (controller.signal.aborted || !result || (result.error && !result.rejected)) {
      invalidateUpdateStatus();
      // The API helper already reports transport errors when returning null.
      if (controller.signal.aborted || result?.error)
        toast(result?.error || t('toast.connectionError'), true);
      return false;
    }
    if (result.error) { toast(result.error, true); return false; }
    updateStatus = result.status;
    updateLoadFailed = false;
    return true;
  } catch {
    invalidateUpdateStatus();
    toast(t('toast.connectionError'), true);
    return false;
  } finally {
    clearTimeout(timeout);
    updateSaving = false;
    renderUpdate();
  }
}

async function setAutoUpdateCheck(on) {
  if (await saveUpdateSettings({ checkForUpdates: on }) && on) await loadUpdateStatus(false);
  else renderUpdate();   // si falló, el interruptor vuelve a como estaba
}

async function dismissUpdate() {
  const v = updateStatus?.latest?.version;
  if (v) await saveUpdateSettings({ dismissed: v });
}

const updateDate = iso => {
  try { return new Date(iso).toLocaleDateString((I18n.lang || 'en').replace('_', '-'), { dateStyle: 'medium' }); }
  catch { return ''; }
};

function renderUpdate() {
  const st = updateStatus;
  const ver = byId('about-version');
  if (ver) {
    ver.textContent = st ? t('about.version', { version: st.currentVersion }) : '';
    ver.classList.toggle('about-version-dev', !!st?.devBuild);
    if (st?.devBuild) ver.insertAdjacentHTML('beforeend', ` <span class="about-dev-tag">${esc(t('about.devBuild'))}</span>`);
  }

  const latest = st?.latest;
  const badge = byId('update-badge');
  if (badge) {
    const announce = !!(st?.updateAvailable && latest && latest.version !== st.dismissed);
    badge.hidden = !announce;
    if (announce) {
      byId('update-badge-ver').textContent = latest.version;
      badge.title = t('update.badgeTitle', { version: latest.version });
    }
  }

  const box = byId('about-update');
  if (!box) return;
  if (!st) {
    box.dataset.state = updateChecking ? 'busy' : updateLoadFailed ? 'error' : 'idle';
    box.innerHTML = updateChecking
      ? `<p class="about-update-msg" role="status">${esc(t('update.checking'))}</p>`
      : updateLoadFailed
        ? `<p class="about-update-msg" role="status">${esc(t('toast.connectionError'))}</p>
           <button type="button" class="btn btn-ghost btn-sm" onclick="loadUpdateStatus(true)">${esc(t('update.check'))}</button>`
        : '';
    return;
  }

  const checkError = st.error ? t(st.error === 'ratelimit' ? 'update.rateLimit' : 'update.error') : '';
  let state = 'idle', msg = '', extra = '';
  if (updateChecking) { state = 'busy'; msg = t('update.checking'); }
  else if (st.devBuild) {
    state = 'dev'; msg = t('update.devBuild');
    if (latest) extra = t('update.latestIs', { version: latest.version });
  }
  else if (st.updateAvailable && latest) {
    state = 'new'; msg = t('update.available', { version: latest.version });
    if (latest.publishedAt) extra = t('update.published', { date: updateDate(latest.publishedAt) });
  }
  else if (checkError) { state = 'error'; msg = checkError; }
  else if (latest) { state = 'ok'; msg = t('update.upToDate'); }
  else if (st.checkedAt) { state = 'ok'; msg = t('update.noReleases'); }
  else if (!st.checkEnabled) { msg = t('update.off'); }

  const disabled = updateChecking || updateSaving ? ' disabled' : '';
  const actions = [];
  if (state === 'new') {
    actions.push(`<a class="btn btn-primary btn-sm" href="${esc(latest.url)}" target="_blank" rel="noopener">${esc(t('update.download'))}</a>`);
    if (latest.version !== st.dismissed)
      actions.push(`<button type="button" class="btn btn-ghost btn-sm" onclick="dismissUpdate()"${disabled}>${esc(t('update.dismiss'))}</button>`);
  }
  actions.push(`<button type="button" class="btn btn-ghost btn-sm" onclick="loadUpdateStatus(true)"${disabled}>${esc(t('update.check'))}</button>`);

  box.dataset.state = state;
  box.innerHTML = `
    <div class="about-update-head">
      <span class="about-update-dot" aria-hidden="true"></span>
      <div class="about-update-text">
        <div class="about-update-msg" role="status">${esc(msg)}</div>
        ${extra ? `<div class="about-update-extra">${esc(extra)}</div>` : ''}
        ${updateLoadFailed && !updateChecking ? `<div class="about-update-extra" role="status">${esc(t('toast.connectionError'))}</div>` : ''}
        ${checkError && (state === 'new' || state === 'dev') ? `<div class="about-update-extra" role="status">${esc(checkError)}</div>` : ''}
      </div>
    </div>
    <div class="about-update-actions">${actions.join('')}</div>
    <label class="toggle about-update-auto" title="${esc(t('update.autoHint'))}">
      <input type="checkbox" ${st.checkEnabled ? 'checked' : ''}${disabled} onchange="setAutoUpdateCheck(this.checked)">
      <span class="toggle-track"></span>
      <span>${esc(t('update.auto'))}</span>
    </label>`;
}

window.addEventListener('langchange', renderUpdate);

// Al entrar en el panel: versión instalada y, si está activado, comprobación (el servicio la
// guarda 6 h, así que recargar el panel no vuelve a preguntar a GitHub).
document.addEventListener('DOMContentLoaded', async () => {
  if (!await I18n.ready) return;
  loadUpdateStatus(false);
});
