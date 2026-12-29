// SPDX-License-Identifier: MIT
// Freigabeabläufe ohne DOM: Anordnung der Grafik, Prüfungen beim Bearbeiten, Reihenfolge der Schritte. Getestet in tests/ui/workflow.test.mjs.

/**
 * Schritte für die Fortschrittsanzeige: bis zur Freigabe, dazu der jetzige, falls er dahinter liegt.
 * @param {Array<{id: string, status: string}>} steps in der Reihenfolge des Ablaufs
 * @param {string} current
 * @returns {Array<object & {place: 'done'|'now'|'next'}>}
 */
export function passed(steps, current) {
  const at = steps.findIndex(s => s.id === current);
  const release = steps.findIndex(s => s.status === 'published');
  const end = release < 0 ? steps.length - 1 : release;
  const shown = steps.slice(0, end + 1);
  if (at > end) shown.push(steps[at]);
  return shown.map((s) => { const i = steps.indexOf(s); return { ...s, place: i < at ? 'done' : i === at ? 'now' : 'next' }; });
}

/**
 * Aufgaben nach ihrem Schritt gruppieren; je Gruppe alle Wechsel, die für mindestens eine Datei offenstehen, und für welche.
 * @param {Array<{step: {id: string}, transitions: Array<{to: string, refusal?: object}>, refused?: Array<{to: string, refusal: object}>}>} tasks
 * @returns {{groups: Array<{items: object[], options: object[]}>, omitted: object[]}} je Wechsel items (dafür offen) und left ({ item, refusal },
 *   dafür nicht); omitted: Dateien in Schritten, in denen gerade gar nichts offensteht
 */
export function chunkByStep(tasks) {
  const groups = new Map();
  for (const x of tasks) {
    if (!groups.has(x.step.id)) groups.set(x.step.id, []);
    groups.get(x.step.id).push(x);
  }
  const all = [...groups.values()].map((items) => {
    const ways = new Map();
    for (const item of items) for (const x of item.transitions) if (!x.refusal && !ways.has(x.to)) ways.set(x.to, x);
    // Zurückgeben steht hinten, wie bei den Knöpfen einer einzelnen Fassung
    const options = [...ways.values()].sort((a, b) => Number(a.step?.status === 'inWork') - Number(b.step?.status === 'inWork')).map((way) => {
      const own = items.filter(i => i.transitions.some(x => x.to === way.to && !x.refusal));
      const left = items.filter(i => !own.includes(i)).map(item => ({ item, refusal: [...item.transitions, ...(item.refused || [])].find(x => x.to === way.to)?.refusal || null }));
      return { ...way, items: own, left };
    });
    return { items, options };
  });
  return { groups: all.filter(g => g.options.length), omitted: all.filter(g => !g.options.length).flatMap(g => g.items) };
}

/** Maße der Grafik in Einheiten der viewBox. */
export const BOX = { width: 176, height: 62, gapX: 100, gapY: 58, pad: 16 };

/**
 * Ordnet die Schritte in Spalten: Der Anfang steht links, jeder andere eine Spalte hinter dem Schritt, über den man ihn zuerst erreicht;
 * Unerreichbares kommt ans Ende.
 * @param {Array<{id: string, initial?: boolean}>} steps
 * @param {Array<{from: string, to: string}>} transitions
 * @returns {{nodes: Map<string, {x: number, y: number, column: number, row: number}>, edges: Array<{index: number, path: string, x: number, y: number}>, width: number, height: number}}
 */
