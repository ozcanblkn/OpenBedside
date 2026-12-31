// Unit analytics: the last hour of the whole unit on one screen, and the alarm-fatigue numbers an
// alarm-management committee asks for. Everything is computed by the gateway (GET /api/analytics).

import { el, getJson } from './dom.js';

const css = (n) => getComputedStyle(document.documentElement).getPropertyValue(n).trim();

export function renderAnalytics({ view, cleanup }) {
  const kpis = el('div', { class: 'kpis' });
  const heat = el('section', { class: 'panel heat-panel' });
  const storm = el('canvas', { class: 'storm', 'aria-label': 'Alarm onsets per minute, last hour' });
  const top = el('section', { class: 'panel' });
  const beds = el('section', { class: 'panel' });
  const advice = el('section', { class: 'panel advice' });
  view.append(
    el('div', { class: 'an-head' },
      el('h1', { text: 'Unit analytics' }),
      el('p', { class: 'meta', text: 'Last 60 minutes, recomputed every 5 seconds from the alarm log and the trend store.' })),
    kpis,
    heat,
    el('div', { class: 'an-grid' },
      el('section', { class: 'panel' }, el('h2', {}, 'Alarm onsets', el('span', { class: 'meta', text: 'per minute, whole unit' })), storm),
      advice),
    el('div', { class: 'an-grid' }, top, beds));

  const paint = async () => {
    const a = await getJson('api/analytics?minutes=60').catch(() => null);
    if (!a) return;
    const kpi = (value, unit, label, note, cls = '') => el('div', { class: `kpi ${cls}` },
      el('div', { class: 'kpi-v' }, el('b', { text: value }), unit ? el('span', { text: unit }) : null),
      el('div', { class: 'kpi-l', text: label }), note ? el('div', { class: 'kpi-n', text: note }) : null);
    kpis.replaceChildren(
      kpi(String(a.perBedHour), '/bed·h', 'Alarm load', a.perBedHour > 10 ? 'Above 10 per bed-hour: fatigue territory' : 'Within a manageable range', a.perBedHour > 10 ? 'warn' : ''),
      kpi(String(a.total), '', 'Alarms in the last hour', `${a.byPriority.High} high · ${a.byPriority.Medium} medium · ${a.byPriority.Low} low`),
      kpi(a.medianAckSeconds == null ? '–' : fmtS(a.medianAckSeconds), '', 'Median time to acknowledge', a.p90AckSeconds == null ? 'No acknowledgements yet' : `90th percentile ${fmtS(a.p90AckSeconds)}`),
      kpi(`${a.transientShare}`, '%', 'Self-cleared within 10 s', `${a.transient} physiological alarms nobody needed to act on`, a.transientShare >= 30 ? 'warn' : ''));

    drawHeat(heat, a.heatmap);
    drawStorm(storm, a.perMinute);

    top.replaceChildren(el('h2', {}, 'Noisiest conditions', el('span', { class: 'meta', text: 'grouped by condition, not by value' })),
      a.topConditions.length === 0 ? el('p', { class: 'empty-note small', text: 'No alarms in the last hour.' }) :
        el('ol', { class: 'bars' }, a.topConditions.map((t) => el('li', {},
          el('span', { class: 'b-label' }, el('i', { class: `dot prio-dot-${t.priority}` }), t.text),
          el('span', { class: 'b-track' },
            el('i', { class: 'b-fill', style: `width:${(100 * t.count / a.topConditions[0].count).toFixed(1)}%` }),
            el('i', { class: 'b-trans', style: `width:${(100 * t.transient / a.topConditions[0].count).toFixed(1)}%`, title: `${t.transient} self-cleared within 10 s` })),
          el('b', { class: 'b-n', text: String(t.count) })))),
      el('p', { class: 'meta legend-line' }, el('i', { class: 'sw fill' }), 'all  ', el('i', { class: 'sw trans' }), 'self-cleared within 10 s'));

    const maxBed = Math.max(1, ...a.byBed.map((b) => b.count));
    beds.replaceChildren(el('h2', {}, 'Alarms by bed', el('span', { class: 'meta', text: 'high priority in red' })),
      el('ol', { class: 'bars' }, a.byBed.map((b) => el('li', { onclick: () => (location.hash = `#/bed/${b.bed}`), class: 'clickable' },
        el('span', { class: 'b-label' }, el('b', { text: b.bed }), ' ', el('small', { text: b.patient ?? 'vacant' })),
        el('span', { class: 'b-track' },
          el('i', { class: 'b-fill', style: `width:${(100 * b.count / maxBed).toFixed(1)}%` }),
          el('i', { class: 'b-high', style: `width:${(100 * b.high / maxBed).toFixed(1)}%` })),
        el('b', { class: 'b-n', text: String(b.count) })))));

    // concrete, rule-based suggestions from the numbers above
    const tips = [];
    for (const t of a.topConditions) {
      const share = t.count ? t.transient / t.count : 0;
      if (t.count >= 4 && share >= 0.4) tips.push([`${t.text}: ${Math.round(share * 100)} % cleared by itself within 10 s.`, 'Consider a longer alarm-condition delay or a tailored limit for the patients concerned.']);
    }
    if (a.perBedHour > 10) tips.push([`${a.perBedHour} alarms per bed-hour.`, 'Above roughly 10 per bed-hour, staff start to tune alarms out. Review default limits with the unit’s alarm committee.']);
    if (a.p90AckSeconds > 120) tips.push([`One alarm in ten waits over ${fmtS(a.p90AckSeconds)} for a person.`, 'Look at staffing per bed and at alarm routing to phones or pagers.']);
    const busiest = [...a.byBed].sort((x, y) => y.count - x.count)[0];
    if (busiest && busiest.count >= 2 * Math.max(1, a.total / Math.max(1, a.byBed.length))) tips.push([`${busiest.bed} produced ${busiest.count} of ${a.total} alarms.`, 'Check whether this patient’s limits still match their baseline.']);
    advice.replaceChildren(el('h2', {}, 'Suggestions', el('span', { class: 'meta', text: 'rule-based, from the numbers on this page' })),
      tips.length ? el('ul', { class: 'tips' }, tips.map(([what, why]) => el('li', {}, el('b', { text: what }), ' ', why)))
        : el('p', { class: 'empty-note small', text: 'Nothing stands out in the last hour.' }));
  };
  paint();
  const t = setInterval(paint, 5000);
  cleanup(() => clearInterval(t));
}

