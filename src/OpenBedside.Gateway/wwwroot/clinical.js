// Clinical workflows on top of the live data: alarm strips on ECG paper, per-patient alarm limits,
// the nurse-validated flowsheet, the SBAR handover report and the audit trail.
import { el, fmt, time, ago, ageFromDob, getJson } from './dom.js';
import { state, on } from './app.js';

const USER = 'ICU nurse (demo)';
const send = (url, method, body) => fetch(url, {
  method,
  headers: { 'Content-Type': 'application/json', 'X-User': USER },
  body: body ? JSON.stringify(body) : undefined,
});

// ============================================================================================
//  Alarm strip on ECG paper (25 mm/s, 10 mm/mV), the way it would come off a recorder.
// ============================================================================================

export async function openStrip(idOrStrip, { byAlarm = false } = {}) {
  let s = idOrStrip;
  if (typeof idOrStrip === 'string') {
    s = await getJson(byAlarm ? `api/alarms/${encodeURIComponent(idOrStrip)}/strip` : `api/strips/${encodeURIComponent(idOrStrip)}`).catch(() => null);
    if (!s) { toast('No strip for this alarm. Strips are recorded for physiological alarms while the waveform is buffered.'); return; }
  }
  const canvas = el('canvas', { class: 'paper', 'aria-label': `ECG and pleth strip, ${s.reason}` });
  const v = s.vitals ?? {};
  const dlg = el('dialog', { class: 'strip-dlg', 'aria-label': 'Alarm strip' },
    el('header', {},
      el('div', {},
        el('h2', {}, s.priority ? el('span', { class: `sym prio-${s.priority}`, text: { High: '!!!', Medium: '!!', Low: '!' }[s.priority] }) : null, ` ${s.reason}`),
        el('p', { text: `${s.bed}${s.patient ? ` · ${s.patient}` : ''} · ${new Date(s.trigger).toLocaleString()} · ${s.id}${s.alarmId ? ` · alarm ${s.alarmId}` : ''}${s.rhythm ? ` · rhythm: ${s.rhythm}` : ''}` })),
      el('div', { class: 'acts' },
        el('button', { class: 'btn', type: 'button', onclick: () => print(dlg), text: 'Print' }),
        el('button', { class: 'btn', type: 'button', onclick: () => dlg.close(), text: 'Close' }))),
    el('dl', { class: 'strip-vitals' },
      [['HR', fmt(v.hr), 'bpm', 'var(--ecg)'], ['SpO₂', fmt(v.spO2), '%', 'var(--spo2)'], ['NIBP', `${fmt(v.sys)}/${fmt(v.dia)} (${fmt(v.map)})`, 'mmHg', 'var(--bp)'],
        ['RR', fmt(v.rr), 'rpm', 'var(--resp)'], ['Temp', fmt(v.temp, 1), '°C', 'var(--temp)'], ['NEWS2', v.news2 ?? '–', '', 'var(--text)']]
        .map(([k, val, u, c]) => el('div', { style: `--c:${c}` }, el('dt', { text: k }), el('dd', {}, String(val), u ? el('small', { text: ` ${u}` }) : '')))),
    el('div', { class: 'paper-wrap' }, canvas),
    el('p', { class: 'paper-legend', text: `Lead II and pleth · 25 mm/s · 10 mm/mV · ${StripSeconds(s)} s, ${fmt((new Date(s.trigger) - new Date(s.start)) / 1000)} s before the event and ${fmt((new Date(s.end) - new Date(s.trigger)) / 1000)} s after · the red line marks the alarm` }));
  document.body.append(dlg);
  dlg.addEventListener('close', () => dlg.remove());
  dlg.showModal();
  requestAnimationFrame(() => drawPaper(canvas, s));
}
const StripSeconds = (s) => fmt((new Date(s.end) - new Date(s.start)) / 1000);

function print(dlg) {
  document.body.classList.add('printing-dialog');
  dlg.classList.add('print-me');
  window.print();
  document.body.classList.remove('printing-dialog');
  dlg.classList.remove('print-me');
}

