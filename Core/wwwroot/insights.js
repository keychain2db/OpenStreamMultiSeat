'use strict';
// ── Uso en vivo, pasos del arranque, errores con solución y vista compacta ──
//
// El panel se abre en el mismo PC que codifica el vídeo: el uso se pide cada 2 s solo con la
// pestaña visible, y el servicio deja de medir a los 20 s sin consultas. Las gráficas son SVG
// de una línea, sin animaciones.

// ── Uso de CPU, GPU y encoder ───────────────────────────────────────────────
const Metrics = {
  last: null,
  hist: {},          // id de sesión (o 'system') → { cpu: [], gpu: [] }
  MAX: 60,           // 2 minutos de historia
  INTERVAL: 2000,
  historyAt: null,
  graphAgeSlots: 0, // trailing slots without a replacement observation
  timer: null,
  request: null,

  start() {
    if (this.timer) return;
    this.poll();
    this.timer = setInterval(whenVisible(() => this.poll()), this.INTERVAL);
    document.addEventListener('visibilitychange', () => {
      if (document.hidden) {
        const previous = this.request;
        this.request = null;
        previous?.abort();
      }
      else { this.paintHistoryAge(); this.poll(); }
    });
  },

  async poll() {
    // Timer ticks and visibility changes can overlap a slow request.
    if (document.hidden) return;
    this.expireSnapshot(performance.now());
    if (this.request) { this.paintHistoryAge(); return; }
    const controller = new AbortController();
    this.request = controller;
    const cancelled = new Promise(resolve => {
      controller.signal.addEventListener('abort', () => resolve(null), { once: true });
    });
    const deadline = setTimeout(() => controller.abort(), 8000);
    let accepted = false;
    try {
      // Race the entire read, including body decoding, against cancellation.
      // A retired transport may still settle, but cannot publish a sample.
      const read = async () => {
        const res = await api('GET', '/api/metrics', undefined, controller.signal);
        if (controller.signal.aborted || !res || !res.ok) return null;
        return res.json();
      };
      const m = await Promise.race([read(), cancelled]);
      if (controller.signal.aborted || document.hidden || !this.validSample(m)) return;
      const replace = this.advanceHistory(performance.now());
      this.last = m;
      this.graphAgeSlots = 0;
      accepted = true;
      this.push('system', m.cpu, m.gpu, replace);
      for (const [id, s] of Object.entries(m.sessions)) this.push(id, s.cpu, s.gpu, replace);
      // Historia de sesiones que ya no están en marcha: fuera.
      for (const id of Object.keys(this.hist))
        if (id !== 'system' && !Object.hasOwn(m.sessions, id)) delete this.hist[id];
      this.paint();
    } catch {
      // Sampling is best effort; a failed poll must not stop later ticks.
    } finally {
      clearTimeout(deadline);
      // A visibility change may already have installed a replacement request.
      if (this.request === controller) {
        this.request = null;
        if (!accepted && !document.hidden) this.paintHistoryAge();
      }
    }
  },

  validSample(m) {
    // Match MetricsDto and SessionMetricsDto before changing any history.
    const record = value => value !== null && typeof value === 'object' && !Array.isArray(value);
    const nullablePercent = value => value === null || (Number.isFinite(value) && value >= 0 && value <= 100);
    const nullableString = value => value === null || typeof value === 'string';
    const counters = value => record(value) && nullablePercent(value.cpu) &&
      nullablePercent(value.gpu) && nullablePercent(value.gpuEncode);
    if (!counters(m) || !Number.isFinite(m.memUsedGb) || !Number.isFinite(m.memTotalGb) ||
        m.memUsedGb < 0 || m.memTotalGb < m.memUsedGb || !record(m.sessions)) return false;
    return Object.entries(m.sessions).every(([id, s]) =>
      /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(id) &&
      counters(s) && nullableString(s.encoder) && nullableString(s.encoderFamily) &&
      typeof s.software === 'boolean' && typeof s.encoderActive === 'boolean');
  },

  expireSnapshot(now) {
    // A failed or stalled poll must not leave old readings on screen forever.
    if (this.historyAt === null || now - this.historyAt < this.MAX * this.INTERVAL) return;
    this.last = null;
    this.hist = {};
    this.historyAt = null;
    this.graphAgeSlots = 0;
    this.paint();
  },

  paintHistoryAge() {
    const now = performance.now();
    this.expireSnapshot(now);
    if (this.historyAt === null) return;
    // Age only the rendered graph; a failed poll must not alter the accepted
    // snapshot or the history clock used to place the next successful sample.
    const slots = Math.min(this.MAX, Math.floor(now / this.INTERVAL) - Math.floor(this.historyAt / this.INTERVAL));
    if (slots === this.graphAgeSlots) return;
    this.graphAgeSlots = slots;
    this.paint();
  },

  advanceHistory(now) {
    // Anchor graph slots to the monotonic clock, not the last response.
    // A rapid refresh replaces its slot; response jitter cannot hide missed slots.
    let replace = false;
    if (this.historyAt !== null) {
      const slots = Math.floor(now / this.INTERVAL) - Math.floor(this.historyAt / this.INTERVAL);
      if (slots >= this.MAX) this.hist = {};
      else if (slots === 0) replace = true;
      else if (slots > 1) {
        // Insert missed slots as one batch, trimming each bounded history once
        // instead of shifting every full array for each missing observation.
        const gaps = Array(slots - 1).fill(null);
        for (const h of Object.values(this.hist)) {
          for (const values of [h.cpu, h.gpu]) {
            const discard = values.length + gaps.length - this.MAX;
            if (discard > 0) values.splice(0, discard);
            values.push(...gaps);
          }
        }
      }
    }
    this.historyAt = now;
    return replace;
  },

  push(id, cpu, gpu, replace = false) {
    const h = this.hist[id] || (this.hist[id] = { cpu: [], gpu: [] });
    if (replace && h.cpu.length) {
      h.cpu[h.cpu.length - 1] = cpu ?? null;
      h.gpu[h.gpu.length - 1] = gpu ?? null;
      return;
    }
    h.cpu.push(cpu ?? null); h.gpu.push(gpu ?? null);
    if (h.cpu.length > this.MAX) { h.cpu.shift(); h.gpu.shift(); }
  },

  session(id) { return this.last && this.last.sessions ? this.last.sessions[id] : null; },

  // Solo se tocan los huecos de uso: las tarjetas no se rehacen cada 2 s.
  paint() {
    const strip = byId('res-strip');
    if (strip) {
      const html = resStripHtml();
      if (strip.dataset.html !== html) { strip.dataset.html = html; strip.innerHTML = html; }
      strip.hidden = !html;
    }
    const cards = document.querySelectorAll('[data-metrics]');
    if (!cards.length) return;
    // Index once per repaint; preserve the first matching session, as find did.
    const bySession = new Map();
    for (const s of sessions) {
      const id = s.id;
      if (!bySession.has(id)) bySession.set(id, s);
    }
    cards.forEach(el => {
      const s = bySession.get(el.dataset.metrics);
      const html = s ? metricsInner(s) : '';
      if (el.dataset.html !== html) { el.dataset.html = html; el.innerHTML = html; }
    });
  },
};

