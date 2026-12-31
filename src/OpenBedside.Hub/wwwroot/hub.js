// Enterprise view: polls the hub's read model every 2 s. Deliberately small and dependency-free.
const $ = s => document.querySelector(s);
const h = (tag, attrs = {}, ...kids) => {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (v == null || v === false) continue;
    if (k === 'class') e.className = v; else e.setAttribute(k, v === true ? '' : v);
  }
  for (const k of kids.flat()) if (k != null && k !== false) e.append(k instanceof Node ? k : String(k));
  return e;
};
const num = (v, d = 0) => (v == null ? '–' : (+v).toFixed(d));
const ago = s => (s < 60 ? `${s}s ago` : `${Math.round(s / 60)} min ago`);
const clock = iso => new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
const bedNo = b => b.replace(/^\D+-?/, '');

function site(s) {
  const facts = [
    h('span', {}, h('b', {}, `${s.occupied}/${s.beds}`), 'beds occupied'),
    h('span', { class: s.risk.high ? 'bad' : '' }, h('b', {}, s.risk.high), 'high risk'),
    h('span', { class: s.alarms.high ? 'bad' : s.alarms.medium ? 'warn' : '' }, h('b', {}, s.alarms.total), 'active alarms'),
    h('span', {}, h('b', {}, s.devicesOnline), 'devices online'),
    h('span', { class: s.outboundQueue > 20 ? 'warn' : '' }, h('b', {}, s.outboundQueue), 'HL7 queued'),
  ];
  const beds = s.bedMap.map(b => h('span', {
    class: `bed ${b.occupied ? `r-${b.risk ?? 'none'}` : 'vacant'} ${b.topAlarmPriority ? `a-${b.topAlarmPriority}` : ''}`,
    title: `${b.bed}${b.occupied ? ` · NEWS2 ${b.news2 ?? '–'}` : ' · vacant'}${b.topAlarmPriority ? ` · ${b.topAlarmPriority} alarm` : ''}`,
  }, bedNo(b.bed)));
  return h('article', { class: `site ${s.reachable ? '' : 'unreachable'} ${s.alarms.high ? 'has-high' : ''}` },
    h('header', {}, h('h3', {}, s.name), h('span', { class: 'beat' }, h('i'), s.reachable ? `live · ${ago(s.lastSeenSeconds)}` : `no heartbeat for ${ago(s.lastSeenSeconds).replace(' ago', '')}`)),
    h('div', { class: 'beds', role: 'img', 'aria-label': `${s.occupied} of ${s.beds} beds occupied, ${s.risk.high} at high risk` }, beds),
    h('div', { class: 'facts' }, facts));
}

function riskRow(r) {
  const cue = r.alarm
    ? h('span', { class: `cue p-${r.alarmPriority}` }, r.alarm)
    : r.forecast ? h('span', { class: 'cue trend' }, `${/ below /.test(r.forecast) ? '↘' : '↗'} ${r.forecast}`) : h('span', { class: 'cue' }, '–');
  return h('tr', {},
    h('td', {}, h('span', { class: `score r-${r.risk ?? ''}` }, r.news2 ?? '–')),
    h('td', { class: 'who' }, h('b', {}, r.patient ?? 'Unknown'), h('small', {}, r.mrn)),
    h('td', { class: 'where' }, r.siteName, h('br'), h('small', {}, r.bed)),
    h('td', { class: 'n' }, num(r.hr)), h('td', { class: 'n' }, num(r.spo2)), h('td', { class: 'n' }, num(r.map)),
    h('td', {}, cue));
}

function feedItem(f, names) {
  return h('li', {},
    h('time', { datetime: f.at }, clock(f.at)),
    h('span', { class: `t ${f.priority ? `p-${f.priority}` : ''}` }, f.text),
    h('span', { class: 'w' }, `${names[f.site] ?? f.site}${f.bed ? ` · ${f.bed}` : ''}`));
}

async function refresh() {
  try {
    const [sites, risk, feed, bus] = await Promise.all(['/api/sites', '/api/at-risk?max=15', '/api/feed?max=40', '/api/bus'].map(u => fetch(u).then(r => r.json())));
    const names = Object.fromEntries(sites.map(s => [s.site, s.name]));
    $('#sites').replaceChildren(...(sites.length ? sites.map(site) : [h('div', { class: 'empty' }, 'No gateway has reported yet. Point a gateway at this hub (HubForwarding:Url) or at the same RabbitMQ exchange.')]));
    $('#risk').replaceChildren(...(risk.length ? risk.map(riskRow) : [h('tr', {}, h('td', { colspan: 7, class: 'empty' }, 'No admitted patients reported.'))]));
    $('#feed').replaceChildren(...(feed.length ? feed.map(f => feedItem(f, names)) : [h('li', { class: 'empty' }, 'Alarms and admissions will appear here.')]));

    const beds = sites.reduce((a, s) => a + s.occupied, 0);
    const live = sites.filter(s => s.reachable).length;
    $('#scope').textContent = sites.length
      ? `${sites.length} site${sites.length > 1 ? 's' : ''} (${live} live) · ${beds} patients monitored`
      : 'Waiting for the first site…';
    const busEl = $('#bus');
    busEl.className = `bus ${bus.connected ? '' : 'down'}`;
    busEl.replaceChildren(h('span', { class: 'dot' }), `${bus.transport === 'RabbitMq' ? 'RabbitMQ' : 'In-process'} ${bus.connected ? 'connected' : 'reconnecting'} · ${bus.consumed.toLocaleString()} events`);
  } catch (e) {
    $('#scope').textContent = `Hub unreachable: ${e.message}`;
  }
}

refresh();
setInterval(refresh, 2000);
