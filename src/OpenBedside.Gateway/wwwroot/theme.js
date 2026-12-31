// Design engine. Each theme is a handful of parameters (hue, chroma, a lightness ramp, a parameter-colour
// set, glass dimming, glow), and every surface, line, text and alarm colour is derived from them in OKLCH,
// so lightness steps look equal to the eye and a new theme takes five lines, not five hundred.
//
// One rule holds in every theme: the monitor glass (waveforms, live numbers, raw HL7) stays dark, the way
// bedside screens are. Only the paper around it (panels, tables, charts) follows the theme.

import { el } from './dom.js';

const ok = (l, c, h) => `oklch(${(+l).toFixed(3)} ${(+c).toFixed(3)} ${(+h).toFixed(1)})`;

// parameter colours follow bedside-monitor convention; "deep" variants keep contrast on light paper
const PARAMS = {
  bright: { ecg: [0.83, 0.17, 158], spo2: [0.78, 0.13, 225], resp: [0.86, 0.15, 95], bp: [0.74, 0.15, 22], temp: [0.77, 0.14, 70], paw: [0.76, 0.15, 55], flow: [0.72, 0.15, 300] },
  deep:   { ecg: [0.55, 0.15, 155], spo2: [0.55, 0.13, 235], resp: [0.62, 0.13, 85],  bp: [0.56, 0.18, 22], temp: [0.60, 0.14, 60], paw: [0.60, 0.15, 50], flow: [0.52, 0.17, 300] },
  muted:  { ecg: [0.70, 0.11, 158], spo2: [0.66, 0.09, 225], resp: [0.74, 0.10, 90],  bp: [0.64, 0.11, 22], temp: [0.66, 0.10, 65], paw: [0.66, 0.10, 55], flow: [0.62, 0.10, 300] },
};

export const THEMES = {
  night: {
    label: 'Night ward', note: 'Default. Blue-slate glass, full glow.',
    scheme: 'dark', hue: 245, chroma: 0.02, params: 'bright', glow: 1, glassDim: 1,
    ramp: { ink: 0.165, ink2: 0.185, panel: 0.205, panel2: 0.24, line: 0.285, line2: 0.345, text: 0.93, muted: 0.68, faint: 0.53 },
    alarm: { high: [0.66, 0.23, 27], highText: [0.72, 0.18, 22], med: [0.85, 0.17, 88], low: [0.78, 0.12, 230] },
  },
  day: {
    label: 'Day ward', note: 'Light paper for bright rooms. The glass stays dark.',
    scheme: 'light', hue: 240, chroma: 0.012, params: 'deep', glow: 0.35, glassDim: 1,
    ramp: { ink: 0.955, ink2: 0.93, panel: 0.995, panel2: 0.97, line: 0.885, line2: 0.81, text: 0.25, muted: 0.48, faint: 0.62 },
    alarm: { high: [0.6, 0.23, 27], highText: [0.52, 0.2, 27], med: [0.8, 0.16, 80], low: [0.6, 0.13, 235] },
  },
  shift: {
    label: 'Night shift', note: 'Dim and warm, so the screen doesn’t light the ward at 3 a.m. Alarms stay bright.',
    scheme: 'dark', hue: 40, chroma: 0.012, params: 'muted', glow: 0.25, glassDim: 0.72,
    ramp: { ink: 0.12, ink2: 0.135, panel: 0.15, panel2: 0.175, line: 0.215, line2: 0.26, text: 0.78, muted: 0.58, faint: 0.45 },
    alarm: { high: [0.66, 0.23, 27], highText: [0.72, 0.18, 22], med: [0.85, 0.17, 88], low: [0.72, 0.1, 230] },
  },
  contrast: {
    label: 'High contrast', note: 'Black, white and pure alarm colours, for low vision or glare.',
    scheme: 'dark', hue: 0, chroma: 0, params: 'bright', glow: 0, glassDim: 1,
    ramp: { ink: 0, ink2: 0.08, panel: 0.1, panel2: 0.16, line: 0.6, line2: 0.8, text: 1, muted: 0.88, faint: 0.75 },
    alarm: { high: [0.64, 0.26, 29], highText: [0.75, 0.2, 25], med: [0.9, 0.18, 95], low: [0.8, 0.13, 225] },
  },
};

const KEY = 'ob-appearance';
const defaults = { theme: 'night', density: 'comfortable', autoShift: false };
let prefs = { ...defaults, ...(() => { try { return JSON.parse(localStorage.getItem(KEY)) ?? {}; } catch { return {}; } })() };

/** Resolve "auto night shift": 23:00–07:00 uses the dim theme. */
export function effectiveTheme(now = new Date()) {
  const h = now.getHours();
  return prefs.autoShift && (h >= 23 || h < 7) ? 'shift' : prefs.theme;
}

