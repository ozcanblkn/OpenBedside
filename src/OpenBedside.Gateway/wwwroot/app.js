import * as theme from './theme.js';
import { startTour, offerTour } from './tour.js';
import { openPalette, bindPaletteKeys } from './palette.js';
import { renderMap } from './map.js';
import { renderAnalytics } from './analytics.js';
import { forecastPanel } from './forecast.js';
theme.apply();
import { el, $, fmt, time, ago, ageFromDob, getJson, hl7Pre } from './dom.js';
import { Sweep, PvLoop, register, drawTrend } from './waves.js';
import { renderInterfaces, renderLab, hl7Viewer } from './panels.js';
import { openStrip, stripsPanel, limitsPanel, flowsheetPanel, renderHandover, auditPanel, toast, rhythmPanel, outboundPanel } from './clinical.js';

// ---------- state ----------
export const state = {
  beds: new Map(),      // bed → BedDto
  alarms: [],           // active alarms
  hl7: [],              // recent HL7 entries (newest first)
  sound: false,
};
const listeners = { wave: new Map(), vwave: new Map(), bed: new Set(), hl7: new Set(), tap: new Set(), alarms: new Set(), pumps: new Set(), strip: new Set() };
export const on = (kind, fn) => (listeners[kind].add(fn), () => listeners[kind].delete(fn));
const onWave = (bed, fn) => {
  if (!listeners.wave.has(bed)) listeners.wave.set(bed, new Set());
  listeners.wave.get(bed).add(fn);
  return () => listeners.wave.get(bed)?.delete(fn);
};
const onVwave = (bed, fn) => {
  if (!listeners.vwave.has(bed)) listeners.vwave.set(bed, new Set());
  listeners.vwave.get(bed).add(fn);
  return () => listeners.vwave.get(bed)?.delete(fn);
};

// ---------- SignalR ----------
export const hub = new signalR.HubConnectionBuilder()
  .withUrl('hubs/monitor')
  .withAutomaticReconnect({ nextRetryDelayInMilliseconds: (c) => Math.min(10000, 500 * 2 ** c.previousRetryCount) })
  .build();

hub.on('bed', (b) => { state.beds.set(b.bed, b); listeners.bed.forEach((f) => f(b)); });
hub.on('wave', (bed, ch, rate, samples) => listeners.wave.get(bed)?.forEach((f) => f(ch, rate, samples)));
hub.on('vwave', (bed, rate, paw, flow) => listeners.vwave.get(bed)?.forEach((f) => f(rate, paw, flow)));
hub.on('vent', (bed, vent) => { const b = state.beds.get(bed); if (b) { b.vent = vent; listeners.bed.forEach((f) => f(b)); } });
hub.on('pumps', (bed, pumps) => { const b = state.beds.get(bed); if (b) { b.pumps = pumps; listeners.pumps.forEach((f) => f(b)); } });
hub.on('status', () => refreshWard());
hub.on('hl7', (e) => { state.hl7.unshift(e); if (state.hl7.length > 300) state.hl7.length = 300; listeners.hl7.forEach((f) => f(e)); });
hub.on('alarms', (list) => { setAlarms(list); });
hub.on('alarm', (transition, a) => { if (transition === 'Raised') beep(a.priority); });
hub.on('tap', (batch) => listeners.tap.forEach((f) => f(batch)));
hub.on('strip', (s) => listeners.strip.forEach((f) => f(s)));
hub.on('hl7update', (e) => { const i = state.hl7.findIndex((x) => x.id === e.id); if (i >= 0) { state.hl7[i] = e; listeners.hl7.forEach((f) => f(e)); } });

const conn = $('#conn');
const setConn = (cls, text) => { conn.className = `conn ${cls}`; conn.textContent = text; };
hub.onreconnecting(() => setConn('bad', 'reconnecting'));
hub.onreconnected(async () => { setConn('ok', 'live'); await bootstrap(); if (tapWanted) hub.invoke('JoinTap'); });
hub.onclose(() => setConn('bad', 'offline'));

let tapWanted = false;
export async function setTap(onoff) {
  tapWanted = onoff;
  if (hub.state === 'Connected') await hub.invoke(onoff ? 'JoinTap' : 'LeaveTap');
}

async function refreshWard() {
  const ward = await getJson('api/ward');
  for (const b of ward) state.beds.set(b.bed, b);
  ward.forEach((b) => listeners.bed.forEach((f) => f(b)));
}

async function bootstrap() {
  const [ward, alarms, hl7] = await Promise.all([getJson('api/ward'), getJson('api/alarms'), getJson('api/hl7?max=200')]);
  state.beds = new Map(ward.map((b) => [b.bed, b]));
  state.hl7 = hl7;
  setAlarms(alarms);
}

// ---------- alarms: strip, counter, sound ----------
const PRIO = { High: 3, Medium: 2, Low: 1 };
function setAlarms(list) {
  state.alarms = list.sort((a, b) => PRIO[b.priority] - PRIO[a.priority] || a.raisedAt.localeCompare(b.raisedAt));
  const count = $('#alarm-count');
  const unacked = list.filter((a) => !a.acknowledgedAt);
  count.hidden = list.length === 0;
  count.textContent = String(list.length);
  const top = unacked[0] ?? list[0];
  count.className = `count ${top?.priority === 'Medium' ? 'med' : top?.priority === 'Low' ? 'low' : ''}`;

  const strip = $('#alarm-strip');
  strip.replaceChildren(...unacked.slice(0, 12).map((a) => el('button', {
    class: `alarm-chip prio-${a.priority} unacked`, type: 'button',
    title: `${a.bed}: ${a.text}${a.value ? ` (${a.value})` : ''} — click to open bed`,
    onclick: () => (location.hash = `#/bed/${a.bed}`),
  }, el('span', { class: 'sym', text: SYM[a.priority] }), el('b', { text: a.bed }), a.text, a.value ? ` ${a.value}` : '')));
  strip.hidden = unacked.length === 0;
  listeners.alarms.forEach((f) => f(state.alarms));
  paintCensus();
}