/** Draw the strip on ECG paper. 1 big square = 0.2 s = 5 mm; ECG gain 10 mm/mV (samples are µV). */
export function drawPaper(canvas, s) {
  const dpr = Math.min(2, window.devicePixelRatio || 1);
  const start = new Date(s.start).getTime();
  const seconds = (new Date(s.end).getTime() - start) / 1000;
  const cssW = canvas.parentElement.clientWidth;
  const big = cssW / (seconds * 5);                 // px per 5 mm big square
  const ecgRows = 8, plethRows = 4;
  const cssH = Math.round(big * (ecgRows + plethRows + 1));
  canvas.style.height = `${cssH}px`;
  canvas.width = Math.round(cssW * dpr);
  canvas.height = Math.round(cssH * dpr);
  const ctx = canvas.getContext('2d');
  ctx.scale(dpr, dpr);

  ctx.fillStyle = '#fffaf6';
  ctx.fillRect(0, 0, cssW, cssH);
  // grid: 1 mm minor, 5 mm major
  for (let i = 0, x = 0; x <= cssW + 0.5; i++, x = (i * big) / 5) {
    ctx.strokeStyle = i % 5 === 0 ? 'rgba(220, 60, 70, .55)' : 'rgba(235, 120, 130, .22)';
    ctx.lineWidth = i % 5 === 0 ? 1 : 0.6;
    ctx.beginPath(); ctx.moveTo(x, 0); ctx.lineTo(x, cssH); ctx.stroke();
  }
  for (let i = 0, y = 0; y <= cssH + 0.5; i++, y = (i * big) / 5) {
    ctx.strokeStyle = i % 5 === 0 ? 'rgba(220, 60, 70, .55)' : 'rgba(235, 120, 130, .22)';
    ctx.lineWidth = i % 5 === 0 ? 1 : 0.6;
    ctx.beginPath(); ctx.moveTo(0, y); ctx.lineTo(cssW, y); ctx.stroke();
  }

  const xOf = (t) => ((t - start) / 1000) * 5 * big;
  const trace = (seg, y0, height, scale) => {
    const t0 = new Date(seg.start).getTime();
    const n = seg.samples.length;
    ctx.beginPath();
    for (let i = 0; i < n; i++) {
      const x = xOf(t0 + (i * 1000) / seg.sampleRate);
      const y = y0 + height / 2 - scale(seg.samples[i]);
      if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
    }
    ctx.stroke();
  };
  ctx.lineJoin = 'round';
  ctx.strokeStyle = '#1b1f24';
  ctx.lineWidth = 1.25;
  const ecg = s.channels.find((c) => c.channel === 1);
  const pleth = s.channels.find((c) => c.channel === 2);
  if (ecg) {
    const mid = ecg.samples.slice().sort((a, b) => a - b)[ecg.samples.length >> 1];
    trace(ecg, big * 0.5, big * ecgRows, (v) => ((v - mid) / 1000) * 2 * big + big); // 10 mm/mV = 2 big squares per mV
    // 1 mV calibration pulse
    ctx.beginPath();
    const base = big * 0.5 + (big * ecgRows) / 2 - big;
    ctx.moveTo(2, base); ctx.lineTo(6, base); ctx.lineTo(6, base - 2 * big); ctx.lineTo(6 + big, base - 2 * big); ctx.lineTo(6 + big, base); ctx.lineTo(10 + big, base);
    ctx.stroke();
  }
  if (pleth) {
    let lo = Infinity, hi = -Infinity;
    for (const v of pleth.samples) { lo = Math.min(lo, v); hi = Math.max(hi, v); }
    const h = big * plethRows;
    ctx.strokeStyle = '#155e8a';
    trace(pleth, big * (ecgRows + 0.5), h, (v) => ((v - (lo + hi) / 2) / Math.max(1, hi - lo)) * h * 0.85);
  }
  // beat annotations, as on a full-disclosure printout: N / V above each beat, RR in ms between them
  if (s.beats?.length) {
    ctx.font = '600 11px Saira, sans-serif';
    ctx.textAlign = 'center';
    for (const b of s.beats) {
      const x = xOf(new Date(b.at).getTime());
      ctx.fillStyle = b.type === 'V' ? '#d92030' : '#3d4652';
      ctx.fillText(b.type, x, big * 0.5 + 2);
      if (b.rrMs > 0) {
        ctx.fillStyle = '#7a5157';
        ctx.font = '400 10px Saira, sans-serif';
        ctx.fillText(String(Math.round(b.rrMs)), x - xOf(start + b.rrMs) / 2 + xOf(start) / 2, big * (ecgRows + 0.35));
        ctx.font = '600 11px Saira, sans-serif';
      }
    }
    ctx.textAlign = 'start';
  }
  // event marker
  const tx = xOf(new Date(s.trigger).getTime());
  ctx.strokeStyle = '#d92030'; ctx.lineWidth = 1.5; ctx.setLineDash([4, 3]);
  ctx.beginPath(); ctx.moveTo(tx, 0); ctx.lineTo(tx, cssH); ctx.stroke(); ctx.setLineDash([]);
  ctx.fillStyle = '#d92030'; ctx.font = '600 12px Saira, sans-serif';
  ctx.fillText(s.reason, Math.min(tx + 6, cssW - ctx.measureText(s.reason).width - 6), 14);
  ctx.fillStyle = '#5b2a2f'; ctx.font = '500 11px Saira, sans-serif';
  ctx.fillText('II', 14 + big, big * 0.5 + 12);
  ctx.fillText('Pleth', 6, big * (ecgRows + 0.5) + 12);
}

