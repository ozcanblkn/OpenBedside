// Guided tour: walks a first-time visitor through what is on screen and why it matters.
// Each step can change view, waits for its target to render, then spotlights it.
import { el } from './dom.js';

const STEPS = [
  { hash: '#/station', sel: '.census', title: 'One ward, live', text: 'Eight simulated ICU beds. Monitors, ventilators and infusion pumps talk to the gateway over three different device protocols: binary over TCP, ASCII over UDP and a polled serial bus. The hospital system admits the patients over HL7 ADT.' },
  { hash: '#/station', sel: '.tile:not(.calm)', fallback: '.tile', title: 'Calm until it matters', text: 'Stable beds stay quiet. A deteriorating bed lights up with a glowing trace, a priority rail, its NEWS2 and the trajectory over the last six minutes. Alarm priorities follow IEC 60601-1-8, and every alarm also goes out as HL7 ORU^R40.' },
  { hash: '#/station', sel: '.tile .rhythm', title: 'The gateway reads the ECG itself', text: 'QRS detection after Pan & Tompkins runs on the raw waveform, separately from the monitor’s own numbers. Beats are classified against the patient’s own template, so PVCs, V-tach runs, atrial fibrillation and asystole raise their own alarms.' },
  { hash: '#/map', sel: '.ward-map', title: 'The unit as a floor plan', text: 'A live isometric map. Rooms tint with risk, and the dome light over each door shows the highest alarm, the way nurse-call lights do in a real corridor. The watch list ranks patients by risk.' },
  { hash: '#/bed/ICU-02', sel: '.forecast', title: 'Where is this patient heading?', text: 'A robust trend over the last 15 minutes is projected forward as a fan, with the time to cross the alarm limit. It is a prompt to look early, not a prediction model, and it never looks further ahead than twice the data it has.' },
  { hash: '#/bed/ICU-02', sel: '.rhythm-panel', title: 'Rhythm at a glance', text: 'The Poincaré plot shows each RR interval against the next. Sinus rhythm forms a tight cluster, AF a scattered cloud, and PVCs fall off the diagonal.' },
  { hash: '#/bed/ICU-02', sel: '.flowsheet', title: 'From device data to the chart', text: 'Device data is condensed into chart columns, and isolated spikes are rejected as artefacts. Until a nurse validates a column it goes to the EMR as raw (OBX-11 = R). On validation the column is sent again as final (F), signed by the nurse in OBX-16.' },
  { hash: '#/bed/ICU-02', sel: '.limits', title: 'Alarm limits per patient', text: 'Adjusting limits per patient is one of the strongest measures against alarm fatigue. Only physicians may change them. Every change is checked on the server and written to the audit trail.' },
  { hash: '#/alarms', sel: '.strips', fallback: '.panel', title: 'Full disclosure', text: 'For every physiological alarm the gateway cuts the ECG and pleth from 10 s before to 5 s after the event. Open one to see it on ECG paper, with beats annotated N or V.' },
  { hash: '#/analytics', sel: '.heat-panel', title: 'Alarm fatigue, measured', text: 'The last hour of the whole unit: NEWS2 per bed per minute, alarm load per bed-hour, time to acknowledge, and how many alarms cleared by themselves within 10 seconds. These are the numbers an alarm committee needs.' },
  { hash: '#/handover', sel: '.ho-card', fallback: '.handover', title: 'Shift handover in one click', text: 'An SBAR report per patient, built from live data, ADT and the alarm log. It includes prompts such as “MAP below target on norepinephrine”. Printable.' },
  { hash: '#/interfaces', sel: '.outbound', title: 'Nothing gets lost', text: 'Outbound HL7 is store-and-forward: one persistent MLLP connection, delivery in order, retry with back-off, a dead-letter queue and a queue persisted to disk. Set the simulated EMR to “Down”, watch the queue grow, then bring it back.' },
  { hash: '#/lab', sel: '.lab', fallback: 'main', title: 'Protocol lab', text: 'Every byte on every link, decoded and coloured by field. The analyzer reverse-engineers an undocumented binary protocol from a raw capture: sync word, length field and checksum. Try “Load mystery-device capture”.' },
];