// Ward census: the whole unit at a glance, in the same order a charge nurse would ask.
function paintCensus() {
  const beds = [...state.beds.values()];
  const by = (r) => beds.filter((b) => b.news2?.risk === r).length;
  const al = (p) => state.alarms.filter((x) => x.priority === p).length;
  const links = beds.flatMap((b) => [b.links?.monitor, b.links?.ventilator, b.links?.pumps]).filter((l) => l?.seen);
  const item = (label, value, cls = '') => el('span', { class: `c-item ${cls}` }, el('b', { text: String(value) }), label);
  const sep = () => el('span', { class: 'c-sep' });
  $('#census').replaceChildren(
    el('span', { class: 'c-group' }, el('i', { text: 'Patients' }), item('of ' + beds.length + ' beds', beds.filter((b) => b.patient).length)),
    sep(),
    el('span', { class: 'c-group' }, el('i', { text: 'NEWS2' }),
      item('≥ 7 emergency', by('High'), by('High') ? 'hi' : ''),
      item('5–6 urgent', by('Medium'), by('Medium') ? 'med' : ''),
      item('single 3', by('LowMedium'), by('LowMedium') ? 'low' : '')),
    sep(),
    el('span', { class: 'c-group' }, el('i', { text: 'Alarms' }),
      item('high', al('High'), al('High') ? 'hi' : ''),
      item('medium', al('Medium'), al('Medium') ? 'med' : ''),
      item('low', al('Low'), al('Low') ? 'low' : '')),
    sep(),
    el('span', { class: 'c-group' }, el('i', { text: 'Devices' }), item('online of ' + links.length, links.filter((l) => l.online).length, links.some((l) => !l.online) ? 'med' : '')),
  );
}
setInterval(paintCensus, 2000);

export async function acknowledge(id) {
  await fetch(`api/alarms/${encodeURIComponent(id)}/ack`, { method: 'POST' });
}

let audio;
function beep(priority) {
  if (!state.sound) return;
  audio ??= new AudioContext();
  // IEC 60601-1-8 style: high = 3+2 pulses, medium = 3 pulses, low = 1–2 pulses
  const pattern = priority === 'High' ? [0, 0.18, 0.36, 0.8, 0.98] : priority === 'Medium' ? [0, 0.25, 0.5] : [0, 0.3];
  const freq = priority === 'High' ? 880 : priority === 'Medium' ? 660 : 520;
  for (const t of pattern) {
    const o = audio.createOscillator(), g = audio.createGain();
    o.frequency.value = freq; o.type = 'triangle';
    g.gain.setValueAtTime(0, audio.currentTime + t);
    g.gain.linearRampToValueAtTime(0.18, audio.currentTime + t + 0.02);
    g.gain.linearRampToValueAtTime(0, audio.currentTime + t + 0.13);
    o.connect(g).connect(audio.destination);
    o.start(audio.currentTime + t); o.stop(audio.currentTime + t + 0.15);
  }
}
$('#sound').addEventListener('click', (e) => {
  state.sound = !state.sound;
  e.currentTarget.setAttribute('aria-pressed', String(state.sound));
  e.currentTarget.title = `Alarm sound (${state.sound ? 'on' : 'off'})`;
  if (state.sound) { audio ??= new AudioContext(); audio.resume(); }
});

