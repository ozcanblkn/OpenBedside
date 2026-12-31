// Ward map: the unit as an isometric floor plan, drawn in SVG from live data.
// Rooms tint with NEWS2 risk, the dome light above each door mirrors the highest active alarm (like the
// nurse-call lights in a real corridor), and the equipment in each room is the equipment actually online.

import { el } from './dom.js';

const NS = 'http://www.w3.org/2000/svg';
const S = 30;                          // pixels per floor unit
const C30 = Math.cos(Math.PI / 6), S30 = 0.5;
const iso = (x, y, z = 0) => [(x - y) * C30 * S, (x + y) * S30 * S - z * S];
const pts = (...p) => p.map(([x, y, z]) => iso(x, y, z).map((n) => n.toFixed(1)).join(',')).join(' ');
const svg = (tag, attrs = {}, ...kids) => {
  const n = document.createElementNS(NS, tag);
  for (const [k, v] of Object.entries(attrs)) if (v != null) n.setAttribute(k, v);
  kids.flat().forEach((k) => k != null && n.append(k));
  return n;
};

/** An axis-aligned box as three visible faces (top, left = x-facing, right = y-facing). */
function box(x, y, z, w, d, h, cls) {
  return svg('g', { class: cls },
    svg('polygon', { class: 'f-r', points: pts([x + w, y, z], [x + w, y + d, z], [x + w, y + d, z + h], [x + w, y, z + h]) }),
    svg('polygon', { class: 'f-l', points: pts([x, y + d, z], [x + w, y + d, z], [x + w, y + d, z + h], [x, y + d, z + h]) }),
    svg('polygon', { class: 'f-t', points: pts([x, y, z + h], [x + w, y, z + h], [x + w, y + d, z + h], [x, y + d, z + h]) }));
}

const ROOM = 6, GAP = 0.4, CORRIDOR = 4.4;