export function stripsPanel(bed) {
  const panel = el('section', { class: 'panel' });
  const paint = async () => {
    const list = await getJson(`api/strips${bed ? `?bed=${encodeURIComponent(bed)}` : ''}`).catch(() => []);
    panel.replaceChildren(
      el('h2', {}, bed ? 'Alarm strips' : 'Recent alarm strips', el('span', { class: 'meta', text: bed ? '10 s before, 5 s after' : '10 s before and 5 s after every physiological alarm' })),
      list.length === 0 ? el('p', { class: 'empty-note', text: 'No strips yet. One is cut automatically for each physiological alarm.' }) :
        el('ul', { class: 'strips' }, list.slice(0, bed ? 8 : 14).map((s) => el('li', {},
          el('button', { type: 'button', class: 'strip-item', onclick: () => openStrip(s.id) },
            el('span', { class: `rail prio-${s.priority ?? 'none'}` }),
            el('span', { class: 'what' }, el('b', { text: s.reason }), el('small', { text: `${bed ? '' : `${s.bed} · `}${time(s.trigger)} · ${fmt(s.seconds)} s` })),
            el('span', { class: 'go', 'aria-hidden': 'true', text: 'View' }))))));
  };
  paint();
  const off = on('strip', (s) => { if (!bed || s.bed === bed) paint(); });
  return { node: panel, dispose: off };
}

// ============================================================================================
//  Per-patient alarm limits
// ============================================================================================

const LIMITS = [
  ['hrLow', 'HR low', 'bpm', 'hr', 'lo'], ['hrHigh', 'HR high', 'bpm', 'hr', 'hi'],
  ['spO2Low', 'SpO₂ low', '%', 'spo2', 'lo'],
  ['rrLow', 'RR low', 'rpm', 'rr', 'lo'], ['rrHigh', 'RR high', 'rpm', 'rr', 'hi'],
  ['mapLow', 'MAP low', 'mmHg', 'map', 'lo'], ['sysHigh', 'Sys high', 'mmHg', 'sys', 'hi'],
  ['tempHigh', 'Temp high', '°C', 'temp', 'hi'],
];