setInterval(() => { $('#clock').textContent = new Date().toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' }); }, 1000);

// ---------- sign-in (role-based access) ----------
const ROLE_TEXT = { 'acknowledge-alarms': 'acknowledge alarms', 'validate-chart': 'validate the flowsheet and record strips', 'change-alarm-limits': 'change alarm limits', 'operate-interfaces': 'operate the HL7 interfaces' };
state.user = { signedIn: false, can: [] };
async function loadMe() {
  state.user = await getJson('api/auth/me').catch(() => ({ signedIn: false, can: [] }));
  const btn = $('#user');
  btn.querySelector('.who').textContent = state.user.signedIn ? state.user.name : 'Sign in';
  btn.querySelector('.avatar').textContent = state.user.signedIn ? state.user.name.replace('Dr. ', '').split(' ').map((w) => w[0]).join('').slice(0, 2) : '';
  btn.classList.toggle('signed', state.user.signedIn);
  btn.dataset.role = state.user.role ?? '';
  btn.title = state.user.signedIn ? `${state.user.title} · click to switch user` : 'Sign in';
}
export async function signIn(reason) {
  const users = await getJson('api/auth/users');
  const dlg = el('dialog', { class: 'signin-dlg', 'aria-label': 'Sign in' },
    el('h2', { text: 'Sign in' }),
    el('p', { class: 'meta', text: reason ?? 'Viewing is open. Acting on alarms, the chart or the interfaces needs a role. Demo personas, no password.' }),
    el('div', { class: 'personas' }, users.map((u) => el('button', { type: 'button', class: `persona ${state.user.name === u.name ? 'current' : ''}`, 'data-role': u.role, onclick: async () => {
      await fetch(`api/auth/login/${u.id}`, { method: 'POST' });
      await loadMe();
      dlg.close();
      toast(`Signed in as ${u.name}`);
      route();
    } },
      el('span', { class: 'avatar', text: u.name.replace('Dr. ', '').split(' ').map((w) => w[0]).join('') }),
      el('b', { text: u.name }), el('small', { text: u.title }),
      el('ul', {}, u.can.map((c) => el('li', { text: ROLE_TEXT[c] ?? c })))))),
    el('div', { class: 'row-acts' },
      state.user.signedIn ? el('button', { class: 'btn ghost', type: 'button', onclick: async () => { await fetch('api/auth/logout', { method: 'POST' }); await loadMe(); dlg.close(); route(); }, text: 'Sign out' }) : null,
      el('button', { class: 'btn', type: 'button', onclick: () => dlg.close(), text: 'Cancel' })));
  document.body.append(dlg);
  dlg.addEventListener('close', () => dlg.remove());
  dlg.showModal();
}
$('#user').addEventListener('click', () => signIn());
$('#tour').addEventListener('click', () => startTour());
let appearance = null;
$('#appearance').addEventListener('click', () => {
  if (appearance) { appearance.close(); return; }
  appearance = theme.appearancePanel(() => { appearance = null; $('#appearance').setAttribute('aria-expanded', 'false'); });
  document.body.append(appearance.node);
  $('#appearance').setAttribute('aria-expanded', 'true');
});

// ---------- command palette ----------
const VIEWS = [['station', 'Central station', '▦'], ['map', 'Ward map', '◇'], ['alarms', 'Alarms', '!'], ['analytics', 'Unit analytics', '▮'], ['handover', 'Handover, whole unit', '≡'], ['interfaces', 'Interfaces and HL7 queue', '⇄'], ['lab', 'Protocol lab', '∿']];
function commands() {
  const cmds = [];
  const beds = [...state.beds.values()].sort((x, y) => x.bed.localeCompare(y.bed));
  for (const b of beds) {
    const risk = b.news2?.risk;
    cmds.push({
      group: 'Beds', icon: b.bed.replace(/^\D+-?/, ''), iconClass: `r-${risk ?? 'none'}`,
      title: `${b.bed}  ${b.patient?.name ?? 'Vacant'}`, hint: b.patient ? `${b.patient.mrn}${b.rhythm && !b.rhythm.learning ? ` · ${b.rhythm.label}` : ''}` : '',
      keywords: `${b.patient?.mrn ?? ''} ${b.patient?.visit ?? ''} ${b.bed.replace(/\D/g, '')}`,
      badge: b.news2 ? `NEWS2 ${b.news2.total}` : null, badgeClass: `r-${risk ?? 'none'}`, boost: 5,
      run: () => (location.hash = `#/bed/${encodeURIComponent(b.bed)}`),
    });
  }
  for (const [id, title, icon] of VIEWS) cmds.push({ group: 'Go to', icon, title, run: () => (location.hash = `#/${id}`) });
  for (const b of beds.filter((x) => x.patient)) cmds.push({ group: 'Actions', icon: '≡', title: `Handover report for ${b.bed}`, keywords: b.patient.name, run: () => (location.hash = `#/handover/${encodeURIComponent(b.bed)}`) });
  for (const [key, t] of Object.entries(theme.THEMES)) cmds.push({ group: 'Appearance', icon: '◐', title: `Theme: ${t.label}`, hint: theme.get().theme === key ? 'current' : '', run: () => theme.set({ theme: key }) });
  cmds.push({ group: 'Appearance', icon: '⇕', title: `Density: ${theme.get().density === 'compact' ? 'comfortable' : 'compact'}`, run: () => theme.set({ density: theme.get().density === 'compact' ? 'comfortable' : 'compact' }) });
  cmds.push({ group: 'Appearance', icon: '⛶', title: 'Wall display on/off', hint: 'F', run: () => $('#kiosk').click() });
  cmds.push({ group: 'Actions', icon: '?', title: 'Start the guided tour', run: () => startTour() });
  cmds.push({ group: 'Actions', icon: '♪', title: state.sound ? 'Mute alarm sound' : 'Turn alarm sound on', run: () => $('#sound').click() });
  for (const [id, label] of [['nurse', 'nurse (Aylin Kaya)'], ['physician', 'physician (Dr. Deniz Aras)'], ['biomed', 'clinical engineer (Emre Yıldız)']]) {
    cmds.push({ group: 'Sign in', icon: '◉', title: `Sign in as ${label}`, run: async () => { await fetch(`api/auth/login/${id}`, { method: 'POST' }); await loadMe(); toast(`Signed in as ${label}`); route(true); } });
  }
  if (state.user?.can?.includes('operate-interfaces')) {
    for (const m of ['Online', 'Down', 'Slow', 'Reject', 'Flaky']) cmds.push({ group: 'Simulated EMR', icon: '⇄', title: `Set simulated EMR to ${m}`, run: async () => { await fetch(`api/emr/mode/${m}`, { method: 'PUT' }); toast(`Simulated EMR is now ${m}`); } });
  }
  return cmds;
}
bindPaletteKeys(commands);
$('#palette-btn').addEventListener('click', () => openPalette(commands));
// Wall display: full screen, chrome hidden, for the screen above the nurses' station
const kiosk = async (on) => {
  document.body.classList.toggle('kiosk', on);
  $('#kiosk').setAttribute('aria-pressed', String(on));
  try { if (on && !document.fullscreenElement) await document.documentElement.requestFullscreen(); else if (!on && document.fullscreenElement) await document.exitFullscreen(); } catch { /* not allowed: keep the layout change */ }
  requestAnimationFrame(() => window.dispatchEvent(new Event('resize')));
};
$('#kiosk').addEventListener('click', () => kiosk(!document.body.classList.contains('kiosk')));
document.addEventListener('fullscreenchange', () => { if (!document.fullscreenElement) kiosk(false); });
document.addEventListener('keydown', (e) => {
  if (e.key.toLowerCase() === 'f' && !e.ctrlKey && !e.metaKey && !e.altKey && !/input|textarea|select/i.test(e.target.tagName)) kiosk(!document.body.classList.contains('kiosk'));
});
// Every write goes through fetch: answer 401 with the sign-in dialog and 403 with what the role lacks.
const rawFetch = window.fetch.bind(window);
window.fetch = async (input, init = {}) => {
  const r = await rawFetch(input, init);
  const method = (init.method ?? 'GET').toUpperCase();
  const url = String(input);
  if (method !== 'GET' && !url.includes('api/auth/')) {
    if (r.status === 401) signIn('Sign in to do that. Pick the role that matches the task.');
    else if (r.status === 403) toast(`${state.user.title ?? 'Your role'} cannot do that here. Switch user to a role that can.`);
  }
  return r;
};

// ---------- router ----------
let cleanup = [];
const view = $('#view');
function route(keepScroll = false) {
  const y = window.scrollY;
  cleanup.forEach((f) => f());
  cleanup = [];
  const [name, arg] = location.hash.replace(/^#\/?/, '').split('/');
  const current = name || 'station';
  document.querySelectorAll('.views a').forEach((a) => {
    const match = a.dataset.view === current || (current === 'bed' && a.dataset.view === 'station');
    if (match) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
  });
  view.replaceChildren();
  const ctx = { view, cleanup: (f) => cleanup.push(f) };
  switch (current) {
    case 'bed': renderBed(ctx, decodeURIComponent(arg ?? '')); break;
    case 'alarms': renderAlarms(ctx); break;
    case 'interfaces': {
      renderInterfaces(ctx);
      const audit = auditPanel();
      const outbound = outboundPanel();
      view.insertBefore(el('div', { class: 'after-panels first' }, outbound.node), view.children[2] ?? null);
      view.append(el('div', { class: 'after-panels' }, audit.node));
      ctx.cleanup(audit.dispose); ctx.cleanup(outbound.dispose);
      break;
    }
    case 'handover': renderHandover(ctx, arg ? decodeURIComponent(arg) : null); break;
    case 'lab': renderLab(ctx); break;
    case 'map': renderMap(ctx, { state, on, forecastOf: (b) => b.forecast }); break;
    case 'analytics': renderAnalytics(ctx); break;
    default: renderStation(ctx);
  }
  if (keepScroll) requestAnimationFrame(() => window.scrollTo(0, y)); else window.scrollTo(0, 0);
}
window.addEventListener('hashchange', () => route());
// canvases on paper read theme colours when drawn: redraw the view in place when the theme changes
window.addEventListener('themechange', () => { if (view.childElementCount) route(true); });

// ---------- central station ----------
// "Calm ward" design: stable beds are drawn quietly; only deteriorating beds get full colour,
// glow and an alarm line. Bed positions never move: nurses find beds by place, not by search.
const SYM = { High: '!!!', Medium: '!!', Low: '!' }; // IEC 60601-1-8 style priority markers
const svgNS = 'http://www.w3.org/2000/svg';
const ICONS = {
  monitor: 'M3 5h18v11H3zM8 20h8M12 16v4M6 11h2.5l1.5-3 2 6 1.5-4 1 1H18',
  vent: 'M12 3v8M12 11c-1.5 0-3-2.5-5.5-2.5C4.5 8.5 3 11 3 14.5S4.5 20 6.5 20 10 18 10 15v-2.5M12 11c1.5 0 3-2.5 5.5-2.5 2 0 3.5 2.5 3.5 6S19.5 20 17.5 20 14 18 14 15v-2.5',
  pump: 'M9 3h6M10.5 3v3M13.5 3v3M7 6h10v11l-2 4H9l-2-4zM10 11h4M12 9v4',
};
function icon(name) {
  const s = document.createElementNS(svgNS, 'svg');
  s.setAttribute('viewBox', '0 0 24 24');
  s.setAttribute('aria-hidden', 'true');
  s.setAttribute('class', 'ico');
  const p = document.createElementNS(svgNS, 'path');
  p.setAttribute('d', ICONS[name]);
  s.append(p);
  return s;
}

function deviceChips(b) {
  const out = [];
  const l = b.links ?? {};
  if (l.monitor?.seen) out.push(el('span', { class: `dev ${l.monitor.online ? '' : 'off'}`, title: `${l.monitor.deviceId} · ${l.monitor.protocol}${l.monitor.online ? '' : ' · offline'}` }, icon('monitor'), 'Monitor'));
  if (l.ventilator) out.push(el('span', { class: `dev ${l.ventilator.online ? '' : 'off'}`, title: `${l.ventilator.deviceId} · ${l.ventilator.protocol}` },
    icon('vent'), b.vent ? `${b.vent.mode}  PEEP ${fmt(b.vent.peep)}  FiO₂ ${fmt(b.vent.fiO2)}%` : 'Ventilator'));
  if (l.pumps) {
    const pumps = b.pumps ?? [];
    out.push(el('span', { class: `dev ${l.pumps.online ? '' : 'off'}`, title: `${l.pumps.deviceId} · ${l.pumps.protocol}` },
      icon('pump'), pumps.length ? pumps.map((p) => `${p.drug.split(' ')[0]} ${fmt(p.rate, 1)}`).join('   ') : 'Pumps'));
  }
  return out;
}

function sparkline(svg, values) {
  const Y = (v) => 21 - (Math.min(v, 14) / 14) * 20;
  for (const [cls, v] of [['band5', 5], ['band7', 7]]) {
    const ln = svg.querySelector(`.${cls}`);
    ln.setAttribute('y1', Y(v));
    ln.setAttribute('y2', Y(v));
  }
  const vals = values ?? [];
  const n = Math.max(1, vals.length - 1);
  svg.querySelector('polyline').setAttribute('points', vals
    .map((v, i) => (v == null ? null : `${((i / n) * 72).toFixed(1)},${Y(v).toFixed(1)}`))
    .filter(Boolean).join(' '));
}

function fillTile(t, b) {
  const tile = t.tile;
  const q = (s) => tile.querySelector(s);
  q('.bed').textContent = b.bed;
  if (b.patient) {
    const age = ageFromDob(b.patient.birthDate);
    q('.name').textContent = b.patient.name;
    q('.meta').textContent = [b.patient.sex, age != null ? `${age}y` : null].filter(Boolean).join(' ');
  } else {
    q('.name').textContent = 'Awaiting admission';
    q('.meta').textContent = '';
  }
  tile.classList.toggle('empty', !b.patient);
  const flags = [b.o2 ? 'O₂' : null, b.acvpu === 'CVPU' ? 'CVPU' : null].filter(Boolean);
  q('.who').querySelectorAll('.flag').forEach((f) => f.remove());
  flags.forEach((f) => q('.who').append(el('span', { class: 'flag', text: f })));

  const risk = b.news2?.risk ?? 'none';
  const n = q('.news');
  n.className = `news r-${risk}`;
  n.querySelector('b').textContent = b.news2 ? String(b.news2.total) : '–';
  const d = b.news2?.delta ?? 0;
  const traj = n.querySelector('.traj');
  traj.textContent = d >= 2 ? '▲' : d <= -2 ? '▼' : '';
  traj.className = `traj ${d >= 2 ? 'up' : d <= -2 ? 'down' : ''}`;
  q('.score').title = `NEWS2 over the last 6 minutes${d ? ` (${d > 0 ? '+' : ''}${d})` : ''}`;
  sparkline(q('.spark'), b.news2?.spark);

  q('.v-hr').textContent = fmt(b.hr);
  q('.v-spo2').textContent = fmt(b.spo2);
  q('.v-bp').textContent = `${fmt(b.sys)}/${fmt(b.dia)}`;
  q('.v-map').textContent = b.map != null ? `(${fmt(b.map)})` : '';
  q('.v-rr').textContent = fmt(b.rr);
  q('.v-temp').textContent = fmt(b.temp, 1);
  q('.devices').replaceChildren(...deviceChips(b));
  const rh = b.rhythm;
  const rEl = q('.rhythm');
  rEl.textContent = !rh || rh.learning ? '' : `${rh.label}${rh.pvcPerMinute >= 1 && !rh.vtRun ? `  ·  PVC ${fmt(rh.pvcPerMinute)}/min` : ''}`;
  rEl.className = `rhythm ${rh?.asystole || rh?.vtRun ? 'hi' : rh?.atrialFibrillation ? 'med' : rh?.pvcPerMinute > 10 ? 'low' : ''}`;
  t.risk = risk;
  t.b = b;
  tile.setAttribute('aria-label', `${b.bed}, ${b.patient?.name ?? 'no patient'}, NEWS2 ${b.news2?.total ?? 'unknown'}`);
  applyEmphasis(t, b.bed);
}

function applyEmphasis(t, bed) {
  const tile = t.tile;
  const mine = state.alarms.filter((x) => x.bed === bed);
  const a = mine[0]; // the list arrives ordered by priority
  const alert = !!a || t.risk === 'Medium' || t.risk === 'High';
  tile.classList.toggle('calm', !alert);
  tile.classList.remove('al-High', 'al-Medium', 'al-Low');
  t.ecg.setEmphasis(alert);
  t.pleth.setEmphasis(alert);
  const line = tile.querySelector('.alarm-line');
  const w = t.b?.forecast?.warning;
  if (!a && w) {
    line.className = 'alarm-line forecast';
    line.querySelector('.sym').textContent = /above/.test(w.text) ? '↗' : '↘';
    line.querySelector('.txt').textContent = w.text.replace(' at the current rate', '');
    line.querySelector('.more').textContent = 'trend';
    return;
  }
  if (!a) { line.className = 'alarm-line idle'; return; }
  tile.classList.add(`al-${a.priority}`);
  line.className = `alarm-line prio-${a.priority}${a.acknowledgedAt ? ' acked' : ''}`;
  line.querySelector('.sym').textContent = SYM[a.priority];
  line.querySelector('.txt').textContent = `${a.text}${a.value ? `  ${a.value}` : ''}`;
  line.querySelector('.more').textContent = mine.length > 1 ? `+${mine.length - 1}` : '';
}

function renderStation({ view, cleanup }) {
  const grid = el('section', { class: 'station', 'aria-label': 'Beds' });
  view.append(grid);
  const tiles = new Map();
  const tpl = $('#tpl-tile');

  const ensure = (b) => {
    if (tiles.has(b.bed)) return tiles.get(b.bed);
    const tile = tpl.content.firstElementChild.cloneNode(true);
    const open = () => (location.hash = `#/bed/${b.bed}`);
    tile.addEventListener('click', open);
    tile.addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); open(); } });
    const after = [...tiles.keys()].sort().find((k) => k > b.bed);
    grid.insertBefore(tile, after ? tiles.get(after).tile : null);
    const ecg = register(new Sweep(tile.querySelector('.w-ecg'), { color: '#4be39a', min: -500, max: 1300, seconds: 5, lineWidth: 1.4 }));
    const pleth = register(new Sweep(tile.querySelector('.w-pleth'), { color: '#45c8f2', auto: true, seconds: 5, lineWidth: 1.4 }));
    cleanup(onWave(b.bed, (ch, rate, s) => (ch === 1 ? ecg : ch === 2 ? pleth : null)?.push(s, rate)));
    const t = { tile, ecg, pleth, risk: 'none' };
    tiles.set(b.bed, t);
    return t;
  };

  const update = (b) => fillTile(ensure(b), b);
  [...state.beds.values()].sort((x, y) => x.bed.localeCompare(y.bed)).forEach(update);
  cleanup(on('bed', update));
  cleanup(on('pumps', update));
  cleanup(on('alarms', () => tiles.forEach((t, bed) => applyEmphasis(t, bed))));
  requestAnimationFrame(() => tiles.forEach((t) => { t.ecg.resize(); t.pleth.resize(); }));
}