export function renderMap({ view, cleanup }, { state, on, forecastOf }) {
  const beds = [...state.beds.values()].sort((a, b) => a.bed.localeCompare(b.bed));
  const perRow = Math.max(1, Math.ceil(beds.length / 2));
  const layout = beds.map((b, i) => {
    const north = i < perRow;
    const col = north ? i : i - perRow;
    return { b, north, x: col * (ROOM + GAP), y: north ? 0 : ROOM + CORRIDOR };
  });
  const width = perRow * (ROOM + GAP) - GAP;

  const root = svg('svg', { class: 'ward-map', role: 'img', 'aria-label': 'Isometric floor plan of the unit' });
  const floorLayer = svg('g'), objLayer = svg('g'), labelLayer = svg('g', { class: 'labels' });
  root.append(floorLayer, objLayer, labelLayer);

  // corridor with a centre line, and the nurses' station in the middle of it
  const cy0 = ROOM, cy1 = ROOM + CORRIDOR;
  floorLayer.append(svg('polygon', { class: 'corridor', points: pts([-0.6, cy0, 0], [width + 0.6, cy0, 0], [width + 0.6, cy1, 0], [-0.6, cy1, 0]) }));
  floorLayer.append(svg('polyline', { class: 'corridor-line', points: pts([-0.4, (cy0 + cy1) / 2, 0], [width + 0.4, (cy0 + cy1) / 2, 0]) }));
  const sx = width / 2 - 2.2, sy = cy0 + 1.1;
  const station = svg('g', { class: 'nurse-station' },
    box(sx, sy, 0, 4.4, 0.7, 0.85, 'desk'),
    box(sx, sy + 0.7, 0, 0.7, 1.2, 0.85, 'desk'),
    box(sx + 3.7, sy + 0.7, 0, 0.7, 1.2, 0.85, 'desk'),
    [0.5, 1.7, 2.9].map((dx) => box(sx + dx, sy + 0.15, 0.85, 0.9, 0.12, 0.55, 'screen-box')));
  const [lx, ly] = iso(width / 2, cy1 - 0.4, 0);

  const rooms = new Map();
  for (const r of layout) {
    const { x, y, north, b } = r;
    const g = svg('g', { class: 'room', tabindex: '0', role: 'link', 'aria-label': b.bed });
    const open = () => (location.hash = `#/bed/${encodeURIComponent(b.bed)}`);
    g.addEventListener('click', open);
    g.addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); open(); } });

    const floor = svg('polygon', { class: 'floor', points: pts([x, y, 0], [x + ROOM, y, 0], [x + ROOM, y + ROOM, 0], [x, y + ROOM, 0]) });
    // far walls: solid on the outside, glass toward the corridor
    const wallH = 1.25;
    const wallX = svg('polygon', { class: 'wall', points: pts([x, y, 0], [x, y + ROOM, 0], [x, y + ROOM, wallH], [x, y, wallH]) });
    const wallY = svg('polygon', { class: north ? 'wall' : 'wall glass', points: pts([x, y, 0], [x + ROOM, y, 0], [x + ROOM, y, wallH], [x, y, wallH]) });
    // bed along y, head toward the far wall
    const bx = x + ROOM / 2 - 0.65, by = y + 1.4;
    const bed = box(bx, by, 0, 1.3, 2.6, 0.55, 'bed');
    const pillow = box(bx + 0.2, by + 0.12, 0.55, 0.9, 0.45, 0.12, 'pillow');
    const patient = svg('g', { class: 'patient' },
      box(bx + 0.18, by + 0.7, 0.55, 0.94, 1.7, 0.2, 'blanket'),
      svg('ellipse', { class: 'head', cx: iso(bx + 0.65, by + 0.34, 0.8)[0], cy: iso(bx + 0.65, by + 0.34, 0.8)[1], rx: 7, ry: 6 }));
    const ring = svg('ellipse', { class: 'ring', cx: iso(bx + 0.65, by + 1.3, 0)[0], cy: iso(bx + 0.65, by + 1.3, 0)[1], rx: 2.1 * S * 1.2247 / 1.7, ry: 2.1 * S * 0.7071 / 1.7 });
    const monitor = svg('g', { class: 'dev-monitor' }, box(bx - 0.75, by + 0.1, 0, 0.35, 0.35, 1.0, 'pole'), box(bx - 0.85, by - 0.05, 1.0, 0.55, 0.65, 0.5, 'mon'));
    const vent = svg('g', { class: 'dev-vent' }, box(bx + 1.6, by + 0.15, 0, 0.75, 0.7, 1.05, 'vent'));
    const pumps = svg('g', { class: 'dev-pumps' }, box(bx + 1.65, by + 1.35, 0, 0.18, 0.18, 1.4, 'pole'), [0, 1, 2].map((k) => box(bx + 1.5, by + 1.25, 0.85 + k * 0.28, 0.5, 0.4, 0.22, 'pump')));
    // dome light over the door, on the corridor side
    const [dx, dy] = iso(x + ROOM / 2, north ? y + ROOM : y, 1.9);
    const dome = svg('g', { class: 'dome' }, svg('circle', { class: 'dome-glow', cx: dx, cy: dy, r: 16 }), svg('circle', { class: 'dome-lamp', cx: dx, cy: dy, r: 5.5 }));

    floorLayer.append(floor);
    g.append(wallX, wallY, ring, bed, pillow, patient, monitor, vent, pumps, dome);
    r.depth = x + y;
    r.g = g;

    // label card floating above the room
    const [tx, ty] = iso(x + ROOM / 2 + 0.6, y + 1.2, 2.9);
    const label = svg('g', { class: 'room-label', transform: `translate(${tx.toFixed(1)},${ty.toFixed(1)})` });
    const bg = svg('rect', { class: 'lbl-bg', x: -72, y: -30, width: 144, height: 72, rx: 7 });
    const tBed = svg('text', { class: 'lbl-bed', x: -62, y: -9 }, b.bed);
    const tName = svg('text', { class: 'lbl-name', x: -62, y: 12 });
    const chip = svg('rect', { class: 'lbl-chip', x: 26, y: -24, width: 38, height: 22, rx: 5 });
    const tNews = svg('text', { class: 'lbl-news', x: 45, y: -8, 'text-anchor': 'middle' });
    const tHr = svg('text', { class: 'lbl-hr', x: 64, y: 34, 'text-anchor': 'end' });
    const tSp = svg('text', { class: 'lbl-sp', x: 18, y: 34, 'text-anchor': 'end' });
    const stem = svg('line', { class: 'lbl-stem', x1: 0, y1: 42, x2: 0, y2: iso(x + ROOM / 2 + 0.6, y + 1.2, 1.3)[1] - ty });
    label.append(stem, bg, tBed, tName, chip, tNews, tSp, tHr);
    label.addEventListener('click', open);
    labelLayer.append(label);
    rooms.set(b.bed, { ...r, floor, patient, ring, vent, pumps, monitor, dome, label, tName, tNews, tHr, tSp });
  }
  // painter's order: far rooms first, the station between the rows
  [...layout].sort((a, b) => a.depth - b.depth).forEach((r) => objLayer.append(r.g));
  const firstSouth = [...objLayer.children].find((n) => layout.find((r) => r.g === n && !r.north));
  objLayer.insertBefore(station, firstSouth ?? null);
  floorLayer.append(svg('text', { class: 'station-label', x: lx, y: ly + 26, 'text-anchor': 'middle' }, 'Nurses’ station'));

  // fit the viewBox to the drawing
  const corners = [iso(-1, -1, 0), iso(width + 1, -1, 0), iso(-1, cy1 + ROOM + 1, 0), iso(width + 1, cy1 + ROOM + 1, 0), iso(0, 0, 3.4)];
  const xs = corners.map((c) => c[0]), ys = corners.map((c) => c[1]);
  const vb = [Math.min(...xs) - 40, Math.min(...ys) - 10, Math.max(...xs) - Math.min(...xs) + 80, Math.max(...ys) - Math.min(...ys) + 60];
  root.setAttribute('viewBox', vb.map((n) => n.toFixed(0)).join(' '));

  const watch = el('ol', { class: 'watch' });
  const side = el('aside', { class: 'panel map-side' },
    el('h2', { text: 'Watch list' }), el('p', { class: 'meta side-note', text: 'Highest risk first, with the 30-minute trend projection.' }),
    watch,
    el('div', { class: 'map-legend' },
      el('h3', { class: 'sub', text: 'Reading the map' }),
      el('p', {}, el('i', { class: 'lg-dome hi' }), 'Dome light over the door: highest active alarm, as in a real corridor.'),
      el('p', {}, el('i', { class: 'lg-floor' }), 'Floor tint: NEWS2 risk. A pulsing ring marks an active high-priority alarm.'),
      el('p', {}, el('i', { class: 'lg-dev' }), 'Equipment shown is what is online right now: monitor, ventilator, pump rack.')));
  view.append(el('div', { class: 'map-wrap' }, el('section', { class: 'panel map-panel' }, el('h2', {}, 'Ward map', el('span', { class: 'meta', text: 'live floor plan · click a room to open the bed' })), root), side));

  const PR = { High: 3, Medium: 2, Low: 1 };
  const paint = () => {
    for (const [bed, r] of rooms) {
      const b = state.beds.get(bed);
      if (!b) continue;
      const alarms = state.alarms.filter((a) => a.bed === bed);
      const top = alarms.sort((a, z) => PR[z.priority] - PR[a.priority])[0];
      const risk = b.news2?.risk ?? 'none';
      r.g.setAttribute('class', `room r-${risk} ${top ? `al-${top.priority}` : ''} ${b.patient ? '' : 'vacant'} ${top?.acknowledgedAt ? 'acked' : ''}`);
      r.g.setAttribute('aria-label', `${bed}, ${b.patient?.name ?? 'vacant'}, NEWS2 ${b.news2?.total ?? 'unknown'}${top ? `, alarm: ${top.text}` : ''}`);
      r.patient.style.display = b.patient ? '' : 'none';
      r.floor.setAttribute('class', `floor r-${b.patient ? risk : 'none'}`);
      r.vent.style.display = b.links?.ventilator?.online ? '' : 'none';
      r.pumps.style.display = b.pumps?.length ? '' : 'none';
      r.monitor.classList.toggle('on', !!b.links?.monitor?.online);
      r.label.setAttribute('class', `room-label r-${risk} ${top ? `al-${top.priority}` : ''}`);
      r.tName.textContent = b.patient ? trunc(b.patient.name, 16) : 'Vacant';
      r.tNews.textContent = b.news2 ? String(b.news2.total) : '–';
      r.tHr.textContent = b.patient && b.hr != null ? `♥ ${Math.round(b.hr)}` : '';
      r.tSp.textContent = b.patient && b.spo2 != null ? `${Math.round(b.spo2)} %` : '';
    }
    const list = [...state.beds.values()].filter((b) => b.patient)
      .map((b) => ({ b, f: forecastOf(b), al: state.alarms.filter((a) => a.bed === b.bed).length }))
      .sort((a, z) => (z.b.news2?.total ?? 0) - (a.b.news2?.total ?? 0) || z.al - a.al).slice(0, 6);
    watch.replaceChildren(...list.map(({ b, f, al }) => el('li', { class: `r-${b.news2?.risk ?? 'none'}`, onclick: () => (location.hash = `#/bed/${b.bed}`) },
      el('span', { class: 'w-news', text: b.news2 ? String(b.news2.total) : '–' }),
      el('span', { class: 'w-who' }, el('b', { text: `${b.bed} ${b.patient.name}` }),
        el('small', { text: f?.warning?.text ?? (al ? `${al} active alarm${al > 1 ? 's' : ''}` : 'Stable trend') })),
      f?.warning ? el('span', { class: 'w-eta', text: `${Math.max(1, Math.round(f.warning.minutes))}′` }) : null)));
  };
  paint();
  cleanup(on('bed', paint));
  cleanup(on('alarms', paint));
}

const trunc = (s, n) => (s.length > n ? `${s.slice(0, n - 1)}…` : s);
