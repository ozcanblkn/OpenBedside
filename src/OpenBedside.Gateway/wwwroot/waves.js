// Real-time waveform rendering, the way bedside monitors draw it: a sweep that overwrites the trace
// from left to right with a small erase bar ahead of the pen. Samples arrive in bursts (every 100 ms
// over SignalR) and are played out at their true sample rate, with a small jitter buffer.

const DPR = () => Math.min(2, window.devicePixelRatio || 1);

export class Sweep {
  /**
   * @param {HTMLCanvasElement} canvas
   * @param {{color:string, seconds?:number, min?:number, max?:number, auto?:boolean, lineWidth?:number, grid?:boolean}} o
   */
  constructor(canvas, o) {
    this.c = canvas;
    this.ctx = canvas.getContext('2d');
    this.o = { seconds: 6, lineWidth: 1.6, auto: false, ...o };
    this.queue = [];
    this.rate = 0;
    this.x = 0;
    this.lastY = null;
    this.min = o.min ?? -1;
    this.max = o.max ?? 1;
    this.seen = { min: Infinity, max: -Infinity };
    this.carry = 0;
    this.resize();
    // layout can change after construction (web font arrives, density or theme switch): follow the box
    if (typeof ResizeObserver === 'function') new ResizeObserver(() => this.resize()).observe(this.c);
  }

  resize() {
    const r = this.c.getBoundingClientRect();
    const w = Math.max(10, Math.round(r.width * DPR()));
    const h = Math.max(10, Math.round(r.height * DPR()));
    if (w === this.c.width && h === this.c.height) return;
    this.c.width = w;
    this.c.height = h;
    this.x = 0;
    this.lastY = null;
    this.ctx.clearRect(0, 0, w, h);
  }

  push(samples, rate) {
    this.rate = rate;
    if (this.o.auto && !this.scaled && samples.length) {
      // first data: scale immediately instead of waiting a full sweep
      let lo = Infinity, hi = -Infinity;
      for (const s of samples) { lo = Math.min(lo, s); hi = Math.max(hi, s); }
      this.firstLo = Math.min(this.firstLo ?? Infinity, lo); this.firstHi = Math.max(this.firstHi ?? -Infinity, hi);
      const span = Math.max(1, this.firstHi - this.firstLo);
      this.min = this.firstLo - span * 0.15; this.max = this.firstHi + span * 0.15;
      if ((this.samplesSeen = (this.samplesSeen ?? 0) + samples.length) > rate * 1.5) this.scaled = true;
    }
    for (const s of samples) this.queue.push(s);
    // keep latency bounded: if we fall > 1.2 s behind, drop the backlog
    const maxBacklog = rate * 1.2;
    if (this.queue.length > maxBacklog) this.queue.splice(0, this.queue.length - rate * 0.4);
  }

  /** Calm (dim, thin) or alert (full colour, phosphor glow). */
  setEmphasis(alert) { this.alert = alert; }