// ---------- bed view ----------
function renderBed({ view, cleanup }, bedName) {
  const b0 = state.beds.get(bedName);
  if (!b0) { view.append(el('p', { class: 'empty-note', text: `No bed called ${bedName}. ` }, el('a', { href: '#/station', text: 'Back to the central station' }))); return; }

  const head = el('div', { class: 'bed-head' });
  const monitor = el('section', { class: 'panel monitor', 'aria-label': 'Live monitor' });
  const traces = el('div');
  const big = el('div', { class: 'bignums' });
  monitor.append(traces, big);

  const mkTrace = (label, color, opts) => {
    const wrap = el('div', { class: 'trace' }, el('canvas'), el('span', { class: 'lbl', style: `color:${color}`, text: label }));
    traces.append(wrap);
    return register(new Sweep(wrap.querySelector('canvas'), { color, seconds: 8, ...opts }));
  };
  const ecg = mkTrace('II', '#3ddc84', { min: -500, max: 1300, lineWidth: 1.8 });
  const pleth = mkTrace('Pleth', '#38c6f4', { auto: true });
  const resp = mkTrace('Resp', '#f2d04b', { auto: true });
  cleanup(onWave(bedName, (ch, rate, s) => (ch === 1 ? ecg : ch === 2 ? pleth : resp).push(s, rate)));

  const ventPanel = el('section', { class: 'panel vent' });
  const pumpsPanel = el('section', { class: 'panel' });
  const trendPanel = el('section', { class: 'panel trend' });
  const hl7Panel = el('section', { class: 'panel' });
  const newsPanel = el('section', { class: 'panel' });
  const trajectory = forecastPanel();
  cleanup(trajectory.dispose);
  const rhythm = rhythmPanel(bedName);
  cleanup(rhythm.dispose);
  const alarmPanel = el('section', { class: 'panel' });
  const linkPanel = el('section', { class: 'panel' });

  const limits = limitsPanel(bedName);
  const flowsheet = flowsheetPanel(bedName);
  const strips = stripsPanel(bedName);
  [limits, flowsheet, strips].forEach((p) => cleanup(p.dispose));
  view.append(el('div', { class: 'bedview' },
    head,
    el('div', { class: 'stack' }, monitor, ventPanel, flowsheet.node, trendPanel, hl7Panel),
    el('div', { class: 'stack' }, newsPanel, trajectory.node, rhythm.node, alarmPanel, limits.node, pumpsPanel, strips.node, linkPanel)));

  // ventilator
  let paw, flow, loop, ventKv;
  const buildVent = () => {
    const tr = el('div', { class: 'traces' });
    const t1 = el('div', { class: 'trace' }, el('canvas'), el('span', { class: 'lbl', style: 'color:var(--paw)', text: 'Paw cmH₂O' }));
    const t2 = el('div', { class: 'trace' }, el('canvas'), el('span', { class: 'lbl', style: 'color:var(--flow)', text: 'Flow L/min' }));
    tr.append(t1, t2);
    ventKv = el('dl', { class: 'kv' });
    const loopCanvas = el('canvas', { 'aria-label': 'Pressure–volume loop' });
    ventPanel.replaceChildren(el('h2', {}, 'Ventilator', el('span', { class: 'meta', id: 'vent-meta' })), tr,
      el('div', { class: 'loop' }, loopCanvas, el('small', { text: 'Pressure–volume loop. It flattens and shifts right as compliance falls.' })), ventKv);
    paw = register(new Sweep(t1.querySelector('canvas'), { color: '#f59f4b', min: -2, max: 40, seconds: 8 }));
    flow = register(new Sweep(t2.querySelector('canvas'), { color: '#b48cff', min: -60, max: 45, seconds: 8 }));
    requestAnimationFrame(() => { loop = new PvLoop(loopCanvas); });
  };
  cleanup(onVwave(bedName, (rate, p, f) => { paw?.push(p, rate); flow?.push(f, rate); loop?.push(p, f, rate); }));

  const recordStrip = async () => {
    const r = await fetch(`api/beds/${encodeURIComponent(bedName)}/strip`, { method: 'POST', headers: { 'X-User': 'ICU nurse (demo)' } });
    if (r.status === 401 || r.status === 403) return;
    if (!r.ok) { toast('No waveform buffered yet for this bed.'); return; }
    openStrip(await r.json());
  };

  const kv = (label, value, unit, cls) => el('div', { class: cls }, el('dt', { text: label }), el('dd', {}, value, unit ? el('small', { text: unit }) : ''));

  const paint = (b) => {
    // header
    const p = b.patient;
    const age = ageFromDob(p?.birthDate);
    head.replaceChildren(
      el('a', { class: 'back', href: '#/station', text: 'Central station' }),
      el('h1', { text: b.bed }),
      p ? el('div', { class: 'patient' }, el('b', { text: p.name }),
        el('span', { text: `${p.mrn} · ${p.sex ?? ''}${age != null ? ` · ${age} years` : ''} · visit ${p.visit ?? '—'} · admitted ${time(p.admittedAt)}` }))
        : el('div', { class: 'patient' }, el('b', { text: 'Awaiting admission' }), el('span', { text: `Device data is not sent to the EMR until the HIS admits a patient (${b.unassociated} cycles held back).` })),
      el('div', { class: 'head-acts' },
        el('button', { class: 'btn', type: 'button', onclick: recordStrip, text: 'Record strip' }),
        p ? el('a', { class: 'btn', href: `#/handover/${encodeURIComponent(b.bed)}`, text: 'Handover report' }) : null),
    );
    big.replaceChildren(
      el('div', { style: 'color:var(--ecg)' }, el('span', { text: 'HR bpm' }), el('b', { text: fmt(b.hr) })),
      el('div', { style: 'color:var(--spo2)' }, el('span', { text: 'SpO₂ %' }), el('b', { text: fmt(b.spo2) })),
      el('div', { class: 'bp', style: 'color:var(--bp)' }, el('span', { text: 'NIBP mmHg' }), el('b', {}, `${fmt(b.sys)}/${fmt(b.dia)} `, el('i', { text: `(${fmt(b.map)})` }))),
      el('div', { style: 'color:var(--resp)' }, el('span', { text: 'RR rpm' }), el('b', { text: fmt(b.rr) })),
      el('div', { style: 'color:var(--temp)' }, el('span', { text: 'Temp °C' }), el('b', { text: fmt(b.temp, 1) })),
    );

    // ventilator
    if (b.vent || b.links?.ventilator) {
      ventPanel.hidden = false;
      if (!ventKv) buildVent();
      const v = b.vent;
      if (v) {
        ventKv.replaceChildren(
          kv('Ppeak', fmt(v.peakPressure, 0), 'cmH₂O'), kv('Pplat', fmt(v.plateauPressure, 0), 'cmH₂O'),
          kv('VTe', fmt(v.exhaledVt), 'mL'), kv('MVe', fmt(v.minuteVolume, 1), 'L/min'),
          kv('Cstat', fmt(v.compliance, 0), 'mL/cmH₂O'),
          kv('Mode', v.mode, '', 'set'), kv('RR set', fmt(v.rrSet), '/min', 'set'), kv('VT set', fmt(v.vtSet), 'mL', 'set'),
          kv('PEEP', fmt(v.peep), 'cmH₂O', 'set'), kv('FiO₂', fmt(v.fiO2), '%', 'set'),
        );
        const meta = ventPanel.querySelector('#vent-meta');
        if (meta) meta.textContent = `${b.links?.ventilator?.deviceId ?? ''} · VNT over UDP${v.disconnected ? ' · CIRCUIT DISCONNECTED' : ''}`;
      }
    } else ventPanel.hidden = true;

    trajectory.update(b);
    // NEWS2
    if (b.news2) {
      newsPanel.replaceChildren(el('h2', { text: 'NEWS2' }),
        el('div', { class: 'news-total' }, el('b', { text: String(b.news2.total) }), el('span', { text: b.news2.response })),
        el('table', { class: 'news-table' }, el('tbody', {}, Object.entries(b.news2.components).map(([k, v]) =>
          el('tr', {}, el('td', { text: k }), el('td', { class: `s${v}`, text: String(v) }))))));
    } else newsPanel.replaceChildren(el('h2', { text: 'NEWS2' }), el('p', { class: 'empty-note', text: 'Waiting for a complete set of vital signs.' }));

    // links
    const row = (name, l) => l && el('tr', {}, el('td', {}, el('b', { text: name }), el('br'), el('small', { text: `${l.deviceId ?? ''} · ${l.protocol}` })),
      el('td', { class: `n ${l.online ? '' : 'bad'}`, text: l.online ? 'online' : 'offline' }),
      el('td', { class: 'n', text: String(l.frames) }), el('td', { class: `n ${l.errors ? 'bad' : ''}`, text: String(l.errors) }),
      el('td', { class: `n ${l.lost ? 'bad' : ''}`, text: String(l.lost) }), el('td', { class: 'n', text: String(l.discarded) }));
    linkPanel.replaceChildren(el('h2', {}, 'Device links', el('span', { class: 'meta', text: 'checksum errors are dropped and recovered' })),
      el('table', { class: 'linkstats' },
        el('thead', {}, el('tr', {}, ['Device', 'State', 'Frames', 'Errors', 'Lost', 'Skipped bytes'].map((h) => el('th', { text: h })))),
        el('tbody', {}, row('Monitor', b.links?.monitor), row('Ventilator', b.links?.ventilator), row('Pump rack', b.links?.pumps))));
  };

  const paintPumps = (b) => {
    const pumps = b.pumps ?? [];
    pumpsPanel.hidden = !b.links?.pumps;
    pumpsPanel.replaceChildren(el('h2', {}, 'Infusions', el('span', { class: 'meta', text: `${b.links?.pumps?.deviceId ?? ''} · polled over serial` })),
      pumps.length === 0 ? el('p', { class: 'empty-note', text: 'No pumps answered the last bus scan.' }) :
        el('div', { class: 'pumps' }, pumps.map((p) => {
          const total = p.vtbi + p.volumeInfused;
          return el('div', { class: 'pump' },
            el('span', { class: 'ch', text: String(p.channel) }),
            el('span', { class: 'drug', text: p.drug }),
            el('span', { class: 'rate' }, fmt(p.rate, 1), el('small', { text: ' mL/h' })),
            el('span', { class: 'dose', text: p.doseUnit === 'mL/h' ? `VTBI ${fmt(p.vtbi)} mL` : `${p.dose} ${p.doseUnit} · ${p.concentration} ${p.concUnit} · VTBI ${fmt(p.vtbi, 1)} mL` }),
            el('span', { class: `state ${p.state}`, text: `${p.state.toLowerCase()} · ${p.battery}%` }),
            el('span', { class: 'bar' }, el('i', { style: `width:${total > 0 ? (100 * p.vtbi) / total : 0}%` })));
        })));
  };

  const paintAlarms = () => {
    const mine = state.alarms.filter((a) => a.bed === bedName);
    alarmPanel.replaceChildren(el('h2', { text: 'Active alarms' }),
      mine.length === 0 ? el('p', { class: 'empty-note', text: 'No active alarms for this bed.' }) :
        el('table', { class: 'alarm-table compact' }, el('tbody', {}, mine.map((x) => alarmRow(x, false)))));
  };

  // trends
  const trendCanvas = el('canvas', { 'aria-label': 'Trend chart' });
  const series = [
    { key: 'hr', color: cssv('--ecg'), label: 'HR' }, { key: 'spO2', color: cssv('--spo2'), label: 'SpO₂' },
    { key: 'map', color: cssv('--bp'), label: 'MAP' }, { key: 'rr', color: cssv('--resp'), label: 'RR' },
  ];
  trendPanel.append(el('h2', {}, 'Trends', el('span', { class: 'meta', text: 'last hour, 5-second resolution · bands mark alarm episodes · also at /fhir/Observation?code=…' })), trendCanvas,
    el('div', { class: 'legend' }, series.map((s) => el('span', { style: `--c:${s.color}`, text: s.label }))));
  const loadTrend = async () => {
    const [pts, hist] = await Promise.all([
      getJson(`api/beds/${encodeURIComponent(bedName)}/trends`).catch(() => []),
      getJson('api/alarms/history').catch(() => []),
    ]);
    const events = hist.filter((x) => x.bed === bedName).map((x) => ({ from: Date.parse(x.raisedAt), to: x.clearedAt ? Date.parse(x.clearedAt) : null, priority: x.priority }));
    drawTrend(trendCanvas, pts, series, events);
    trajectory.setTrend(pts);
  };
  loadTrend();
  const ti = setInterval(loadTrend, 5000);
  cleanup(() => clearInterval(ti));

  // HL7 for this bed
  const viewer = hl7Viewer({ filterBed: bedName, title: 'HL7 for this bed', max: 40 });
  hl7Panel.append(viewer.node);
  cleanup(viewer.dispose);

  paint(b0); paintPumps(b0); paintAlarms();
  cleanup(on('bed', (b) => { if (b.bed === bedName) paint(b); }));
  cleanup(on('pumps', (b) => { if (b.bed === bedName) paintPumps(b); }));
  cleanup(on('alarms', paintAlarms));
  requestAnimationFrame(() => [ecg, pleth, resp].forEach((s) => s.resize()));
}