function pct(v) { return v == null ? '—' : `${Math.round(v)}%`; }

// Gráfica de línea de los últimos 2 minutos (0-100 %).
function sparkline(values, cls) {
  const w = 64, h = 18, n = Metrics.MAX - 1;
  // Age the rendered window without copying history or visiting empty trailing slots.
  const age = Metrics.graphAgeSlots, end = values.length;
  const start = age ? Math.max(0, end + age - Metrics.MAX) : 0;
  // Missing measurements break the line; isolated observations remain visible.
  const markers = [];
  let d = '';
  for (let i = start; i < end; i++) {
    const v = values[i];
    if (v == null) continue;
    const x = (w - (end + age - 1 - i) * (w / n)).toFixed(1);
    const y = (h - 1 - Math.min(100, v) / 100 * (h - 2)).toFixed(1);
    const first = i === start || values[i - 1] == null;
    if (first && (i === end - 1 || values[i + 1] == null)) {
      markers.push(`<circle cx="${x}" cy="${y}" r="1"/>`);
      continue;
    }
    d += `${first ? 'M' : 'L'}${x},${y}`;
  }
  if (!d && !markers.length) return '';
  return `<svg class="spark ${cls}" viewBox="0 0 ${w} ${h}" width="${w}" height="${h}" aria-hidden="true">${d ? `<path d="${d}"/>` : ''}${markers.join('')}</svg>`;
}

// "hevc_nvenc" → "HEVC · NVENC"; "libx264" → "H.264 · CPU".
function encoderLabel(name) {
  if (!name) return '';
  const n = name.toLowerCase();
  if (n === 'libx264') return 'H.264 · CPU';
  if (n === 'libx265') return 'HEVC · CPU';
  if (n === 'libsvtav1') return 'AV1 · CPU';
  const match = /^(h264|h265|hevc|av1)_(nvenc|qsv|amf|mf|vaapi|videotoolbox)$/.exec(n);
  // Unknown names are observations, not evidence of a particular codec or accelerator.
  if (!match) return name;
  const codec = { h264: 'H.264', h265: 'HEVC', hevc: 'HEVC', av1: 'AV1' }[match[1]];
  const hw = { nvenc: 'NVENC', qsv: 'Quick Sync', amf: 'AMF', mf: 'Media Foundation',
    vaapi: 'VAAPI', videotoolbox: 'VideoToolbox' }[match[2]];
  return `${codec} · ${hw}`;
}