  /** Called every animation frame with elapsed seconds: one erase + one polyline per frame. */
  tick(dt) {
    if (!this.rate || !this.c.width) return;
    this.carry += dt * this.rate;
    let n = Math.floor(this.carry);
    this.carry -= n;
    if (n === 0) return;
    n = Math.min(n, this.queue.length);
    if (n === 0) { this.carry = 0; return; }

    const { ctx, c } = this;
    const dpr = DPR();
    const pxPerSample = c.width / (this.rate * this.o.seconds);
    const pad = c.height * 0.1;
    const toY = (v) => c.height - pad - ((v - this.min) / (this.max - this.min || 1)) * (c.height - 2 * pad);
    const glow = this.o.glow !== false && (this.alert ?? true);

    ctx.lineWidth = this.o.lineWidth * dpr * (glow ? 1.1 : 0.9);
    ctx.strokeStyle = this.o.color;
    ctx.globalAlpha = glow ? 1 : 0.62;
    ctx.lineJoin = 'round';
    ctx.lineCap = 'round';
    ctx.shadowColor = this.o.color;
    ctx.shadowBlur = glow ? 7 * dpr : 0;

    while (n > 0) {
      // draw up to the right edge, then wrap
      const room = Math.max(1, Math.ceil((c.width - this.x) / pxPerSample));
      const take = Math.min(n, room);
      const x0 = this.x;
      const erase = 14 * dpr;
      ctx.clearRect(Math.floor(x0), 0, Math.ceil(take * pxPerSample + erase), c.height);
      ctx.beginPath();
      let x = x0;
      if (this.lastY != null) ctx.moveTo(x, this.lastY);
      for (let i = 0; i < take; i++) {
        const v = this.queue.shift();
        if (this.o.auto) { this.seen.min = Math.min(this.seen.min, v); this.seen.max = Math.max(this.seen.max, v); }
        x += pxPerSample;
        const y = toY(v);
        if (this.lastY == null) ctx.moveTo(x, y); else ctx.lineTo(x, y);
        this.lastY = y;
      }
      ctx.stroke();
      this.x = x;
      n -= take;
      if (this.x >= c.width) {
        this.x = 0;
        this.lastY = null;
        ctx.clearRect(0, 0, erase, c.height);
        if (this.o.auto && this.seen.max > this.seen.min) {
          const span = this.seen.max - this.seen.min; // auto-gain once per sweep, like a monitor
          this.min = this.seen.min - span * 0.1;
          this.max = this.seen.max + span * 0.1;
          this.seen = { min: Infinity, max: -Infinity };
        }
      }
    }
    ctx.shadowBlur = 0;
    ctx.globalAlpha = 1;
  }
}

/** Animation loop driving every live Sweep; unregistered sweeps are garbage. */
const sweeps = new Set();
let last = performance.now();
function frame(now) {
  const dt = Math.min(0.25, (now - last) / 1000);
  last = now;
  for (const s of sweeps) {
    if (!s.c.isConnected) { sweeps.delete(s); continue; }
    s.tick(dt);
  }
  requestAnimationFrame(frame);
}
requestAnimationFrame(frame);
export const register = (s) => (sweeps.add(s), s);
window.addEventListener('resize', () => sweeps.forEach((s) => s.resize()));

/** Pressure–volume loop: integrates flow into volume, draws the last two breaths. */
export class PvLoop {
  constructor(canvas) {
    this.c = canvas;
    this.ctx = canvas.getContext('2d');
    this.points = [];
    this.vol = 0;
    const r = canvas.getBoundingClientRect();
    canvas.width = Math.round(r.width * DPR());
    canvas.height = Math.round(r.height * DPR());
  }

  push(paw, flow, rate) {
    for (let i = 0; i < paw.length; i++) {
      // flow L/min → mL per sample
      this.vol = Math.max(0, this.vol + (flow[i] / 60) * 1000 / rate);
      if (flow[i] > 0 && this.prevFlow <= 0) this.vol = 0; // inspiration starts: reset baseline drift
      this.prevFlow = flow[i];
      this.points.push([paw[i], this.vol]);
    }
    const keep = rate * 8;
    if (this.points.length > keep) this.points.splice(0, this.points.length - keep);
    this.draw();
  }

  draw() {
    const { ctx, c } = this;
    ctx.clearRect(0, 0, c.width, c.height);
    const pMax = 40, vMax = 650;
    const X = (p) => 12 * DPR() + (p / pMax) * (c.width - 18 * DPR());
    const Y = (v) => c.height - 12 * DPR() - (v / vMax) * (c.height - 20 * DPR());
    ctx.strokeStyle = '#24313b';
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(X(0), Y(0)); ctx.lineTo(X(pMax), Y(0));
    ctx.moveTo(X(0), Y(0)); ctx.lineTo(X(0), Y(vMax));
    ctx.stroke();
    ctx.fillStyle = '#5a6b78';
    ctx.font = `${10 * DPR()}px Saira, sans-serif`;
    ctx.fillText('Paw', c.width - 26 * DPR(), c.height - 2 * DPR());
    ctx.fillText('V', 2 * DPR(), 12 * DPR());
    const n = this.points.length;
    ctx.lineWidth = 1.6 * DPR();
    for (let i = 1; i < n; i++) {
      const a = this.points[i - 1], b = this.points[i];
      ctx.strokeStyle = `rgba(245,159,75,${0.15 + 0.85 * (i / n)})`;
      ctx.beginPath();
      ctx.moveTo(X(a[0]), Y(a[1]));
      ctx.lineTo(X(b[0]), Y(b[1]));
      ctx.stroke();
    }
  }
}

