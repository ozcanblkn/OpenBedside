// Trajectory panel: the last 15 minutes and a 30-minute projection drawn as a fan, with the alarm
// threshold and the estimated time to cross it. The projection comes from the gateway (Theil–Sen
// slope with a median-absolute-deviation band). Extrapolation, not a validated prediction: it says so.

import { el } from './dom.js';

const KEY = { NEWS2: 'news2', MAP: 'map', SpO2: 'spO2', HR: 'hr', RR: 'rr' };
const LABEL = { NEWS2: 'NEWS2', MAP: 'MAP', SpO2: 'SpO₂', HR: 'HR', RR: 'RR' };
const UNIT = { NEWS2: '', MAP: 'mmHg', SpO2: '%', HR: 'bpm', RR: '/min' };
const COLOR = { NEWS2: '--text', MAP: '--bp', SpO2: '--spo2', HR: '--ecg', RR: '--resp' };
const css = (n) => getComputedStyle(document.documentElement).getPropertyValue(n).trim();

export function forecastPanel() {
  const node = el('section', { class: 'panel forecast' });
  const tabs = el('div', { class: 'seg-btn fc-tabs', role: 'tablist', 'aria-label': 'Parameter' });
  const canvas = el('canvas', { class: 'fan', 'aria-label': 'Trend and 30-minute projection' });
  const banner = el('p', { class: 'fc-banner', hidden: true });
  const rows = el('table', { class: 'fc-rows' });
  node.append(
    el('h2', {}, 'Trajectory', el('span', { class: 'meta', text: 'last 15 min, and up to 30 ahead (never more than twice the history)' })),
    banner, tabs, canvas, rows,
    el('p', { class: 'fc-note', text: 'Robust trend extrapolation (Theil–Sen) with an uncertainty band. A prompt to look, not a prediction model.' }));
  let pts = [], fc = null, chosen = null, userChose = false;

  const draw = () => {
    const proj = fc?.projections?.find((p) => p.parameter === chosen);
    fan(canvas, pts, chosen, proj);
  };
  const update = (b) => {
    fc = b.forecast;
    if (!fc || !fc.projections?.length) {
      banner.hidden = true; tabs.replaceChildren(); rows.replaceChildren();
      fan(canvas, [], null, null, b.patient ? 'Collecting trend data: the projection starts after a few minutes.' : 'No patient admitted.');
      return;
    }
    if (!userChose || !fc.projections.some((p) => p.parameter === chosen)) chosen = fc.warning?.parameter ?? fc.projections[0].parameter;
    banner.hidden = !fc.warning;
    if (fc.warning) banner.replaceChildren(el('b', { text: `${Math.max(1, Math.round(fc.warning.minutes))} min` }), ' ', fc.warning.text);
    tabs.replaceChildren(...fc.projections.map((p) => el('button', {
      type: 'button', role: 'tab', 'aria-selected': String(p.parameter === chosen), 'aria-pressed': String(p.parameter === chosen),
      onclick: () => { chosen = p.parameter; userChose = true; update(b); }, text: LABEL[p.parameter],
    })));
    rows.replaceChildren(el('tbody', {}, fc.projections.map((p) => el('tr', { class: p.parameter === chosen ? 'on' : '' },
      el('th', { text: LABEL[p.parameter] }),
      el('td', { class: 'n', text: fmt(p.current) }),
      el('td', { class: `dir ${p.direction}`, text: p.direction === 'rising' ? '↗' : p.direction === 'falling' ? '↘' : '→' }),
      p.low === p.high
        ? el('td', { class: 'n', title: 'Limited to the physiological range' }, el('small', { text: p.direction === 'falling' ? '≤ ' : '≥ ' }), fmt(p.projected))
        : el('td', { class: 'n', text: fmt(p.projected) }, el('small', { text: ` ${fmt(p.low)}–${fmt(p.high)}` })),
      el('td', { class: `eta ${p.minutesToThreshold > 0 && p.minutesToThreshold <= 30 ? 'soon' : ''}`, text: p.minutesToThreshold === 0 ? 'beyond limit' : p.minutesToThreshold > 0 ? `${p.minutesToThreshold > 120 ? '>2 h' : `${Math.round(p.minutesToThreshold)} min`} to ${p.threshold}` : '' })))));
    draw();
  };
  const onTheme = () => draw();
  window.addEventListener('themechange', onTheme);
  return { node, update, setTrend: (p) => { pts = p; draw(); }, dispose: () => window.removeEventListener('themechange', onTheme) };
}

const fmt = (v) => (v == null ? '–' : Math.abs(v) >= 20 ? Math.round(v) : (+v).toFixed(1));

