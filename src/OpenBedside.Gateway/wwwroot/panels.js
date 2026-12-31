import { el, fmt, time, getJson, hl7Pre } from './dom.js';
import { state, on, setTap } from './app.js';

// ---------- HL7 message list + viewer (used by bed view and interfaces view) ----------
export function hl7Viewer({ filterBed = null, title = 'HL7 messages', max = 120 } = {}) {
  let typeFilter = 'all';
  let selected = null;
  const list = el('ul', { class: 'msglist', role: 'listbox', 'aria-label': title });
  const detail = el('div');
  const filters = el('div', { class: 'seg-btn', role: 'group', 'aria-label': 'Filter by type' });
  const types = [['all', 'All'], ['ADT', 'ADT in'], ['ORU^R01', 'Observations'], ['ORU^R40', 'Alarms']];
  for (const [key, label] of types) {
    filters.append(el('button', { type: 'button', 'aria-pressed': String(key === typeFilter), onclick: (e) => {
      typeFilter = key;
      filters.querySelectorAll('button').forEach((b) => b.setAttribute('aria-pressed', String(b === e.currentTarget)));
      paint();
    }, text: label }));
  }

  const matches = (e) => (!filterBed || e.bed === filterBed) &&
    (typeFilter === 'all' || (typeFilter === 'ADT' ? e.type.startsWith('ADT') : e.type === typeFilter));

  const show = (e) => {
    selected = e.id;
    list.querySelectorAll('li').forEach((li) => li.setAttribute('aria-selected', String(li.dataset.id === String(e.id))));
    detail.replaceChildren(
      el('div', { class: 'viewer-actions' },
        el('b', { text: `${e.direction === 'In' ? 'Received' : 'Sent'} ${e.type} · ${e.controlId}` }),
        el('a', { class: 'btn small primary', href: e.hl7LensUrl, target: '_blank', rel: 'noopener', text: 'Open in hl7lens' }),
        el('button', { class: 'btn small', type: 'button', onclick: () => navigator.clipboard?.writeText(e.message.replace(/\r/g, '\n')), text: 'Copy' })),
      hl7Pre(e.message),
      e.ack ? el('div', {}, el('div', { class: 'viewer-actions' }, el('b', { text: `ACK ${e.ackCode ?? ''}` })), hl7Pre(e.ack)) : '',
    );
  };

  const item = (e) => el('li', { role: 'option', 'data-id': String(e.id), 'aria-selected': String(e.id === selected), tabindex: '0', onclick: () => show(e),
    onkeydown: (ev) => { if (ev.key === 'Enter') show(e); } },
    el('time', { text: time(e.at) }),
    el('span', { class: `dir ${e.direction}`, text: e.direction === 'In' ? '←' : '→', title: e.direction === 'In' ? 'received' : 'sent' }),
    el('span', { class: `type ${e.type.endsWith('R40') ? 'R40' : ''}`, text: e.type }),
    el('span', { class: 'bedref', text: e.bed ?? '' }),
    el('span', { class: 'bedref', text: e.controlId }),
    e.ackCode ? el('span', { class: `ack ${e.ackCode}`, text: e.ackCode }) : el('span'));

  function paint() {
    const rows = state.hl7.filter(matches).slice(0, max);
    list.replaceChildren(...(rows.length ? rows.map(item) : [el('li', { class: 'empty-note', text: 'No messages yet.' })]));
    if (!selected && rows[0]) show(rows[0]);
  }
  paint();
  let pending = false;
  const off = on('hl7', (e) => {
    if (!matches(e) || pending) return;
    pending = true; // batch DOM updates
    setTimeout(() => { pending = false; paint(); }, 400);
  });

  const node = el('div', {}, el('h2', {}, title, filters), list, detail);
  node.firstChild.style.flexWrap = 'wrap';
  return { node, dispose: off };
}