export function limitsPanel(bed) {
  const panel = el('section', { class: 'panel limits' });
  let editing = false;
  let status = '';
  const paint = (b) => {
    if (editing) return;
    const L = b.limits ?? {};
    panel.replaceChildren(
      el('h2', {}, 'Alarm limits', b.customLimits ? el('span', { class: 'tag', text: 'custom' }) : el('span', { class: 'meta', text: 'adult defaults' })),
      el('table', { class: 'limit-table' }, el('tbody', {}, LIMITS.map(([k, label, unit, live, dir]) => {
        const cur = b[live];
        const breach = cur != null && L[k] != null && (dir === 'lo' ? cur < L[k] : cur > L[k]);
        return el('tr', { class: breach ? 'breach' : '' },
          el('td', { text: label }),
          el('td', { class: 'lim' }, fmt(L[k], k === 'tempHigh' ? 1 : 0), el('small', { text: ` ${unit}` })),
          el('td', { class: 'now', title: 'Current value' }, cur == null ? '' : `now ${fmt(cur, k === 'tempHigh' ? 1 : 0)}`));
      }))),
      el('div', { class: 'row-acts' },
        el('button', { class: 'btn small', type: 'button', onclick: () => edit(b), text: 'Adjust limits' }),
        b.customLimits ? el('button', { class: 'btn small ghost', type: 'button', onclick: reset, text: 'Reset to defaults' }) : null,
        status ? el('span', { class: 'meta', text: status }) : null),
    );
  };
  const edit = (b) => {
    editing = true;
    const L = b.limits;
    const inputs = {};
    const form = el('form', { class: 'limit-form', onsubmit: async (e) => {
      e.preventDefault();
      const body = Object.fromEntries(Object.entries(inputs).map(([k, i]) => [k, Number(i.value)]));
      const r = await send(`api/beds/${encodeURIComponent(bed)}/limits`, 'PUT', body);
      if (r.status === 401 || r.status === 403) return; // the sign-in dialog / role message already explains
      if (!r.ok) {
        const p = await r.json().catch(() => ({}));
        err.textContent = Object.values(p.errors ?? {}).flat().join(' ') || `Could not save (HTTP ${r.status}).`;
        return;
      }
      editing = false;
      status = 'Saved. Recorded in the audit trail.';
      paint(state.beds.get(bed));
    } },
    el('div', { class: 'limit-grid' }, LIMITS.map(([k, label, unit]) => {
      const i = el('input', { type: 'number', step: k === 'tempHigh' ? '0.1' : '1', value: String(L[k]), required: true, id: `lim-${k}` });
      inputs[k] = i;
      return el('label', { for: `lim-${k}` }, el('span', { text: `${label} (${unit})` }), i);
    })));
    const err = el('p', { class: 'form-err', role: 'alert' });
    form.append(err, el('div', { class: 'row-acts' },
      el('button', { class: 'btn small primary', type: 'submit', text: 'Save limits' }),
      el('button', { class: 'btn small ghost', type: 'button', onclick: () => { editing = false; paint(state.beds.get(bed)); }, text: 'Cancel' })));
    panel.replaceChildren(el('h2', {}, 'Alarm limits', el('span', { class: 'meta', text: 'medium priority at the limit, high a step beyond' })), form);
    inputs.hrLow.focus();
  };
  const reset = async () => {
    const rr = await send(`api/beds/${encodeURIComponent(bed)}/limits`, 'DELETE');
    if (!rr.ok) return;
    status = 'Reset to defaults.';
    const b = state.beds.get(bed);
    b.limits = (await getJson(`api/beds/${encodeURIComponent(bed)}/limits`)).limits;
    b.customLimits = false;
    paint(b);
  };
  paint(state.beds.get(bed));
  const off = on('bed', (b) => { if (b.bed === bed) paint(b); });
  return { node: panel, dispose: off };
}

// ============================================================================================
//  Flowsheet with validation (PDMS charting)
// ============================================================================================

export function flowsheetPanel(bed) {
  const panel = el('section', { class: 'panel flowsheet' });
  let busy = false;
  const paint = async () => {
    if (busy) return;
    const f = await getJson(`api/beds/${encodeURIComponent(bed)}/flowsheet`).catch(() => null);
    if (!f) return;
    const cols = f.columns;
    const hhmm = (ms) => new Date(ms).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    const unitLabel = f.intervalSeconds >= 3600 ? 'hourly' : `${Math.round(f.intervalSeconds / 60)}-minute`;
    panel.replaceChildren(
      el('h2', {}, 'Flowsheet', el('span', { class: 'meta', text: `${unitLabel} columns · median of device data, artefacts excluded · validating sends the column to the EMR as ORU^R01 with OBX-11 = F` })),
      cols.length === 0 ? el('p', { class: 'empty-note', text: 'The first column fills in as the monitor reports.' }) :
        el('div', { class: 'fs-scroll' }, el('table', { class: 'fs' },
          el('thead', {}, el('tr', {}, el('th', { text: '' }), cols.map((c) => el('th', { class: c.complete ? '' : 'running' }, hhmm(c.start), c.complete ? null : el('small', { text: ' running' }))))),
          el('tbody', {},
            f.rows.map((r) => el('tr', {}, el('th', {}, r.label, r.unit ? el('small', { text: ` ${r.unit}` }) : ''),
              cols.map((c) => {
                const cell = c.cells[r.key];
                if (!cell || cell.value == null) return el('td', { class: 'na', text: '' });
                const title = `median ${fmt(cell.value, r.decimals)} · range ${fmt(cell.min, r.decimals)}–${fmt(cell.max, r.decimals)}${cell.artifact ? ' · isolated spike excluded as probable artefact' : ''}`;
                return el('td', { class: `${cell.artifact ? 'art' : ''} ${c.validated ? 'ok' : ''}`, title }, fmt(cell.value, r.decimals), cell.artifact ? el('i', { 'aria-label': 'artefact excluded', text: '◆' }) : null);
              }))),
            el('tr', { class: 'fluid' }, el('th', {}, 'IV intake', el('small', { text: ' mL' })), cols.map((c) => el('td', { text: c.intakeMl ? fmt(c.intakeMl, 1) : '0' })))),
          el('tfoot', {}, el('tr', {}, el('th', { text: '' }), cols.map((c) => el('td', {},
            c.validated ? el('span', { class: 'valid', title: `${c.validated.user} · ${time(c.validated.at)} · ${c.validated.controlId}`, text: '✓ validated' }) :
              c.complete ? el('button', { class: 'btn small', type: 'button', onclick: () => validate(c.start), text: 'Validate' }) : el('span', { class: 'meta', text: '…' }))))))));
    const sc = panel.querySelector('.fs-scroll');
    if (sc) sc.scrollLeft = sc.scrollWidth;
  };
  const validate = async (start) => {
    busy = true;
    const r = await send(`api/beds/${encodeURIComponent(bed)}/flowsheet/${start}/validate`, 'POST');
    busy = false;
    if (r.status === 401 || r.status === 403) return;
    if (!r.ok) { const p = await r.json().catch(() => ({})); toast(p.detail ?? `Could not validate (HTTP ${r.status}).`); }
    else toast('Validated. Sent to the EMR as ORU^R01 (OBX-11 = F).');
    paint();
  };
  paint();
  const t = setInterval(paint, 10000);
  return { node: panel, dispose: () => clearInterval(t) };
}