export function tokens(name) {
  const t = THEMES[name] ?? THEMES.night;
  const { hue: h, chroma: c, ramp: r } = t;
  const v = {
    '--ink': ok(r.ink, c, h), '--ink-2': ok(r.ink2, c, h), '--panel': ok(r.panel, c, h), '--panel-2': ok(r.panel2, c, h),
    '--line': ok(r.line, c, h), '--line-2': ok(r.line2, c * 1.2, h),
    '--text': ok(r.text, c * 0.5, h), '--muted': ok(r.muted, c * 1.3, h), '--faint': ok(r.faint, c * 1.3, h),
    '--halo': t.scheme === 'dark' ? ok(r.panel2 + 0.03, c * 2.2, h) : ok(1, 0, 0),
    '--shadow': t.scheme === 'dark' ? 'rgb(0 0 0 / .55)' : 'rgb(30 40 60 / .14)',
    '--al-high': ok(...t.alarm.high), '--al-high-text': ok(...t.alarm.highText), '--al-med': ok(...t.alarm.med), '--al-low': ok(...t.alarm.low),
    '--glow': String(t.glow), '--glass-dim': String(t.glassDim),
  };
  for (const [k, p] of Object.entries(PARAMS[t.params])) v[`--${k}`] = ok(...p);
  // the glass keeps bright parameter colours in every theme (dimmed as a whole in night shift)
  for (const [k, p] of Object.entries(PARAMS[t.params === 'muted' ? 'muted' : 'bright'])) v[`--g-${k}`] = ok(...p);
  return v;
}

export function apply() {
  const name = effectiveTheme();
  const t = THEMES[name] ?? THEMES.night;
  const root = document.documentElement;
  for (const [k, v] of Object.entries(tokens(name))) root.style.setProperty(k, v);
  root.dataset.theme = name;
  root.dataset.density = prefs.density;
  root.style.colorScheme = t.scheme;
  document.querySelector('meta[name="theme-color"]')?.setAttribute('content', getComputedStyle(root).getPropertyValue('--ink'));
  window.dispatchEvent(new CustomEvent('themechange', { detail: { theme: name } }));
}

export function set(patch) {
  prefs = { ...prefs, ...patch };
  try { localStorage.setItem(KEY, JSON.stringify(prefs)); } catch { /* private mode */ }
  apply();
}

export const get = () => ({ ...prefs, effective: effectiveTheme() });

// re-check the clock every minute for auto night shift
setInterval(() => { if (prefs.autoShift && document.documentElement.dataset.theme !== effectiveTheme()) apply(); }, 60_000);

/** The Appearance popover: theme cards with a live miniature of each, density, auto night shift. */
export function appearancePanel(onClose) {
  const panel = el('div', { class: 'appearance', role: 'dialog', 'aria-label': 'Appearance' });
  const paint = () => {
    const p = get();
    panel.replaceChildren(
      el('h2', { text: 'Appearance' }),
      el('div', { class: 'theme-cards', role: 'radiogroup', 'aria-label': 'Theme' },
        Object.entries(THEMES).map(([key, t]) => {
          const v = tokens(key);
          const card = el('button', { type: 'button', role: 'radio', 'aria-checked': String(p.theme === key), class: 'theme-card', onclick: () => { set({ theme: key }); paint(); } },
            miniature(v),
            el('b', { text: t.label }),
            el('small', { text: t.note }));
          return card;
        })),
      el('div', { class: 'ap-row' },
        el('span', { text: 'Density' }),
        el('div', { class: 'seg-btn', role: 'group', 'aria-label': 'Density' },
          ['comfortable', 'compact'].map((d) => el('button', { type: 'button', 'aria-pressed': String(p.density === d), onclick: () => { set({ density: d }); paint(); }, text: d[0].toUpperCase() + d.slice(1) })))),
      el('label', { class: 'ap-row ap-check' },
        el('input', { type: 'checkbox', checked: p.autoShift, onchange: (e) => { set({ autoShift: e.target.checked }); paint(); } }),
        el('span', {}, 'Switch to night shift automatically, 23:00–07:00', p.autoShift && p.effective === 'shift' ? el('small', { text: ' (active now)' }) : null)),
      el('p', { class: 'meta', text: 'Themes are generated from a few OKLCH parameters. The monitor glass stays dark in all of them.' }));
  };
  paint();
  const onKey = (e) => { if (e.key === 'Escape') close(); };
  const onDoc = (e) => { if (!panel.contains(e.target) && !e.target.closest('#appearance')) close(); };
  const close = () => { panel.remove(); document.removeEventListener('keydown', onKey); document.removeEventListener('pointerdown', onDoc); onClose?.(); };
  document.addEventListener('keydown', onKey);
  setTimeout(() => document.addEventListener('pointerdown', onDoc));
  return { node: panel, close };
}

function miniature(v) {
  const s = (k) => v[k];
  // a tiny station: paper, two tiles with dark glass, one alarming
  return el('span', { class: 'mini', 'aria-hidden': 'true', style: `background:${s('--ink')};border-color:${s('--line')}` },
    el('i', { class: 'mini-bar', style: `background:${s('--panel')};border-color:${s('--line')}` }),
    el('i', { class: 'mini-tile', style: `background:${s('--panel')};border-color:${s('--line')}` },
      el('i', { class: 'mini-glass' }, el('i', { class: 'mini-wave', style: `background:${s('--g-ecg')}` }), el('i', { class: 'mini-num', style: `background:${s('--g-spo2')}` }))),
    el('i', { class: 'mini-tile', style: `background:${s('--panel')};border-color:${s('--al-high')}` },
      el('i', { class: 'mini-glass' }, el('i', { class: 'mini-wave', style: `background:${s('--g-ecg')}` }), el('i', { class: 'mini-num', style: `background:${s('--al-high')}` }))));
}
