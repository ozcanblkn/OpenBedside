// Tiny DOM helpers. All dynamic text goes through textContent — never innerHTML — so data from
// devices or the HIS can't inject markup.

export function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (v == null || v === false) continue;
    if (k === 'class') node.className = v;
    else if (k === 'text') node.textContent = v;
    else if (k.startsWith('on')) node.addEventListener(k.slice(2), v);
    else if (k === 'style') node.style.cssText = v;
    else node.setAttribute(k, v === true ? '' : v);
  }
  for (const c of children.flat()) if (c != null && c !== false) node.append(c instanceof Node ? c : String(c));
  return node;
}

export const $ = (sel, root = document) => root.querySelector(sel);
export const fmt = (v, d = 0) => (v == null || Number.isNaN(v) ? '--' : Number(v).toFixed(d));
export const time = (iso) => (iso ? new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' }) : '');
export const ago = (iso) => {
  if (!iso) return '';
  const s = Math.max(0, Math.round((Date.now() - new Date(iso).getTime()) / 1000));
  return s < 60 ? `${s}s` : s < 3600 ? `${Math.floor(s / 60)}m ${s % 60}s` : `${Math.floor(s / 3600)}h ${Math.floor((s % 3600) / 60)}m`;
};
export const ageFromDob = (dob) => {
  if (!dob || dob.length < 8) return null;
  const d = new Date(+dob.slice(0, 4), +dob.slice(4, 6) - 1, +dob.slice(6, 8));
  return Math.floor((Date.now() - d.getTime()) / 31557600000);
};

export async function getJson(url, opts) {
  const r = await fetch(url, opts);
  if (!r.ok) throw new Error(`${url}: HTTP ${r.status}`);
  return r.json();
}

/** HL7 v2 message → <pre> with coloured segment names and delimiters. */
export function hl7Pre(message) {
  const pre = el('pre', { class: 'hl7' });
  for (const line of message.split(/\r\n|\r|\n/)) {
    if (!line) continue;
    const name = line.slice(0, 3);
    pre.append(el('span', { class: 'seg', text: name }));
    const fields = line.slice(3).split('|');
    fields.forEach((f, i) => {
      if (i > 0 || line[3] === '|') pre.append(el('span', { class: 'd', text: '|' }));
      if (name === 'OBX' && i === 5) pre.append(el('span', { class: 'obx-v', text: f }));
      else pre.append(f);
    });
    pre.append('\n');
  }
  return pre;
}