// ============================================================================================
//  SBAR handover report (printable)
// ============================================================================================

export async function renderHandover({ view, cleanup }, bed) {
  const doc = el('article', { class: 'handover' });
  view.append(doc);
  const load = async () => {
    const data = bed ? [await getJson(`api/beds/${encodeURIComponent(bed)}/handover`).catch(() => null)].filter(Boolean) : await getJson('api/handover').catch(() => []);
    const rows = data.filter((h) => h.situation.patient);
    doc.replaceChildren(
      el('header', { class: 'ho-head' },
        el('div', {}, el('h1', { text: bed ? `Handover · ${bed}` : 'Shift handover · Intensive care unit' }),
          el('p', { text: `Generated ${new Date().toLocaleString()} from live device data, ADT and the alarm log. Check every item at the bedside.` })),
        el('div', { class: 'acts' },
          bed ? el('a', { class: 'btn', href: '#/handover', text: 'Whole unit' }) : null,
          el('button', { class: 'btn primary', type: 'button', onclick: () => window.print(), text: 'Print' }))),
      ...(rows.length === 0 ? [el('p', { class: 'empty-note', text: 'No admitted patients.' })] : rows.map(handoverCard)));
  };
  await load();
  const t = setInterval(load, 30000);
  cleanup(() => clearInterval(t));
}

function handoverCard(h) {
  const S = h.situation, B = h.background, A = h.assessment;
  const p = S.patient;
  const age = ageFromDob(p.birthDate);
  const n = S.news2;
  const vent = B.vent;
  return el('section', { class: 'ho-card' },
    el('header', {},
      el('a', { class: 'ho-bed', href: `#/bed/${h.bed}`, text: h.bed }),
      el('div', { class: 'ho-who' }, el('b', { text: p.displayName }), el('span', { text: `${p.sex ?? ''}${age != null ? ` · ${age} y` : ''} · ${p.mrn} · visit ${p.visitNumber ?? '—'} · admitted ${B.admittedAt ? `${ago(B.admittedAt)} ago` : '—'}` })),
      n ? el('div', { class: `ho-news r-${n.risk}` }, el('small', { text: 'NEWS2' }), el('b', { text: String(n.total) }), n.delta ? el('i', { text: `${n.delta > 0 ? '+' : ''}${n.delta}/h` }) : null) : null),
    el('div', { class: 'sbar' },
      el('div', { class: 'sb' }, el('h3', {}, el('span', { text: 'S' }), 'Situation'),
        el('p', { text: n ? `NEWS2 ${n.total}: ${n.response}.` : 'Vital signs incomplete.' }),
        S.activeAlarms.length ? el('ul', {}, S.activeAlarms.map((a) => el('li', { class: `prio-txt-${a.priority}`, text: `${a.text}${a.value ? ` ${a.value}` : ''}` }))) : el('p', { class: 'muted', text: 'No active alarms.' })),
      el('div', { class: 'sb' }, el('h3', {}, el('span', { text: 'B' }), 'Background'),
        el('ul', {},
          el('li', { text: vent ? `Ventilated: ${vent.mode}, VT ${fmt(vent.vtSet)} mL, RR ${fmt(vent.rrSet)}, PEEP ${fmt(vent.peep)}, FiO₂ ${fmt(vent.fiO2)} %` : 'Not ventilated' }),
          B.infusions.length ? B.infusions.map((i) => el('li', { text: `${i.drug}: ${i.doseUnit === 'mL/h' ? '' : `${i.dose} ${i.doseUnit} · `}${fmt(i.rate, 1)} mL/h · ${fmt(i.vtbi)} mL left${i.state !== 'RUNNING' ? ` · ${i.state.toLowerCase()}` : ''}` })) : el('li', { text: 'No infusions' }),
          B.customLimits ? el('li', { text: 'Custom alarm limits in place' }) : null)),
      el('div', { class: 'sb' }, el('h3', {}, el('span', { text: 'A' }), `Assessment`, el('small', { text: ` last ${A.trendMinutes} min` })),
        el('table', { class: 'ho-vitals' }, el('thead', {}, el('tr', {}, ['', 'min', 'median', 'max'].map((x) => el('th', { text: x })))),
          el('tbody', {}, A.vitals.filter((v) => v.median != null).map((v) => el('tr', {}, el('td', {}, v.label, el('small', { text: ` ${v.unit}` })),
            el('td', { text: fmt(v.min, v.decimals) }), el('td', { text: fmt(v.median, v.decimals) }), el('td', { text: fmt(v.max, v.decimals) }))))),
        el('p', { class: 'muted', text: `IV intake ${fmt(A.intakeLastHourMl)} mL · ${A.alarms.reduce((s, a) => s + a.count, 0)} alarms${A.alarms.length ? `: ${A.alarms.slice(0, 3).map((a) => `${a.text} ×${a.count}`).join(', ')}` : ''}` })),
      el('div', { class: 'sb' }, el('h3', {}, el('span', { text: 'R' }), 'Recommendation'),
        el('ul', { class: 'recs' }, h.recommendation.map((r) => el('li', { class: `lvl-${r.level}`, text: r.text }))))));
}