const cssv = (n) => getComputedStyle(document.documentElement).getPropertyValue(n).trim();

// ---------- alarms view ----------
function alarmRow(a, showBed = true) {
  return el('tr', { class: a.active === false ? 'cleared' : '' },
    el('td', { class: `prio ${a.priority}`, title: `${a.priority} priority` }, el('i')),
    showBed ? el('td', { style: 'white-space:nowrap' }, el('a', { href: `#/bed/${a.bed}`, text: a.bed })) : null,
    el('td', {}, el('b', { text: a.text }), a.value ? ` ${a.value}` : '', el('div', { class: 'kind', text: `${a.kind} · ${a.source}` })),
    el('td', { class: 't', text: a.active === false ? `${time(a.raisedAt)}–${time(a.clearedAt)}` : `${ago(a.raisedAt)} ago` }),
    el('td', { class: 'strip-cell' }, a.kind === 'Physiological' && a.code !== 'NEWS2_HIGH' && Date.now() - new Date(a.raisedAt) > 6000
      ? el('button', { class: 'btn small ghost', type: 'button', title: 'ECG strip around this alarm', onclick: (e) => { e.stopPropagation(); openStrip(a.id, { byAlarm: true }); }, text: 'Strip' }) : ''),
    el('td', {}, a.active === false ? '' : a.acknowledgedAt ? el('span', { class: 'kind', text: 'acknowledged' }) :
      el('button', { class: 'btn small', type: 'button', onclick: (e) => { e.stopPropagation(); acknowledge(a.id); }, text: 'Acknowledge' })));
}