// ---------- interfaces ----------
export function renderInterfaces({ view, cleanup }) {
  const flowPanel = el('section', { class: 'panel' });
  const cards = el('div', { class: 'iface-grid' });
  const endpoints = el('section', { class: 'panel' });
  const msgs = hl7Viewer({ title: 'Message log', max: 150 });
  cleanup(msgs.dispose);

  view.append(flowPanel, cards, el('div', { class: 'two-col', style: 'margin-top:14px' }, el('section', { class: 'panel' }, msgs.node), endpoints));

  const NS = 'http://www.w3.org/2000/svg';
  const svg = (tag, attrs, text) => {
    const n = document.createElementNS(NS, tag);
    for (const [k, v] of Object.entries(attrs)) n.setAttribute(k, v);
    if (text != null) n.textContent = text;
    return n;
  };
  const W = 1100, H = 330;
  const flow = svg('svg', { viewBox: `0 0 ${W} ${H}`, class: 'flow', role: 'img', 'aria-label': 'Data flow from devices through the gateway to clinical systems' });
  const stats = {};
  const box = (x, y, w, h, title, sub, id, cls = 'box') => {
    flow.append(svg('rect', { x, y, width: w, height: h, rx: 6, class: cls }));
    flow.append(svg('text', { x: x + 12, y: y + 22, 'font-size': 15, 'font-weight': 600 }, title));
    flow.append(svg('text', { x: x + 12, y: y + 40, class: 'sub' }, sub));
    if (id) { stats[id] = svg('text', { x: x + w - 12, y: y + 22, 'text-anchor': 'end', class: 'stat', fill: '#8193a1' }, ''); flow.append(stats[id]); }
  };
  const wire = (x1, y1, x2, y2, color) => {
    const d = `M${x1},${y1} C${(x1 + x2) / 2},${y1} ${(x1 + x2) / 2},${y2} ${x2},${y2}`;
    flow.append(svg('path', { d, class: 'wire' }));
    flow.append(svg('path', { d, class: 'pulse', stroke: color }));
  };
  const L = 20, BW = 250, BH = 56;
  const inputs = [
    ['Patient monitors', 'BSP · binary/TCP · tcp/5600', 'mon', '#3ddc84'],
    ['Ventilators', 'VNT · NMEA-style/UDP · udp/5601', 'vent', '#f59f4b'],
    ['Infusion pumps', 'IPX · serial RS-485 via device server', 'pump', '#38c6f4'],
    ['Hospital information system', 'HL7 ADT over MLLP · tcp/2575', 'adt', '#b48cff'],
  ];
  const gx = 430, gy = 40, gw = 240, gh = 250;
  inputs.forEach(([t, s, id, c], i) => {
    const y = 16 + i * 78;
    box(L, y, BW, BH, t, s, id);
    wire(L + BW, y + BH / 2, gx, gy + 50 + i * 48, c);
  });
  box(gx, gy, gw, gh, 'OpenBedside gateway', 'framing · CRC · resync · polling', null, 'gw');
  [['NEWS2 scoring', 92], ['Alarm engine · IEC 60601-1-8', 120], ['ADT patient association', 148], ['ORU^R01 · ORU^R40 builder', 176], ['5 s trend store', 204], ['Wire tap for the protocol lab', 232]]
    .forEach(([t, y]) => flow.append(svg('text', { x: gx + 16, y: gy + y, class: 'sub' }, `· ${t}`)));
  const outputs = [
    ['Central station', 'SignalR · waveforms + vitals', 'ui', '#3ddc84'],
    ['EMR / interface engine', 'ORU^R01 + ORU^R40 over MLLP', 'mllp', '#b48cff'],
    ['FHIR R4 API', 'Patient · Device · Observation', 'fhir', '#38c6f4'],
    ['Prometheus', '/metrics', 'prom', '#f2d04b'],
  ];
  const OX = W - L - BW;
  outputs.forEach(([t, s, id, c], i) => {
    const y = 16 + i * 78;
    wire(gx + gw, gy + 50 + i * 48, OX, y + BH / 2, c);
    box(OX, y, BW, BH, t, s, id);
  });
  flowPanel.append(el('h2', {}, 'Data flow', el('span', { class: 'meta', text: 'live counters · every arrow is a real socket' })), flow);

  const card = (d) => el('article', { class: 'panel iface' },
    el('h3', { text: d.name }), el('p', { text: `${d.transport} · ${d.port}` }),
    el('dl', {},
      el('div', {}, el('dt', { text: 'Online' }), el('dd', { text: `${d.online}/${d.devices}` })),
      el('div', {}, el('dt', { text: 'Frames' }), el('dd', { text: d.frames.toLocaleString() })),
      el('div', {}, el('dt', { text: 'Errors' }), el('dd', { class: d.errors ? 'bad' : '', text: String(d.errors) })),
      el('div', {}, el('dt', { text: d.direction === 'poll' ? 'No reply' : 'Lost' }), el('dd', { class: d.lost ? 'bad' : '', text: String(d.lost) }))));

  const ep = (path, desc, link = true) => [el('dt', {}, link ? el('a', { href: path, target: '_blank', rel: 'noopener', text: path }) : path), el('dd', { text: desc })];
  endpoints.append(el('h2', { text: 'Endpoints' }), el('dl', { class: 'endpoints' },
    ep('/fhir/metadata', 'FHIR R4 CapabilityStatement'),
    ep('/fhir/Patient', 'Admitted patients (from ADT)'),
    ep('/fhir/Device', 'Monitors, ventilators, pump racks'),
    ep('/fhir/Observation', 'Latest vital signs, ventilator, NEWS2'),
    ep('/fhir/Observation?code=8867-4', 'Heart-rate history from the trend store'),
    ep('/api/ward', 'Dashboard JSON for every bed'),
    ep('/api/alarms', 'Active alarms'),
    ep('/metrics', 'Prometheus metrics'),
    ep('/api/handover', 'SBAR handover for every bed'),
    ep('/api/strips', 'Alarm strips (full disclosure)'),
    ep('/api/audit', 'Audit trail'),
    ep('/health', 'Health check'),
    ep('/hubs/monitor', 'SignalR: bed, wave, vwave, vent, pumps, alarm, alarms, hl7, tap', false)));

  const refresh = async () => {
    const d = await getJson('api/interfaces').catch(() => null);
    if (!d) return;
    cards.replaceChildren(...d.devices.map(card), el('article', { class: 'panel iface' },
      el('h3', { text: 'HL7' }), el('p', { text: `ADT in on tcp/${d.adtPort} · ${d.mllpOut ? `forwarding to ${d.mllpOut}` : 'no MLLP destination configured (Gateway:MllpHost)'}` }),
      el('dl', {},
        el('div', {}, el('dt', { text: 'ADT in' }), el('dd', { text: String(Object.entries(d.hl7).filter(([k]) => k.startsWith('In|')).reduce((s, [, v]) => s + v, 0)) })),
        el('div', {}, el('dt', { text: 'ORU^R01' }), el('dd', { text: String(d.hl7['Out|ORU^R01'] ?? 0) })),
        el('div', {}, el('dt', { text: 'ORU^R40' }), el('dd', { text: String(d.hl7['Out|ORU^R40'] ?? 0) })),
        el('div', {}, el('dt', { text: 'Beds' }), el('dd', { text: `${d.occupied}/${d.beds}` })))));
    const [mon, vent, pump] = d.devices;
    stats.mon.textContent = `${mon.online} online`;
    stats.vent.textContent = `${vent.online} online`;
    stats.pump.textContent = `${pump.online} racks`;
    stats.adt.textContent = `${Object.entries(d.hl7).filter(([k]) => k.startsWith('In|')).reduce((s, [, v]) => s + v, 0)} msgs`;
    stats.ui.textContent = `${d.beds} beds`;
    stats.mllp.textContent = `${(d.hl7['Out|ORU^R01'] ?? 0) + (d.hl7['Out|ORU^R40'] ?? 0)} msgs`;
    stats.fhir.textContent = `${d.occupied} patients`;
    stats.prom.textContent = '';
  };
  refresh();
  const t = setInterval(refresh, 2000);
  cleanup(() => clearInterval(t));
}