let active = null;

export function startTour(from = 0) {
  endTour();
  const shade = el('div', { class: 'tour-shade', 'aria-hidden': 'true' });
  const card = el('div', { class: 'tour-card', role: 'dialog', 'aria-modal': 'false', 'aria-live': 'polite' });
  document.body.append(shade, card);
  active = { shade, card, i: from };
  document.addEventListener('keydown', onKey);
  window.addEventListener('resize', place);
  show();
}

export function endTour() {
  if (!active) return;
  active.shade.remove(); active.card.remove();
  document.removeEventListener('keydown', onKey);
  window.removeEventListener('resize', place);
  active = null;
  try { localStorage.setItem('ob-tour-seen', '1'); } catch { /* private mode */ }
}

function onKey(e) {
  if (!active) return;
  if (e.key === 'Escape') endTour();
  else if (e.key === 'ArrowRight') go(1);
  else if (e.key === 'ArrowLeft') go(-1);
}

function go(d) {
  if (!active) return;
  const i = active.i + d;
  if (i < 0) return;
  if (i >= STEPS.length) { endTour(); return; }
  active.i = i;
  show();
}

async function show() {
  const s = STEPS[active.i];
  if (location.hash !== s.hash) location.hash = s.hash;
  let target = null;
  for (let tries = 0; tries < 40 && !target; tries++) { // views render asynchronously
    await new Promise((r) => setTimeout(r, 100));
    if (!active) return;
    target = document.querySelector(s.sel) ?? (tries > 15 && s.fallback ? document.querySelector(s.fallback) : null);
  }
  active.target = target;
  target?.scrollIntoView({ block: 'center', behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' });
  const n = active.i + 1;
  active.card.replaceChildren(
    el('div', { class: 'tour-step', text: `${n} of ${STEPS.length}` }),
    el('h3', { text: s.title }),
    el('p', { text: s.text }),
    el('div', { class: 'tour-acts' },
      el('button', { class: 'btn ghost small', type: 'button', onclick: endTour, text: 'End tour' }),
      el('span', { class: 'grow' }),
      active.i > 0 ? el('button', { class: 'btn small', type: 'button', onclick: () => go(-1), text: 'Back' }) : null,
      el('button', { class: 'btn small primary', type: 'button', onclick: () => go(1), text: n === STEPS.length ? 'Finish' : 'Next' })));
  setTimeout(place, 350);
  active.card.querySelector('.primary')?.focus({ preventScroll: true });
}

function place() {
  if (!active) return;
  const { shade, card, target } = active;
  const r = target?.getBoundingClientRect() ?? { left: innerWidth / 2, top: innerHeight / 2, width: 0, height: 0, bottom: innerHeight / 2 };
  const pad = 8;
  Object.assign(shade.style, { left: `${r.left - pad}px`, top: `${r.top - pad}px`, width: `${r.width + pad * 2}px`, height: `${r.height + pad * 2}px` });
  const cw = Math.min(380, innerWidth - 24);
  const below = r.bottom + 16 + 220 < innerHeight;
  const top = below ? r.bottom + 16 : Math.max(12, r.top - 16 - card.offsetHeight);
  const left = Math.min(innerWidth - cw - 12, Math.max(12, r.left));
  Object.assign(card.style, { width: `${cw}px`, left: `${left}px`, top: `${Math.min(top, innerHeight - card.offsetHeight - 12)}px` });
}

/** First visit: offer the tour once. */
export function offerTour() {
  try { if (localStorage.getItem('ob-tour-seen')) return; } catch { return; }
  const box = el('div', { class: 'tour-offer', role: 'dialog', 'aria-label': 'Welcome' },
    el('b', { text: 'New here?' }),
    el('p', { text: 'A two-minute tour of what this ICU integration platform does, from the device byte to the EMR.' }),
    el('div', { class: 'tour-acts' },
      el('button', { class: 'btn ghost small', type: 'button', onclick: () => { box.remove(); endTour(); }, text: 'Not now' }),
      el('button', { class: 'btn primary small', type: 'button', onclick: () => { box.remove(); startTour(); }, text: 'Take the tour' })));
  document.body.append(box);
}