function renderAlarms({ view, cleanup }) {
  const active = el('section', { class: 'panel' });
  const history = el('section', { class: 'panel' });
  const strips = stripsPanel(null);
  cleanup(strips.dispose);
  view.append(el('div', { class: 'two-col' }, el('div', { class: 'stack' }, active, strips.node), history));
  const paintActive = () => active.replaceChildren(
    el('h2', {}, 'Active alarms', el('span', { class: 'meta', text: 'ordered by priority · each raise and clear is also sent as HL7 ORU^R40' })),
    state.alarms.length === 0 ? el('p', { class: 'empty-note', text: 'No active alarms. Deteriorating patients and device events will appear here.' }) :
      el('table', { class: 'alarm-table' },
        el('thead', {}, el('tr', {}, ['', 'Bed', 'Alarm', 'Since', '', ''].map((h) => el('th', { text: h })))),
        el('tbody', {}, state.alarms.map((x) => alarmRow(x)))));
  const paintHistory = async () => {
    const h = await getJson('api/alarms/history').catch(() => []);
    history.replaceChildren(el('h2', { text: 'Alarm history' }),
      h.length === 0 ? el('p', { class: 'empty-note', text: 'Nothing yet.' }) :
        el('table', { class: 'alarm-table' }, el('tbody', {}, h.slice(0, 80).map((x) => alarmRow(x)))));
  };
  paintActive(); paintHistory();
  cleanup(on('alarms', () => { paintActive(); paintHistory(); }));
  const t = setInterval(paintActive, 5000); // keep the "since" column fresh
  cleanup(() => clearInterval(t));
}

// ---------- start ----------
(async () => {
  try {
    await hub.start();
    setConn('ok', 'live');
  } catch {
    setConn('bad', 'offline');
  }
  await Promise.all([bootstrap().catch(() => {}), loadMe()]);
  route();
  setTimeout(offerTour, 1500);
})();

export { hl7Pre };