// ---------- protocol lab ----------
const LINKS = [
  ['BSP', 'Monitors · BSP binary'],
  ['VNT', 'Ventilators · VNT UDP'],
  ['IPX', 'Pumps · IPX serial'],
  ['MLLP', 'HIS · HL7 MLLP'],
];

function hexWithSegments(hex, segments) {
  const bytes = hex.match(/../g) ?? [];
  const frag = document.createDocumentFragment();
  const kindAt = (i) => {
    for (const s of segments) if (i >= s.start && i < s.start + s.length) return s.kind;
    return null;
  };
  let run = [], runKind = undefined;
  const flush = () => { if (run.length) frag.append(el('span', { class: runKind ? `k-${runKind}` : '', text: run.join(' ') + ' ' })); run = []; };
  bytes.forEach((b, i) => {
    const k = kindAt(i);
    if (k !== runKind) { flush(); runKind = k; }
    run.push(b);
  });
  flush();
  return frag;
}

export function renderLab({ view, cleanup }) {
  let link = 'BSP';
  let paused = false;
  let hideWaves = true;
  const rows = [];

  const tap = el('div', { class: 'tap', role: 'log', 'aria-live': 'off', 'aria-label': 'Captured frames' });
  const linkSel = el('div', { class: 'seg-btn', role: 'group', 'aria-label': 'Link' });
  LINKS.forEach(([id, label]) => linkSel.append(el('button', {
    type: 'button', 'aria-pressed': String(id === link), text: label,
    onclick: (e) => {
      link = id;
      linkSel.querySelectorAll('button').forEach((b) => b.setAttribute('aria-pressed', String(b === e.currentTarget)));
      rows.length = 0; tap.replaceChildren(); loadRecent();
    },
  })));
  const pauseBtn = el('button', { class: 'btn small', type: 'button', text: 'Pause', onclick: () => { paused = !paused; pauseBtn.textContent = paused ? 'Resume' : 'Pause'; } });
  const wavesBox = el('input', { type: 'checkbox', checked: true, onchange: (e) => { hideWaves = e.target.checked; } });

  const capture = el('textarea', { class: 'capture', spellcheck: 'false', 'aria-label': 'Capture as hex bytes', placeholder: 'Paste a capture as hex bytes (spaces, newlines and hexdump offsets are fine), or load one with the buttons above.' });
  const result = el('div', { class: 'result', 'aria-live': 'polite' });
  const liveSel = el('select', { 'aria-label': 'Live link to capture' }, LINKS.map(([id, label]) => el('option', { value: id, text: label })));

  const analyze = async () => {
    result.replaceChildren(el('p', { class: 'empty-note', text: 'Analysing…' }));
    const r = await fetch('api/analyze', { method: 'POST', body: capture.value });
    const d = await r.json();
    if (!r.ok) { result.replaceChildren(el('h3', { class: 'fail', text: d.error ?? 'Analysis failed' })); return; }
    renderResult(result, d);
  };

  view.append(el('div', { class: 'lab' },
    el('p', { class: 'lab-intro' },
      el('b', { text: 'Every byte the gateway receives, decoded. ' }),
      'Left: live frames from each device link, coloured by field. Right: point the analyzer at a capture from a device with ',
      el('b', { text: 'no documentation' }),
      '. It finds the sync word, length field, sequence counter and checksum algorithm on its own. That is the first hour of most device-integration jobs, done in a second.'),
    el('section', { class: 'panel' },
      el('h2', { text: 'Wire tap' }),
      el('div', { class: 'toolbar' }, linkSel, el('span', { class: 'grow' }),
        el('label', { style: 'display:flex;gap:6px;align-items:center;font-size:13px;color:var(--muted)' }, wavesBox, 'Hide waveform frames'), pauseBtn),
      tap,
      el('div', { class: 'legend-keys' }, el('span', { class: 'k-sync', text: 'sync/STX' }), el('span', { class: 'k-header', text: 'header' }),
        el('span', { class: 'k-payload', text: 'payload' }), el('span', { class: 'k-ascii', text: 'ASCII body' }), el('span', { class: 'k-crc', text: 'CRC/checksum' }))),
    el('section', { class: 'panel' },
      el('h2', { text: 'Protocol analyzer' }),
      el('div', { class: 'toolbar' },
        el('button', { class: 'btn small', type: 'button', text: 'Load mystery-device capture', onclick: async () => {
          capture.value = (await getJson('api/analyze/mystery')).hex.replace(/((?:[0-9A-F]{2} ){16})/g, '$1\n');
          analyze();
        } }),
        el('span', { class: 'grow' }),
        liveSel,
        el('button', { class: 'btn small', type: 'button', text: 'Capture 8 KiB live', onclick: async () => {
          const d = await getJson(`api/tap/capture?link=${liveSel.value}`);
          capture.value = d.hex.replace(/((?:[0-9A-F]{2} ){16})/g, '$1\n');
          analyze();
        } })),
      capture,
      el('div', { class: 'toolbar', style: 'margin-top:8px' }, el('button', { class: 'btn primary', type: 'button', text: 'Analyze', onclick: analyze })),
      result)));

  const addRows = (entries) => {
    if (paused) return;
    const frag = document.createDocumentFragment();
    for (const e of entries) {
      if (e.link !== link) continue;
      if (hideWaves && /^#\d+ (WAVE|HEARTBEAT)|^#\d+ WAVE/.test(e.summary)) continue;
      const row = el('div', { class: `row ${e.error ? 'err' : ''}` },
        el('span', { class: 't', text: new Date(e.t).toLocaleTimeString([], { hour12: false }) + '.' + String(e.t % 1000).padStart(3, '0') }),
        el('span', { class: 'src', text: e.source, title: e.source }),
        el('span', { class: 'sum', text: e.summary }));
      if (e.hex) row.append(el('span'), el('span'), el('span', { class: 'hex' }, hexWithSegments(e.hex, e.segments), e.size * 2 > e.hex.length ? el('span', { text: `… ${e.size} bytes` }) : ''));
      frag.prepend(row);
      rows.push(row);
    }
    tap.prepend(frag);
    while (rows.length > 250) rows.shift().remove();
  };
  const loadRecent = async () => addRows((await getJson(`api/tap?link=${link}&max=120`).catch(() => [])).reverse());

  setTap(true);
  cleanup(() => setTap(false));
  cleanup(on('tap', addRows));
  loadRecent();
}

function renderResult(root, d) {
  if (!d.success) {
    root.replaceChildren(el('h3', { class: 'fail', text: d.summary }), d.notes?.length ? el('ul', { class: 'notes' }, d.notes.map((n) => el('li', { text: n }))) : '');
    return;
  }
  const fixed = d.layout.filter((f) => f.offset >= 0 && f.length > 0);
  const payload = d.layout.find((f) => f.length < 0);
  const trailer = d.layout.filter((f) => f.offset < 0);
  const block = (f, grow) => el('div', { class: `f-${f.name}${grow ? ' grow' : ''}`, title: f.description },
    el('b', { text: f.name }), el('span', { text: f.length < 0 ? 'n bytes' : f.length === 1 ? '1 byte' : `${f.length} bytes` }));
  root.replaceChildren(
    el('h3', { text: d.summary }),
    el('div', { class: 'confidence' }, 'Confidence', el('span', { class: 'meter' }, el('i', { style: `width:${Math.round(d.confidence * 100)}%` })),
      `${Math.round(d.confidence * 100)}% · ${d.framesFound} frames`),
    el('div', { class: 'frame-map', 'aria-label': 'Frame layout' }, fixed.map((f) => block(f)), payload ? block(payload, true) : '', trailer.map((f) => block(f))),
    el('ul', { class: 'fields' }, d.layout.map((f) => el('li', {}, el('b', { text: f.name }),
      el('span', { text: `${f.offset < 0 ? `last ${-f.offset}` : `offset ${f.offset}`} · ${f.description}` })))),
    d.notes?.length ? el('ul', { class: 'notes' }, d.notes.map((n) => el('li', { text: n }))) : '',
    d.sampleFramesHex?.length ? el('div', {}, el('h3', { text: 'First frames' }), el('pre', { class: 'samples', text: d.sampleFramesHex.join('\n') })) : '',
  );
}

export { fmt };