export function layout(steps, transitions) {
  const column = new Map();
  const queue = steps.filter(s => s.initial).slice(0, 1).map(s => s.id);
  for (const id of queue) column.set(id, 0);
  while (queue.length) {
    const id = queue.shift();
    for (const x of transitions) if (x.from === id && !column.has(x.to) && steps.some(s => s.id === x.to)) { column.set(x.to, column.get(id) + 1); queue.push(x.to); }
  }
  const last = Math.max(-1, ...column.values());
  for (const s of steps) if (!column.has(s.id)) column.set(s.id, last + 1);
  const used = new Map();
  const nodes = new Map();
  for (const s of steps) {
    const c = column.get(s.id);
    const row = used.get(c) || 0;
    used.set(c, row + 1);
    nodes.set(s.id, { column: c, row, x: 0, y: 0 });
  }
  const rows = Math.max(1, ...used.values());
  const step = BOX.height + BOX.gapY;
  // Bögen zurück laufen unter den Kästen; je weiter, desto tiefer.
  const back = transitions.filter(x => nodes.has(x.from) && nodes.has(x.to) && nodes.get(x.to).column <= nodes.get(x.from).column).length;
  const jumps = transitions.filter(x => nodes.has(x.from) && nodes.has(x.to) && nodes.get(x.to).column > nodes.get(x.from).column + 1).length;
  const top = BOX.pad + jumps * 30;
  for (const n of nodes.values()) {
    n.x = BOX.pad + n.column * (BOX.width + BOX.gapX);
    n.y = top + n.row * step + (rows - (used.get(n.column) || 1)) * step / 2;
  }
  const floor = top + rows * step - BOX.gapY;
  let below = 0;
  let above = 0;
  const outs = new Map();
  const slot = (id, side) => { const k = id + side; const n = outs.get(k) || 0; outs.set(k, n + 1); return n; };
  const edges = [];
  transitions.forEach((x, index) => {
    const a = nodes.get(x.from);
    const b = nodes.get(x.to);
    if (!a || !b || a === b) return;
    const { width: w, height: hgt } = BOX;
    if (b.column === a.column + 1) {
      const [x1, y1, x2, y2] = [a.x + w, a.y + hgt / 2 - 8, b.x, b.y + hgt / 2 - 8];
      const mid = (x1 + x2) / 2;
      edges.push({ index, path: `M${x1} ${y1} C${mid} ${y1} ${mid} ${y2} ${x2} ${y2}`, x: mid, y: (y1 + y2) / 2 });
    } else if (b.column > a.column) {
      const y = top - 14 - above++ * 30;
      const [x1, x2] = [a.x + w * 0.7, b.x + w * 0.3];
      edges.push({ index, path: `M${x1} ${a.y} L${x1} ${y + 10} Q${x1} ${y} ${x1 + 10} ${y} L${x2 - 10} ${y} Q${x2} ${y} ${x2} ${y + 10} L${x2} ${b.y}`, x: (x1 + x2) / 2, y });
    } else {
      const y = floor + 26 + below++ * 34;
      const x1 = a.x + w * 0.5 + 14 * slot(x.from, 'out');
      const x2 = b.x + w * 0.3 + 18 * slot(x.to, 'in');
      const turn = x1 > x2 ? -10 : 10;
      edges.push({ index, path: `M${x1} ${a.y + hgt} L${x1} ${y - 10} Q${x1} ${y} ${x1 + turn} ${y} L${x2 - turn} ${y} Q${x2} ${y} ${x2} ${y - 10} L${x2} ${b.y + hgt}`, x: (x1 + x2) / 2, y });
    }
  });
  const columns = Math.max(0, ...[...nodes.values()].map(n => n.column)) + 1;
  return { nodes, edges, width: BOX.pad * 2 + columns * BOX.width + (columns - 1) * BOX.gapX, height: floor + BOX.pad + (back ? back * 34 + 12 : 0) };
}

/**
 * Was vor dem Speichern noch fehlt, als Liste zum Anklicken. Dieselben Regeln prüft der Server.
 * @param {{steps: object[], transitions: object[]}} draft
 * @returns {Array<{key: string, step?: string, transition?: number}>}
 */
export function problems({ steps, transitions }) {
  const out = [];
  const names = new Map();
  for (const s of steps) {
    const key = s.name.trim().toLowerCase();
    if (!key) out.push({ key: 'approval.check.nameMissing', step: s.id });
    else if (names.has(key)) out.push({ key: 'approval.check.stepName', step: s.id });
    names.set(key, s.id);
    if (s.notify === 'list' && !s.recipients.length && !s.recipientsOpen) out.push({ key: 'approval.check.recipients', step: s.id });
  }
  const start = steps.find(s => s.initial);
  if (!start) out.push({ key: 'approval.check.initial' });
  if (!steps.some(s => s.status === 'published')) out.push({ key: 'approval.check.published' });
  const pairs = new Set();
  transitions.forEach((x, i) => {
    if (!steps.some(s => s.id === x.from) || !steps.some(s => s.id === x.to)) out.push({ key: 'approval.check.transitionStep', transition: i });
    else if (x.from === x.to) out.push({ key: 'approval.check.transitionSelf', transition: i });
    else if (pairs.has(x.from + '>' + x.to)) out.push({ key: 'approval.check.transitionTwice', transition: i });
    pairs.add(x.from + '>' + x.to);
    if (!x.name.trim()) out.push({ key: 'approval.check.nameMissing', transition: i });
    if (!x.roleIds.length) out.push({ key: 'approval.check.roles', transition: i });
  });
  if (start) {
    const reached = new Set([start.id]);
    for (const id of reached) for (const x of transitions) if (x.from === id) reached.add(x.to);
    for (const s of steps) if (!reached.has(s.id)) out.push({ key: 'approval.check.unreachable', step: s.id });
  }
  for (const s of steps) if (s.status === 'locked' && !transitions.some(x => x.from === s.id)) out.push({ key: 'approval.check.deadEnd', step: s.id });
  return out;
}

/** Feld aus einer Antwort des Servers („steps.2.name“) → Schritt oder Übergang. */
export function placeOf(field, draft) {
  const m = /^(steps|transitions)\.(\d+)/.exec(field);
  if (!m) return {};
  return m[1] === 'steps' ? { step: draft.steps[Number(m[2])]?.id } : { transition: Number(m[2]) };
}

/** Vorläufige Kennung eines neuen Schritts. */
export function newStepId(steps) {
  let n = steps.length + 1;
  while (steps.some(s => s.id === 'new' + n)) n++;
  return 'new' + n;
}
