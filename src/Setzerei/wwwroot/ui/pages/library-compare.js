// SPDX-License-Identifier: MIT
// Vergleich zweier Revisionen einer Datei oder zweier Dateien: Druckbilder nebeneinander oder übereinander, Liste der Änderungen.

import { t, h, replace, api, seg, breadcrumb, button, chip, emptyState, errorText, fmt, form, isAbort, loading, notice, pageHeader, preview, statusDot, table } from '../kit.js';
import { changePlace, changeValue } from '../label-change.js';
import { fileHref, folderHref, loadFolders, pickFile, problemNotice } from '../library.js';

const MODES = ['both', 'difference', 'before', 'after'];
const TONE = { added: 'good', removed: 'critical', changed: 'warning' };
const picture = (data) => (data ? new Blob([Uint8Array.from(atob(data), c => c.charCodeAt(0))], { type: 'image/png' }) : null);

/**
 * Vergleich zweier Fassungen: Druckbilder mit Umschalter und Liste der Änderungen.
 * @param {object} ctx Seite
 * @param {{file: object, mode?: string, onMode?: (mode: string) => void, height?: string}} o height: Höhe eines Bildes neben dem anderen
 * @returns {HTMLElement & {load: (sides: {from: string, to: string, other?: string}) => Promise<void>, mode: () => string}} other: zweite Datei
 */
export function comparison(ctx, o) {
  const { file } = o;
  let mode = MODES.includes(o.mode) ? o.mode : 'both';
  let label = 0;
  let labels = null;
  let sides = null;
  let result = null;
  let ctrl = null;
  let views = [];
  const body = /** @type {any} */ (h('div', { class: 'stack', 'aria-live': 'polite' }));

  function images() {
    for (const v of views) v.dispose();
    views = [];
    const i = result.images;
    if (!i) return result.imageProblem ? notice('warning', t('library.compare.noImages', { reason: errorText(result.imageProblem) })) : null;
    const show = (title, data, height = o.height || '340px') => {
      const v = preview({ alt: title, src: picture(data), height });
      views.push(v);
      return h('figure', { class: 'compare-figure' }, h('figcaption', {}, title), v);
    };
    const has = i.difference != null;
    const shown = !has && mode === 'difference' ? 'both' : mode;
    const before = t('library.compare.before', { revision: result.from });
    const after = t('library.compare.after', { revision: result.to });
    return h('section', { class: 'card' },
      h('div', { class: 'card-head' }, h('h2', { class: 'card-title' }, t('library.compare.image')), h('div', { class: 'segmented', role: 'group', 'aria-label': t('library.compare.view') },
        MODES.filter(m => has || m !== 'difference').map(m => button({ label: 'library.compare.mode.' + m, size: 'small', kind: 'quiet', pressed: m === shown, focus: 'mode:' + m, onClick: () => { mode = m; o.onMode?.(m); draw(); /** @type {HTMLElement} */ (body.querySelector('[data-focus="mode:' + m + '"]'))?.focus(); } })))),
      labels.length > 1 ? form({ compact: true, values: { label }, fields: [{ name: 'label', type: 'select', label: 'library.label', options: labels.map((l, n) => ({ value: n, text: l.name })) }], onChange: (_n, v) => { label = Number(v.label); body.load(sides); } }) : null,
      shown === 'both' ? h('div', { class: 'compare-both' }, show(before, i.before), show(after, i.after)) : show(shown === 'difference' ? t('library.compare.mode.difference') : shown === 'before' ? before : after, i[shown], 'min(60vh, 560px)'),
      has ? h('p', { class: 'compare-legend small' }, statusDot('critical', t('library.compare.removed', { count: i.removed })), statusDot('good', t('library.compare.added', { count: i.added }))) : null);
  }
  function draw() {
    const changes = result.changes;
    replace(body,
      result.same ? notice('success', t('library.compare.same')) : null,
      images(),
      file.kind !== 'template' || result.same ? null : h('section', { class: 'card' }, h('div', { class: 'card-head' }, h('h2', { class: 'card-title' }, t('library.compare.changes', { count: changes.length }))),
        result.truncated ? notice('info', t('library.compare.truncated', { count: changes.length })) : null,
        changes.length ? table({
          rows: changes.map((c, i) => ({ id: i, ...c })), key: (c) => String(c.id), filter: changes.length > 12,
          columns: [
            { key: 'kind', label: 'library.compare.kind', width: 130, render: (c) => chip(t('library.change.' + c.kind), { tone: TONE[c.kind] }), value: (c) => t('library.change.' + c.kind) },
            { key: 'path', label: 'library.compare.path', wrap: true, value: (c) => changePlace(c.path) },
            { key: 'before', label: 'library.compare.from', wrap: true, value: (c) => changeValue(c.before) },
            { key: 'after', label: 'library.compare.to', wrap: true, value: (c) => changeValue(c.after) },
          ],
        }) : emptyState({ icon: 'check', title: t('library.compare.noChanges'), compact: true })));
  }
  body.mode = () => mode;
  body.load = async (next) => {
    sides = next;
    ctrl?.abort();
    ctrl = new AbortController();
    const { signal } = ctrl;
    replace(body, loading(t('library.compare.running')));
    try {
      labels ??= file.kind === 'template' ? (await api.get('/library/files/' + seg(file.id) + '/template', { query: { revision: next.from }, signal: ctx.signal }).catch(() => null))?.labels || [] : [];
      const r = await api.get('/library/files/' + seg(file.id) + '/compare', { query: { from: next.from, to: next.to, label, other: next.other }, signal });
      if (signal.aborted) return;
      result = r;
      draw();
    } catch (e) { if (!isAbort(e)) replace(body, problemNotice(e, () => body.load(next))); }
  };
  ctx.onDispose(() => { ctrl?.abort(); for (const v of views) v.dispose(); });
  return body;
}

