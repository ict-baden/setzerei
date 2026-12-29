// SPDX-License-Identifier: MIT
// Grafik eines Freigabeablaufs: Schritte als Kästen, Übergänge als Pfeile. Beides lässt sich anklicken und mit der Tastatur erreichen.

import { t, h, replace, icon, shownName, svg } from '../kit.js';
import { BOX, layout } from '../workflow.js';
import { STATUS_ICON } from './approval-common.js';

/** Bricht einen Namen auf höchstens zwei Zeilen um; was dann noch zu lang ist, endet mit „…“. */
function lines(text, max) {
  // Chinesisch hat keine Leerzeichen und braucht je Zeichen doppelt so viel Platz
  const wide = /[\u3000-\u9fff\uff00-\uffef]/.test(text);
  const room = wide ? Math.floor(max / 2) : max;
  const words = wide ? [...text] : text.split(/\s+/);
  const out = [''];
  for (const w of words) {
    const next = out.at(-1) + (out.at(-1) && !wide ? ' ' : '') + w;
    if (next.length <= room || !out.at(-1)) out[out.length - 1] = next; else out.push(w);
  }
  if (out.length > 2) out.splice(1, out.length, out[1] + '…');
  return out.map(x => (x.length > room + 1 ? x.slice(0, room - 1) + '…' : x));
}

/**
 * Zeichnet einen Ablauf.
 * @param {{onPick?: (what: {step?: string, transition?: number}) => void, label: string}} o ohne onPick nur zum Ansehen
 * @returns {HTMLElement & {draw: (draft: {steps: object[], transitions: object[]}, picked?: {step?: string, transition?: number}, bad?: object[]) => void}}
 */
export function workflowGraph(o) {
  const box = /** @type {any} */ (h('div', { class: 'flow-graph', role: 'group', 'aria-label': o.label }));
  const pick = (what) => (o.onPick ? {
    tabindex: '0', role: 'button', onclick: () => o.onPick(what),
    onkeydown: (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); o.onPick(what); } },
  } : {});
  box.draw = (draft, picked = {}, bad = []) => {
    const focus = /** @type {HTMLElement} */ (document.activeElement);
    const key = box.contains(focus) ? focus.dataset.focus : null;
    const { nodes, edges, width, height } = layout(draft.steps, draft.transitions);
    const name = (id) => shownName(draft.steps.find(s => s.id === id)) || '?';
    const root = svg('svg', { viewBox: `0 0 ${width} ${height}`, width, height, class: 'flow-svg' },
      svg('defs', {}, ['', '-on'].map(x => svg('marker', { id: 'flow-arrow' + x, viewBox: '0 0 10 10', refX: 9, refY: 5, markerWidth: 7, markerHeight: 7, orient: 'auto-start-reverse' }, svg('path', { d: 'M0 0L10 5L0 10z', class: 'flow-head' + x })))));
    for (const e of edges) {
      const x = draft.transitions[e.index];
      const on = picked.transition === e.index;
      const back = nodes.get(x.to).column <= nodes.get(x.from).column;
      const text = shownName(x) || t('approval.editor.unnamed');
      const some = lines(text, nodes.get(x.to).column === nodes.get(x.from).column + 1 ? 16 : 34);
      root.append(svg('g', { class: ['flow-edge', on && 'is-on', back && 'is-back', bad.some(b => b.transition === e.index) && 'is-bad'], 'data-focus': 'edge:' + e.index, 'aria-label': o.onPick ? t('approval.editor.edgeLabel', { name: text, from: name(x.from), to: name(x.to) }) : undefined, 'aria-pressed': o.onPick ? String(on) : undefined, ...pick({ transition: e.index }) },
        svg('path', { d: e.path, class: 'flow-hit' }), svg('path', { d: e.path, class: 'flow-path', 'marker-end': `url(#flow-arrow${on ? '-on' : ''})` }),
        some.map((l, i) => svg('text', { x: e.x, y: e.y - 6 - (some.length - 1 - i) * 14, class: 'flow-text' }, l))));
    }
    for (const s of draft.steps) {
      const n = nodes.get(s.id);
      const on = picked.step === s.id;
      const some = lines(shownName(s) || t('approval.editor.unnamed'), 18);
      const mark = icon(STATUS_ICON[s.status], { size: 18 });
      mark.setAttribute('x', String(n.x + 12));
      mark.setAttribute('y', String(n.y + BOX.height / 2 - 9));
      root.append(svg('g', { class: ['flow-node', 'tone-' + s.status, on && 'is-on', bad.some(b => b.step === s.id) && 'is-bad'], 'data-focus': 'step:' + s.id, 'aria-label': o.onPick ? t('approval.editor.stepLabel', { name: shownName(s), status: t('approval.status.' + s.status) }) : undefined, 'aria-pressed': o.onPick ? String(on) : undefined, ...pick({ step: s.id }) },
        svg('rect', { x: n.x, y: n.y, width: BOX.width, height: BOX.height, rx: 10 }), mark,
        some.map((l, i) => svg('text', { x: n.x + 40, y: n.y + BOX.height / 2 + 5 + (i - (some.length - 1) / 2) * 17, class: 'flow-title' }, l)),
        s.initial ? svg('text', { x: n.x + 2, y: n.y - 7, class: 'flow-tag' }, t('approval.editor.start')) : null));
    }
    replace(box, root);
    if (key) /** @type {HTMLElement} */ (box.querySelector('[data-focus="' + CSS.escape(key) + '"]'))?.focus({ preventScroll: true });
  };
  return box;
}