const fmtS = (s) => (s < 90 ? `${Math.round(s)} s` : `${Math.floor(s / 60)} m ${Math.round(s % 60)} s`);

/** Beds × minutes heatmap of the worst NEWS2 in each minute, coloured by the NEWS2 response bands. */
function drawHeat(panel, rows) {
  const color = (n) => n == null ? null : n >= 7 ? css('--al-high') : n >= 5 ? css('--al-med') : n >= 1 ? `color-mix(in oklch, ${css('--ecg')} ${20 + n * 12}%, ${css('--panel-2')})` : css('--panel-2');
  const grid = el('div', { class: 'heat', role: 'img', 'aria-label': 'NEWS2 per bed per minute, last hour' });
  for (const r of rows) {
    grid.append(el('a', { class: 'heat-bed', href: `#/bed/${r.bed}`, text: r.bed }));
    const row = el('div', { class: 'heat-row' });
    r.cells.forEach((n, i) => {
      const c = color(n);
      row.append(el('i', { class: n == null ? 'empty' : '', style: c ? `background:${c}` : '', title: `${r.bed}, ${60 - i} min ago: ${n ?? 'no data'}` }));
    });
    grid.append(row);
  }
  grid.append(el('span'), el('div', { class: 'heat-axis' }, el('span', { text: '60 min ago' }), el('span', { text: '30' }), el('span', { text: 'now' })));
  panel.replaceChildren(
    el('h2', {}, 'NEWS2, whole unit', el('span', { class: 'meta', text: 'worst score per bed per minute' })),
    grid,
    el('div', { class: 'heat-legend' },
      el('span', {}, el('i', { style: `background:${css('--panel-2')}` }), '0'),
      el('span', {}, el('i', { style: `background:${color(2)}` }), '1–4'),
      el('span', {}, el('i', { style: `background:${css('--al-med')}` }), '5–6 urgent'),
      el('span', {}, el('i', { style: `background:${css('--al-high')}` }), '7+ emergency')));
}

function drawStorm(canvas, perMinute) {
  const dpr = window.devicePixelRatio || 1;
  const r = canvas.getBoundingClientRect();
  canvas.width = Math.round(r.width * dpr); canvas.height = Math.round(r.height * dpr);
  const ctx = canvas.getContext('2d');
  ctx.scale(dpr, dpr);
  const w = r.width, h = r.height, max = Math.max(4, ...perMinute);

  ctx.strokeStyle = css('--line'); ctx.lineWidth = 1;
  ctx.fillStyle = css('--faint'); ctx.font = 'semi-condensed 11px Saira, sans-serif';
  for (const v of [0, Math.round(max / 2), max]) {
    const y = h - 18 - (v / max) * (h - 30);
    ctx.beginPath(); ctx.moveTo(24, y); ctx.lineTo(w, y); ctx.stroke();
    ctx.fillText(String(v), 2, y + 4);
  }
  perMinute.forEach((v, i) => {
    if (!v) return;
    const bh = (v / max) * (h - 30);
    ctx.fillStyle = v >= max * 0.75 ? css('--al-med') : css('--spo2');
    ctx.fillRect(24 + i * ((w - 24) / perMinute.length) + 1, h - 18 - bh, Math.max(2, (w - 24) / perMinute.length - 2), bh);
  });
  ctx.fillStyle = css('--faint');
  ctx.fillText('60 min ago', 24, h - 3);
  ctx.textAlign = 'right'; ctx.fillText('now', w, h - 3);

}