export default {
  id: 'library.compare', parent: 'library', route: '/vorlagen/vergleich/:id',
  async render(el, ctx) {
    const base = '/library/files/';
    const { id } = ctx.params;
    const [file, folders] = await Promise.all([api.get(base + seg(id), { signal: ctx.signal }), loadFolders(ctx.signal)]);
    let other = ctx.query.other && ctx.query.other !== id ? await api.get(base + seg(ctx.query.other), { signal: ctx.signal }) : null;
    const [own, foreign] = await Promise.all([id, other?.id].map(x => (x ? api.get(base + seg(x) + '/revisions', { signal: ctx.signal }).then(r => r.items) : null)));
    const right = foreign || own;
    const known = (list, number) => list.some(r => r.number === number);
    let from = known(own, ctx.query.from) ? ctx.query.from : (other ? own[0] : own[1] || own[0]).number;
    let to = known(right, ctx.query.to) ? ctx.query.to : right[0].number;
    ctx.title(t('library.compare.title'));

    const picks = h('div', { class: 'compare-picks' });
    const body = comparison(ctx, { file, mode: ctx.query.view, onMode: () => save() });
    const save = () => ctx.setQuery({ other: other?.id, from, to, view: body.mode() === 'both' ? null : body.mode() });
    const load = () => body.load({ from, to, other: other?.id });
    const option = (r) => ({ value: r.number, text: [r.number, r.comment ? (r.comment.length > 60 ? r.comment.slice(0, 60) + '…' : r.comment) : r.createdBy?.name, fmt.date(r.createdAt)].filter(Boolean).join(' · ') });
    const side = (key, f, list, value, set) => h('div', { class: 'compare-side' }, h('span', { class: 'section-label' }, t(key)), h('a', { href: fileHref(f.id), class: 'compare-name' }, f.name),
      form({ compact: true, values: { revision: value }, fields: [{ name: 'revision', type: 'select', label: 'library.field.revision', options: list.map(option) }], onChange: (_n, v) => { set(v.revision); save(); load(); } }));

    function drawPicks() {
      replace(picks, side('library.compare.from', file, own, from, (v) => { from = v; }),
        button({ icon: 'swap', title: 'library.compare.swap', kind: 'ghost', onClick: swap, focus: 'swap' }),
        side('library.compare.to', other || file, right, to, (v) => { to = v; }));
    }
    /** Seiten tauschen. Bei zwei Dateien wechselt auch die Adresse. */
    function swap() {
      if (!other) { [from, to] = [to, from]; save(); drawPicks(); load(); return; }
      ctx.navigate('#/vorlagen/vergleich/' + seg(other.id) + '?other=' + seg(id) + '&from=' + encodeURIComponent(to) + '&to=' + encodeURIComponent(from));
    }
    async function withOther() {
      const f = await pickFile({ title: t('library.compare.pick'), confirmLabel: 'library.action.compare', kinds: [file.kind], folderId: file.folderId, exclude: file.id });
      if (f) ctx.navigate('#/vorlagen/vergleich/' + seg(id) + '?other=' + seg(f.id) + '&from=' + encodeURIComponent(from));
    }

    drawPicks();
    el.append(breadcrumb([...folders.chain(file.folderId).map(f => ({ text: f.name, href: folderHref(f.id) })), { text: file.name, href: fileHref(id) }, { text: t('library.compare.title') }]),
      pageHeader({ title: t('library.compare.title'), icon: 'layers', actions: ['template', 'image'].includes(file.kind) ? [{ label: 'library.compare.other', icon: 'file', onClick: withOther }, ...(other ? [{ label: 'library.compare.ownRevisions', onClick: () => ctx.navigate('#/vorlagen/vergleich/' + seg(id)) }] : [])] : [] }),
      h('div', { class: 'stack compare' }, h('div', { class: 'card' }, picks), body));
    load();
  },
};