// ============================================================================================
//  Audit trail
// ============================================================================================

export function auditPanel(bed) {
  const panel = el('section', { class: 'panel' });
  const paint = async () => {
    const list = await getJson(`api/audit${bed ? `?bed=${encodeURIComponent(bed)}` : ''}`).catch(() => []);
    panel.replaceChildren(el('h2', {}, 'Audit trail', el('span', { class: 'meta', text: 'every acknowledgement, limit change, validation and recording' })),
      list.length === 0 ? el('p', { class: 'empty-note', text: 'Nothing recorded yet. Acknowledge an alarm, change a limit or validate a flowsheet column.' }) :
        el('table', { class: 'audit' }, el('tbody', {}, list.slice(0, 60).map((e) => el('tr', {},
          el('td', { class: 't', text: time(e.at) }), el('td', { text: e.bed ?? '' }), el('td', {}, el('b', { text: e.action }), el('div', { class: 'kind', text: e.detail })),
          el('td', { class: 'kind', text: e.user }))))));
  };
  paint();
  const t = setInterval(paint, 5000);
  return { node: panel, dispose: () => clearInterval(t) };
}

// ============================================================================================

export function toast(text) {
  const t = el('div', { class: 'toast', role: 'status', text });
  document.body.append(t);
  setTimeout(() => t.classList.add('out'), 3200);
  setTimeout(() => t.remove(), 3800);
}

// ============================================================================================
//  Rhythm: the gateway's own ECG analysis, with a Poincaré plot and an RR tachogram
// ============================================================================================

export function rhythmPanel(bed) {
  const panel = el('section', { class: 'panel rhythm-panel' });
  const label = el('div', { class: 'rh-label' });
  const facts = el('dl', { class: 'rh-facts' });
  const poincare = el('canvas', { class: 'poincare', 'aria-label': 'Poincaré plot of RR intervals' });
  const tacho = el('canvas', { class: 'tacho', 'aria-label': 'RR tachogram' });
  panel.append(
    el('h2', {}, 'Rhythm', el('span', { class: 'meta', text: 'QRS detection on the raw ECG, independent of the monitor' })),
    label, facts,
    el('div', { class: 'rh-plots' },
      el('figure', {}, poincare, el('figcaption', { text: 'Poincaré: RRₙ against RRₙ₊₁' })),
      el('figure', {}, tacho, el('figcaption', { text: 'RR tachogram, last 60 beats' }))));
  const paint = async () => {
    const d = await getJson(`api/beds/${encodeURIComponent(bed)}/beats`).catch(() => null);
    if (!d) return;
    const s = d.status;
    const b = state.beds.get(bed);
    label.className = `rh-label ${s.asystole || s.vtRun ? 'hi' : s.atrialFibrillation ? 'med' : ''}`;
    label.textContent = s.label;
    const kv = (k, v) => el('div', {}, el('dt', { text: k }), el('dd', { text: v }));
    facts.replaceChildren(
      kv('HR from ECG', s.heartRate == null ? '--' : `${fmt(s.heartRate)} bpm`),
      kv('HR from monitor', b?.hr == null ? '--' : `${fmt(b.hr)} bpm`),
      kv('PVCs', `${fmt(s.pvcPerMinute, 1)}/min`),
      kv('RR irregularity', s.irregularity == null ? '--' : fmt(s.irregularity, 3)),
      kv('Beats (60 s)', String(s.beats)));
    drawPoincare(poincare, d.beats);
    drawTacho(tacho, d.beats.slice(-60));
  };
  paint();
  const t = setInterval(paint, 2000);
  return { node: panel, dispose: () => clearInterval(t) };
}