// Hueco de uso de una sesión en marcha (se rellena con cada consulta).
function metricsSlot(s) {
  if (s.state !== 'Running') return '';
  return `<div class="card-metrics" data-metrics="${s.id}">${metricsInner(s)}</div>`;
}

function metricsInner(s) {
  const m = Metrics.session(s.id);
  if (!m) return `<span class="metric metric-wait">${esc(t('metrics.waiting'))}</span>`;
  const h = Metrics.hist[s.id] || { cpu: [], gpu: [] };
  // Keep the accepted history, but do not present a missed observation as live.
  const current = Metrics.graphAgeSlots === 0 ? m : null;
  const enc = current?.encoder
    ? `<span class="chip chip-encoder${current.software ? ' warn' : ''}" title="${esc(t(current.encoderActive ? 'metrics.encoderActive' : 'metrics.encoderFound', { name: current.encoder }))}">${uiIcon('screen')}${esc(encoderLabel(current.encoder))}</span>`
    : '';
  return `
    <span class="metric" title="${esc(t('metrics.cpu_title'))}"><span class="metric-k">CPU</span><b>${pct(current?.cpu)}</b>${sparkline(h.cpu, 'spark-cpu')}</span>
    <span class="metric" title="${esc(t('metrics.gpu_title'))}"><span class="metric-k">GPU</span><b>${pct(current?.gpu)}</b>${sparkline(h.gpu, 'spark-gpu')}</span>
    ${current?.gpuEncode != null ? `<span class="metric" title="${esc(t('metrics.enc_title'))}"><span class="metric-k">${esc(t('metrics.enc'))}</span><b>${pct(current.gpuEncode)}</b></span>` : ''}
    ${enc}
    ${!current ? `<span class="metric metric-wait">${esc(t('metrics.waiting'))}</span>` : ''}
    ${current?.software && current.encoderActive ? `<div class="card-warning metric-warning" role="alert">${esc(t('metrics.software', { name: current.encoder }))}</div>` : ''}`;
}

// Uso del equipo en la barra de arriba.
function resStripHtml() {
  const m = Metrics.last;
  if (!m) return '';
  const current = Metrics.graphAgeSlots === 0 ? m : null;
  const h = Metrics.hist.system || { cpu: [], gpu: [] };
  const cpuGraph = sparkline(h.cpu, 'spark-cpu'), gpuGraph = sparkline(h.gpu, 'spark-gpu');
  // A valid observation can have no counters; retain any visible historical graph.
  if (m.cpu == null && m.gpu == null && m.gpuEncode == null && !m.memTotalGb && !cpuGraph && !gpuGraph) return '';
  const level = v => v == null ? '' : v >= 90 ? ' hot' : v >= 70 ? ' warm' : '';
  return `
    <span class="res-item${level(current?.cpu)}" title="${esc(t('metrics.system_title'))}"><span class="metric-k">CPU</span><b>${pct(current?.cpu)}</b>${cpuGraph}</span>
    <span class="res-item${level(current?.gpu)}" title="${esc(t('metrics.system_title'))}"><span class="metric-k">GPU</span><b>${pct(current?.gpu)}</b>${gpuGraph}</span>
    ${current?.gpuEncode != null ? `<span class="res-item" title="${esc(t('metrics.enc_title'))}"><span class="metric-k">${esc(t('metrics.enc'))}</span><b>${pct(current.gpuEncode)}</b></span>` : ''}
    ${current?.memTotalGb ? `<span class="res-item res-ram" title="${esc(t('metrics.ram_title'))}"><span class="metric-k">RAM</span><b>${esc(t('metrics.ramValue', { used: current.memUsedGb.toFixed(1), total: Math.round(current.memTotalGb) }))}</b></span>` : ''}
    ${!current ? `<span class="res-item metric-wait">${esc(t('metrics.waiting'))}</span>` : ''}`;
}

// ── Pasos del arranque ─────────────────────────────────────────────────────
// Cinco tramos: hechos, el actual (o el que falló) y los que faltan.
function phaseName(p) { return t('ux.phase.' + p).replace(/[….]+\s*$/, ''); }

function stepsHtml(phase, failed) {
  const idx = Math.max(0, START_PHASES.indexOf(phase));
  const segs = START_PHASES.map((p, i) => {
    const cls = i < idx ? 'done' : i > idx ? '' : failed ? 'failed' : 'current';
    return `<li class="${cls}" title="${i + 1}. ${esc(phaseName(p))}"></li>`;
  }).join('');
  const label = failed
    ? esc(t('err.step', { n: idx + 1, total: START_PHASES.length, step: phaseName(phase) }))
    : `${esc(t('ux.phase.' + phase))} <span class="start-steps-count">${idx + 1}/${START_PHASES.length}</span>`;
  return `<div class="start-steps${failed ? ' failed' : ''}" role="status">
      <ol class="steps" aria-hidden="true">${segs}</ol>
      <div class="start-steps-label">${label}</div>
    </div>`;
}