/** Multi-series trend chart with a time axis. */
/** @param events alarm episodes [{from, to, priority}] shaded behind the lines, so cause and effect line up */
const cssVar = (n) => getComputedStyle(document.documentElement).getPropertyValue(n).trim() || '#5a6b78';

export function drawTrend(canvas, points, series, events = []) {
  const r = canvas.getBoundingClientRect();
  const W = (canvas.width = Math.round(r.width * DPR()));
  const H = (canvas.height = Math.round(r.height * DPR()));
  const ctx = canvas.getContext('2d');
  ctx.clearRect(0, 0, W, H);
  if (points.length < 2) {
    ctx.fillStyle = cssVar('--faint');
    ctx.font = `${13 * DPR()}px Saira, sans-serif`;
    ctx.fillText('Collecting trend data — one point every 5 seconds.', 12 * DPR(), H / 2);
    return;
  }
  const L = 34 * DPR(), R = 8 * DPR(), T = 8 * DPR(), B = 20 * DPR();
  const t0 = points[0].t, t1 = points[points.length - 1].t;
  const X = (t) => L + ((t - t0) / (t1 - t0 || 1)) * (W - L - R);
  const Y = (v) => T + (1 - v / 200) * (H - T - B); // shared 0–200 scale suits HR, SpO2, MAP, RR

  ctx.font = `${11 * DPR()}px Saira, sans-serif`;
  ctx.fillStyle = cssVar('--faint');
  ctx.strokeStyle = cssVar('--line');
  ctx.lineWidth = 1;
  for (const v of [0, 50, 100, 150, 200]) {
    ctx.beginPath(); ctx.moveTo(L, Y(v)); ctx.lineTo(W - R, Y(v)); ctx.stroke();
    ctx.fillText(String(v), 4 * DPR(), Y(v) + 4 * DPR());
  }
  const minutes = (t1 - t0) / 60000;
  const step = minutes > 30 ? 10 : minutes > 10 ? 5 : 1;
  for (let m = 0; m <= minutes; m += step) {
    const t = t1 - m * 60000;
    ctx.fillText(m === 0 ? 'now' : `-${m}m`, X(t) - 10 * DPR(), H - 4 * DPR());
  }
  const PR = { High: '255, 64, 64', Medium: '255, 198, 26', Low: '82, 197, 245' };
  for (const e of events) {
    const a = Math.max(t0, e.from), b = Math.min(t1, e.to ?? t1);
    if (b < t0 || a > t1) continue;
    const rgb = PR[e.priority] ?? '133, 151, 164';
    ctx.fillStyle = `rgba(${rgb}, .07)`;
    ctx.fillRect(X(a), T, Math.max(2 * DPR(), X(b) - X(a)), H - T - B);
    ctx.fillStyle = `rgba(${rgb}, .9)`;
    ctx.fillRect(X(a), T, Math.max(2 * DPR(), X(b) - X(a)), 3 * DPR());
  }
  for (const s of series) {
    ctx.strokeStyle = s.color;
    ctx.lineWidth = 1.8 * DPR();
    ctx.beginPath();
    let started = false;
    for (const p of points) {
      const v = p[s.key];
      if (v == null) { started = false; continue; }
      if (!started) { ctx.moveTo(X(p.t), Y(v)); started = true; } else ctx.lineTo(X(p.t), Y(v));
    }
    ctx.stroke();
  }
}