function setup(canvas) {
  const dpr = Math.min(2, window.devicePixelRatio || 1);
  const w = canvas.clientWidth, h = canvas.clientHeight;
  if (canvas.width !== Math.round(w * dpr)) { canvas.width = Math.round(w * dpr); canvas.height = Math.round(h * dpr); }
  const ctx = canvas.getContext('2d');
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, w, h);
  return { ctx, w, h };
}

const css = (v) => getComputedStyle(document.documentElement).getPropertyValue(v).trim();

function drawPoincare(canvas, beats) {
  const { ctx, w, h } = setup(canvas);
  const pts = [];
  for (let i = 1; i < beats.length; i++) if (beats[i - 1].rrMs > 0 && beats[i].rrMs > 0) pts.push([beats[i - 1].rrMs, beats[i].rrMs, beats[i].type === 'V' || beats[i - 1].type === 'V']);
  const lo = 250, hi = 1600;
  const X = (v) => 6 + ((v - lo) / (hi - lo)) * (w - 12);
  const Y = (v) => h - 6 - ((v - lo) / (hi - lo)) * (h - 12);
  ctx.strokeStyle = css('--line-2'); ctx.setLineDash([3, 4]);
  ctx.beginPath(); ctx.moveTo(X(lo), Y(lo)); ctx.lineTo(X(hi), Y(hi)); ctx.stroke(); ctx.setLineDash([]);
  for (const [a, b, v] of pts.slice(-150)) {
    ctx.fillStyle = v ? 'rgba(255, 90, 90, .85)' : 'rgba(75, 227, 154, .7)';
    ctx.beginPath(); ctx.arc(X(Math.min(hi, a)), Y(Math.min(hi, b)), 2.4, 0, Math.PI * 2); ctx.fill();
  }
}

function drawTacho(canvas, beats) {
  const { ctx, w, h } = setup(canvas);
  const rr = beats.filter((b) => b.rrMs > 0);
  if (rr.length < 2) return;
  const lo = 250, hi = 1600;
  const Y = (v) => h - 6 - ((Math.min(hi, v) - lo) / (hi - lo)) * (h - 12);
  const bw = (w - 4) / 60;
  rr.forEach((b, i) => {
    ctx.fillStyle = b.type === 'V' ? 'rgba(255, 90, 90, .9)' : 'rgba(69, 200, 242, .75)';
    const x = 2 + i * bw;
    ctx.fillRect(x, Y(b.rrMs), Math.max(1, bw - 1.5), h - 6 - Y(b.rrMs));
  });
}

// ============================================================================================
//  Outbound interface: store-and-forward queue, dead letters, simulated EMR fault injection
// ============================================================================================

