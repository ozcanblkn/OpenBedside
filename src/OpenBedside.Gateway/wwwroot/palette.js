// Command palette (Ctrl+K / ⌘K / "/"): find a bed by number, patient name or MRN, jump to any view,
// or run an action, without the mouse. Fuzzy matching ranks contiguous and word-start hits first.

import { el } from './dom.js';

let open = null;

/** Subsequence match with a score: word starts and runs score higher; null when not all letters are found. */
export function fuzzy(query, text) {
  const q = query.toLowerCase().trim();
  if (!q) return { score: 0, hits: [] };
  const t = text.toLowerCase();
  let ti = 0, score = 0, run = 0;
  const hits = [];
  for (const ch of q) {
    if (ch === ' ') { run = 0; continue; }
    const at = t.indexOf(ch, ti);
    if (at < 0) return null;
    const wordStart = at === 0 || /[\s\-·/(]/.test(t[at - 1]);
    run = at === ti ? run + 1 : 1;
    score += 1 + run * 2 + (wordStart ? 6 : 0) - Math.min(at - ti, 8) * 0.3;
    hits.push(at);
    ti = at + 1;
  }
  if (t.startsWith(q)) score += 20;
  return { score, hits };
}

/**
 * @param commands () => [{ id, group, title, hint?, keywords?, run, badge?, badgeClass? }]
 */
export function openPalette(commands) {
  if (open) { open.input.focus(); return; }
  const all = commands();
  const input = el('input', { type: 'text', class: 'pal-input', placeholder: 'Search beds, patients, MRN, views and actions', 'aria-label': 'Search', role: 'combobox', 'aria-expanded': 'true', 'aria-controls': 'pal-list', autocomplete: 'off', spellcheck: 'false' });
  const list = el('ul', { class: 'pal-list', id: 'pal-list', role: 'listbox' });
  const foot = el('div', { class: 'pal-foot' },
    el('span', {}, el('kbd', { text: '↑' }), el('kbd', { text: '↓' }), ' move'),
    el('span', {}, el('kbd', { text: 'Enter' }), ' open'),
    el('span', {}, el('kbd', { text: 'Esc' }), ' close'));
  const box = el('div', { class: 'pal', role: 'dialog', 'aria-label': 'Command palette' }, el('div', { class: 'pal-search' }, input), list, foot);
  const scrim = el('div', { class: 'pal-scrim', onpointerdown: (e) => { if (e.target === scrim) close(); } }, box);
  document.body.append(scrim);

  let items = [], sel = 0;
  const highlight = (text, hits) => {
    if (!hits?.length) return [text];
    const set = new Set(hits); const out = [];
    [...text].forEach((ch, i) => out.push(set.has(i) ? el('mark', { text: ch }) : ch));
    return out;
  };
  const render = () => {
    const q = input.value;
    items = all.map((c) => {
      const m = fuzzy(q, c.title) ?? (c.keywords ? fuzzy(q, c.keywords) && { ...fuzzy(q, c.keywords), hits: [] } : null);
      return m && { ...c, score: m.score + (c.boost ?? 0), hits: m.hits };
    }).filter(Boolean);
    if (q.trim()) items.sort((a, b) => b.score - a.score);
    items = items.slice(0, 40);
    sel = Math.min(sel, Math.max(0, items.length - 1));
    list.replaceChildren();
    if (!items.length) { list.append(el('li', { class: 'pal-empty', text: `Nothing matches “${q}”. Try a bed number such as 03, a surname or an MRN.` })); return; }
    let group = null;
    items.forEach((c, i) => {
      if (!q.trim() && c.group !== group) { group = c.group; list.append(el('li', { class: 'pal-group', role: 'presentation', text: group })); }
      list.append(el('li', {
        class: `pal-item ${i === sel ? 'sel' : ''}`, role: 'option', id: `pal-${i}`, 'aria-selected': String(i === sel),
        onpointermove: () => { if (sel !== i) { sel = i; mark(); } }, onclick: () => runAt(i),
      },
        c.icon ? el('span', { class: `pal-ic ${c.iconClass ?? ''}`, text: c.icon }) : null,
        el('span', { class: 'pal-title' }, highlight(c.title, c.hits)),
        c.hint ? el('span', { class: 'pal-hint', text: c.hint }) : null,
        c.badge != null ? el('span', { class: `pal-badge ${c.badgeClass ?? ''}`, text: c.badge }) : null));
    });
    mark();
  };
  const mark = () => {
    list.querySelectorAll('.pal-item').forEach((li) => {
      const on = li.id === `pal-${sel}`;
      li.classList.toggle('sel', on); li.setAttribute('aria-selected', String(on));
      if (on) li.scrollIntoView({ block: 'nearest' });
    });
    input.setAttribute('aria-activedescendant', `pal-${sel}`);
  };
  const runAt = (i) => { const c = items[i]; if (!c) return; close(); c.run(); };
  input.addEventListener('input', () => { sel = 0; render(); });
  input.addEventListener('keydown', (e) => {
    if (e.key === 'ArrowDown') { e.preventDefault(); sel = (sel + 1) % Math.max(1, items.length); mark(); }
    else if (e.key === 'ArrowUp') { e.preventDefault(); sel = (sel - 1 + items.length) % Math.max(1, items.length); mark(); }
    else if (e.key === 'Enter') { e.preventDefault(); runAt(sel); }
    else if (e.key === 'Escape') { e.preventDefault(); close(); }
  });
  const previous = document.activeElement;
  const close = () => { scrim.remove(); open = null; previous?.focus?.({ preventScroll: true }); };
  open = { input, close };
  render();
  input.focus();
}

export function bindPaletteKeys(commands) {
  document.addEventListener('keydown', (e) => {
    const typing = /input|textarea|select/i.test(e.target.tagName) || e.target.isContentEditable;
    if ((e.key.toLowerCase() === 'k' && (e.ctrlKey || e.metaKey)) || (e.key === '/' && !typing)) {
      e.preventDefault();
      openPalette(commands);
    }
  });
}