function fan(canvas, points, param, proj, message) {
  const dpr = window.devicePixelRatio || 1;
  const r = canvas.getBoundingClientRect();
  if (!r.width) return;
  canvas.width = Math.round(r.width * dpr); canvas.height = Math.round(r.height * dpr);
  const ctx = canvas.getContext('2d');
  ctx.scale(dpr, dpr);
  const W = r.width, H = r.height, L = 30, R = 8, T = 10, B = 18;
  ctx.font = 'semi-condensed 11px Saira, sans-serif';
  if (!param || !proj) {
    ctx.fillStyle = css('--faint');
    ctx.fillText(message ?? 'Choose a parameter.', 10, H / 2);
    return;
  }
  const key = KEY[param];
  const now = Date.now();
  const t0 = now - 15 * 60000, t1 = now + proj.horizonMinutes * 60000;
  const hist = points.filter((p) => p.t >= t0 && p[key] != null);
  const vals = [...hist.map((p) => p[key]), proj.low, proj.high, proj.current, proj.threshold].filter((v) => v != null);
  let lo = Math.min(...vals), hi = Math.max(...vals);
  const pad = Math.max(1, (hi - lo) * 0.12); lo -= pad; hi += pad;
  if (param === 'NEWS2') { lo = Math.max(-0.5, lo); }
  const X = (t) => L + ((t - t0) / (t1 - t0)) * (W - L - R);
  const Y = (v) => T + (1 - (v - lo) / (hi - lo || 1)) * (H - T - B);

  // grid and axis
  ctx.strokeStyle = css('--line'); ctx.fillStyle = css('--faint'); ctx.lineWidth = 1;
  for (let k = 0; k <= 3; k++) {
    const v = lo + ((hi - lo) * k) / 3;
    ctx.beginPath(); ctx.moveTo(L, Y(v)); ctx.lineTo(W - R, Y(v)); ctx.stroke();
    ctx.fillText(Math.round(v).toString(), 2, Y(v) + 4);
  }
  ctx.fillText('−15 min', L, H - 4);
  ctx.textAlign = 'center'; ctx.fillText('now', X(now), H - 4);
  ctx.textAlign = 'right'; ctx.fillText(`+${proj.horizonMinutes} min`, W - R, H - 4); ctx.textAlign = 'left';

  // future zone
  ctx.fillStyle = css('--ink-2'); ctx.globalAlpha = 0.55;
  ctx.fillRect(X(now), T, X(t1) - X(now), H - T - B); ctx.globalAlpha = 1;
  ctx.strokeStyle = css('--line-2'); ctx.setLineDash([2, 3]);
  ctx.beginPath(); ctx.moveTo(X(now), T); ctx.lineTo(X(now), H - B); ctx.stroke(); ctx.setLineDash([]);

  // threshold
  if (proj.threshold != null && proj.threshold > lo && proj.threshold < hi) {
    ctx.strokeStyle = css('--al-high'); ctx.globalAlpha = 0.8; ctx.setLineDash([5, 4]);
    ctx.beginPath(); ctx.moveTo(L, Y(proj.threshold)); ctx.lineTo(W - R, Y(proj.threshold)); ctx.stroke();
    ctx.setLineDash([]); ctx.globalAlpha = 1;
    ctx.fillStyle = css('--al-high-text'); ctx.fillText(`limit ${proj.threshold}`, L + 4, Y(proj.threshold) - 4);
  }

  const color = css(COLOR[param]) || css('--text');
  // fan: band widens from "now" to the horizon
  ctx.fillStyle = color; ctx.globalAlpha = 0.22;
  ctx.beginPath();
  ctx.moveTo(X(now), Y(proj.current));
  ctx.lineTo(X(t1), Y(proj.high));
  ctx.lineTo(X(t1), Y(proj.low));
  ctx.closePath(); ctx.fill(); ctx.globalAlpha = 1;

  // history
  ctx.strokeStyle = color; ctx.lineWidth = 1.8; ctx.lineJoin = 'round';
  ctx.beginPath();
  hist.forEach((p, i) => (i ? ctx.lineTo(X(p.t), Y(p[key])) : ctx.moveTo(X(p.t), Y(p[key]))));
  ctx.stroke();
  // projection
  ctx.setLineDash([6, 4]);
  ctx.beginPath(); ctx.moveTo(X(now), Y(proj.current)); ctx.lineTo(X(t1), Y(proj.projected)); ctx.stroke();
  ctx.setLineDash([]);

  // crossing marker
  if (proj.minutesToThreshold > 0 && proj.minutesToThreshold <= proj.horizonMinutes) {
    const tx = X(now + proj.minutesToThreshold * 60000), ty = Y(proj.threshold);
    ctx.fillStyle = css('--al-high');
    ctx.beginPath(); ctx.arc(tx, ty, 5, 0, Math.PI * 2); ctx.fill();
    ctx.fillStyle = css('--al-high-text'); ctx.font = 'semi-condensed 600 12px Saira, sans-serif';
    ctx.textAlign = tx > W - 80 ? 'right' : 'left';
    ctx.fillText(`~${Math.round(proj.minutesToThreshold)} min`, tx + (tx > W - 80 ? -8 : 8), ty + (proj.direction === 'falling' ? 16 : -8));
    ctx.textAlign = 'left';
  }
  ctx.fillStyle = color; ctx.font = 'semi-condensed 600 12px Saira, sans-serif';
  ctx.fillText(`${LABEL[param]} ${UNIT[param]}`.trim(), L + 4, T + 12);
}