export function outboundPanel() {
  const panel = el('section', { class: 'panel outbound' });
  const spark = el('canvas', { class: 'q-spark', 'aria-label': 'Queue depth, last 3 minutes' });
  const head = el('div', { class: 'q-head' });
  const modes = el('div', { class: 'seg-btn', role: 'group', 'aria-label': 'Simulated EMR behaviour' });
  const body = el('div');
  const MODES = [['Online', 'Online'], ['Down', 'Down'], ['Slow', 'Slow'], ['Reject', 'Rejects all'], ['Flaky', 'Flaky']];
  for (const [m, label] of MODES) {
    modes.append(el('button', { type: 'button', 'data-mode': m, onclick: async () => {
      await send(`api/emr/mode/${m}`, 'PUT');
      paint();
    }, text: label }));
  }
  panel.append(
    el('h2', {}, 'Outbound interface', el('span', { class: 'meta', text: 'store-and-forward · persistent MLLP connection · FIFO with retry and back-off · dead-letter queue' })),
    head,
    el('div', { class: 'q-grid' },
      el('figure', {}, spark, el('figcaption', { text: 'Messages waiting for an ACK, last 3 minutes' })),
      el('div', { class: 'emr-ctl' }, el('b', { text: 'Simulated EMR' }), el('p', { class: 'meta', text: 'Break the downstream system and watch nothing get lost.' }), modes, el('div', { class: 'emr-stats' }))),
    body);
  const paint = async () => {
    const d = await getJson('api/outbound').catch(() => null);
    if (!d) return;
    const q = d.queue, emr = d.emr;
    const stat = (k, v, cls = '') => el('div', { class: `q-stat ${cls}` }, el('dt', { text: k }), el('dd', { text: v }));
    head.replaceChildren(el('dl', { class: 'q-stats' },
      stat('Destination', q.destination ?? 'none'),
      stat('Connection', q.connected ? 'connected' : q.depth ? 'retrying' : 'idle', q.connected ? 'ok' : q.depth ? 'bad' : ''),
      stat('Queued', String(q.depth), q.depth > 20 ? 'bad' : ''),
      stat('Oldest waiting', q.depth ? `${q.oldestAgeSeconds} s` : '–'),
      stat('Delivered', String(q.delivered), 'ok'),
      stat('Retries', String(q.retries)),
      stat('Rejected', String(q.rejected), q.rejected ? 'warn' : ''),
    ));
    if (q.lastError && q.depth) head.append(el('p', { class: 'q-err', text: `Last error: ${q.lastError}. Next attempt in ${q.nextAttemptInSeconds} s (attempt ${q.headAttempts + 1}).` },
      el('button', { class: 'btn small', type: 'button', onclick: async () => { await send('api/outbound/retry', 'POST'); paint(); }, text: 'Retry now' })));
    modes.querySelectorAll('button').forEach((b) => b.setAttribute('aria-pressed', String(b.dataset.mode === emr.mode)));
    panel.querySelector('.emr-stats').textContent = `received ${emr.received} · accepted ${emr.accepted} · errors ${emr.errors} · duplicates ${emr.duplicates}`;
    drawDepth(spark, q.depthHistory);
    body.replaceChildren(
      el('h3', { class: 'sub' }, 'Dead letters', el('span', { class: 'meta', text: ' rejected by the EMR (AE/AR): fix the cause, then resend or discard' })),
      q.deadLetters.length === 0 ? el('p', { class: 'empty-note small', text: 'None. Switch the EMR to “Rejects all” to see what happens.' }) :
        el('table', { class: 'audit' }, el('tbody', {}, q.deadLetters.slice(0, 12).map((x) => el('tr', {},
          el('td', { class: 't', text: time(x.enqueuedAt) }), el('td', { text: x.bed ?? '' }),
          el('td', {}, el('b', { text: `${x.type} ${x.controlId}` }), el('div', { class: 'kind', text: x.lastError ?? '' })),
          el('td', { class: 'acts' },
            el('button', { class: 'btn small', type: 'button', onclick: async () => { await send(`api/outbound/dead/${x.id}/resend`, 'POST'); paint(); }, text: 'Resend' }),
            el('button', { class: 'btn small ghost', type: 'button', onclick: async () => { await send(`api/outbound/dead/${x.id}`, 'DELETE'); paint(); }, text: 'Discard' })))))));
  };
  paint();
  const t = setInterval(paint, 1500);
  return { node: panel, dispose: () => clearInterval(t) };
}

function drawDepth(canvas, hist) {
  const { ctx, w, h } = setup(canvas);
  if (!hist?.length) return;
  const max = Math.max(10, ...hist);
  const X = (i) => (i / Math.max(1, 179)) * w;
  const Y = (v) => h - 4 - (v / max) * (h - 12);
  const off = 180 - hist.length;
  ctx.beginPath();
  ctx.moveTo(X(off), h);
  hist.forEach((v, i) => ctx.lineTo(X(off + i), Y(v)));
  ctx.lineTo(X(off + hist.length - 1), h);
  ctx.closePath();
  const g = ctx.createLinearGradient(0, 0, 0, h);
  g.addColorStop(0, 'rgba(255, 198, 26, .45)'); g.addColorStop(1, 'rgba(255, 198, 26, .03)');
  ctx.fillStyle = g; ctx.fill();
  ctx.beginPath();
  hist.forEach((v, i) => (i ? ctx.lineTo(X(off + i), Y(v)) : ctx.moveTo(X(off + i), Y(v))));
  ctx.strokeStyle = '#ffc61a'; ctx.lineWidth = 1.5; ctx.stroke();
  ctx.fillStyle = css('--muted'); ctx.font = '11px Saira, sans-serif';
  ctx.fillText(`max ${max}`, 4, 12);
}