// ── Errores con pista y acciones ───────────────────────────────────────────
// Pistas por código de FreeRDP o texto del servicio (los códigos no dependen del idioma).
const ERROR_HINTS = [
  [/0x20016|ACCESS_DENIED/i,                                     'err.hint.accessDenied'],
  [/0x20009|0x20014|0x20015|LOGON_FAILURE|WRONG_PASSWORD|AUTHENTICATION_FAILED/i, 'err.hint.logon'],
  [/0x20003|POST_CONNECT_FAILED/i,                               'err.hint.postConnect'],
  [/0x10001|\b65537\b|RPC_INITIATED_DISCONNECT/i,                'err.hint.resolution'],
  [/0x20006|ERRCONNECT_CONNECT_FAILED/i,                         'err.hint.connect'],
];

function errorHint(msg) {
  const hit = ERROR_HINTS.find(([rx]) => rx.test(msg || ''));
  return hit ? t(hit[1]) : '';
}

function errorBoxHtml(s) {
  if (!s.errorMessage) return '';
  const settled = s.state === 'Error' || s.state === 'Stopped' || s.state === 'Created';
  // Mientras se reinicia sola (Sunshine caído) el mensaje informa; lo demás, solo si se quedó en error.
  if (!settled) return `<div class="card-error" role="alert"><span>${esc(I18n.message(s.errorMessage))}</span></div>`;
  const hint = errorHint(s.errorMessage);
  return `
    <div class="card-error" role="alert">
      ${s.failedPhase && !s.local ? stepsHtml(s.failedPhase, true) : ''}
      <span class="card-error-msg">${esc(I18n.message(s.errorMessage))}</span>
      ${hint ? `<div class="card-error-hint">${uiIcon('help')}<span>${esc(hint)}</span></div>` : ''}
      <div class="card-error-actions">
        <button type="button" class="btn btn-ghost btn-xs" onclick="retrySession('${s.id}')">${uiIcon('restart')}${esc(t('ux.retry'))}</button>
        <button type="button" class="btn btn-ghost btn-xs" onclick="openSessionLog('${s.id}')">${uiIcon('log')}${esc(t('ux.viewLog'))}</button>
        <button type="button" class="btn btn-ghost btn-xs" onclick="copySessionError('${s.id}')">${uiIcon('copy')}${esc(t('err.copy'))}</button>
        <button type="button" class="btn btn-ghost btn-xs" onclick="quickDiagnostics(this)">${uiIcon('download')}${esc(t('err.diag'))}</button>
      </div>
    </div>`;
}

async function copySessionError(id) {
  const s = sessions.find(x => x.id === id);
  if (!s || !s.errorMessage) return;
  const text = `OpenStreamMS — ${s.name}` +
    (s.failedPhase ? ` — ${START_PHASES.indexOf(s.failedPhase) + 1}/${START_PHASES.length} ${s.failedPhase}` : '') +
    `\n${s.errorMessage}`;
  try { await navigator.clipboard.writeText(text); toast(t('err.copied')); }
  catch { toast(t('err.copyFailed'), true); }
}

// Paquete de diagnóstico de los últimos 3 días, desde la propia tarjeta.
async function quickDiagnostics(btn) {
  if (btn.disabled) return;
  const label = btn.innerHTML;
  btn.disabled = true;
  btn.textContent = t('settings.diagWorking');
  try { await saveDiagnostics(3); }
  finally { btn.disabled = false; btn.innerHTML = label; }
}

// ── Vista de sesiones: tarjetas o lista compacta ───────────────────────────
const VIEW_KEY = 'openstreamms.sessionsView';

function sessionsView() {
  try { return localStorage.getItem(VIEW_KEY) === 'list' ? 'list' : 'cards'; } catch { return 'cards'; }
}

function applySessionsView() {
  const list = sessionsView() === 'list';
  byId('sessions-grid')?.classList.toggle('compact', list);
  document.querySelectorAll('.view-toggle button').forEach(b => {
    const on = b.dataset.view === (list ? 'list' : 'cards');
    b.classList.toggle('active', on);
    b.setAttribute('aria-pressed', String(on));
  });
}

function setSessionsView(v) {
  try { localStorage.setItem(VIEW_KEY, v === 'list' ? 'list' : 'cards'); } catch { /* sin almacenamiento */ }
  applySessionsView();
}

document.addEventListener('DOMContentLoaded', async () => {
  applySessionsView();
  if (!await I18n.ready) return;
  Metrics.start();
});
window.addEventListener('langchange', () => { Metrics.paint(); });
