// SPDX-License-Identifier: MIT
// Eine Datei der Ablage: Vorschau mit Werten, Eigenschaften, Revisionen, Verlauf. Als Detailbereich neben der Liste und als eigene Seite.

import { t, h, add, replace, has, api, can, seg, live, ago, breadcrumb, button, chip, debounce, emptyState, errorNotice, fmt, form, formatPicks, isAbort, kv, loading, menu, notice, pageHeader, person, preview, tabs, toast } from '../kit.js';
import { ROOT, fileChips, fileHref, folderHref, hasPreview, kindIcon, labelSize, loadFolders, previewUrl, problemNotice, STEP_TONE, stateName } from '../library.js';
import { getFilePanels } from '../registry.js';
import { withLabels } from '../printing-input.js';
import { usageList } from '../usage.js';
import { reportDialog } from './library-report.js';
import { checkIn, checkOut, downloadFile, editFile, fileMenu, moduleActions, rollback } from './library-actions.js';

const url = (id, rest = '') => '/library/files/' + seg(id) + rest;
const PREVIEW = 1400;

// ---------- Vorschau mit Werten ----------

const FIELD = { number: 'text', currency: 'text', integer: 'text', counter: 'text', date: 'text', time: 'text' };

/** Eingaben einer Vorlage als Formularfelder; Namen aus der Vorlage können alles sein, deshalb laufende Nummern. */
const inputFields = (inputs) => inputs.map((x, i) => ({
  name: 'v' + i, field: 'values.' + x.name, type: x.choices.length && x.choicesOnly ? 'select' : x.multiline ? 'textarea' : FIELD[x.type] || 'text', text: x.label, helpText: x.description, optional: true, hideOptional: true, rows: 2,
  maxLength: x.maxLength || undefined, mono: ['number', 'integer', 'counter'].includes(x.type), options: x.choices.map(c => ({ value: c, text: c })), example: x.default || undefined,
}));

/**
 * Vorschau einer Datei mit Etikettwahl, Eingaben und Befunden.
 * @param {object} ctx
 * @param {{height?: string}} o
 * @returns {HTMLElement & {show: (file: object, revision?: string|null) => void}}
 */
export function filePreview(ctx, o = {}) {
  const picture = preview({ alt: '', height: o.height });
  const bar = h('div', { class: 'row file-revision', hidden: true });
  const which = h('div', { class: 'file-labels' });
  const values = h('div');
  const issues = h('div', { class: 'stack', 'aria-live': 'polite' });
  const root = /** @type {any} */ (h('div', { class: 'stack file-preview' }, bar, which, picture, values, issues));
  ctx.onDispose(picture.dispose);
  let file = null;
  let revision = null;
  let label = 0;
  let sheet = null;
  let fields = null;
  let ctrl = null;
  let shown = null;

  const entered = () => { const v = fields?.raw() || {}; return Object.fromEntries(sheet.inputs.map((x, i) => [x.name, String(v['v' + i] ?? '')]).filter(([, x]) => x !== '')); };

  /** Bild holen: ohne eigene Werte über die Adresse, damit der Browser es behalten kann. */
  async function image() {
    ctrl?.abort();
    ctrl = new AbortController();
    const { signal } = ctrl;
    try {
      const mine = fields?.isDirty() ? entered() : null;
      const blob = mine ? await api.blob(url(file.id, '/preview'), { method: 'POST', body: { values: mine, revision, label, size: PREVIEW }, signal })
        : await api.blob(previewUrl(file, { size: PREVIEW, revision: revision || undefined, label: label || undefined, v: undefined }), { signal });
      if (signal.aborted) return;
      picture.setSource(blob);
      fields?.setErrors({ fields: {} });
      drawIssues();
    } catch (e) {
      if (isAbort(e) || signal.aborted) return;
      e.fields = withLabels(e.fields, sheet?.inputs || []);
      const rest = fields ? fields.setErrors(e) : null;
      if (!rest || rest.length || !Object.keys(e.fields || {}).length) { picture.setMessage(h('span', { class: 'muted' }, t('ui.preview.failed'))); if (!sheet?.issues.length) replace(issues, problemNotice(e, image)); }
    }
  }
  const later = debounce(image, 400);
  ctx.onDispose(() => { later.cancel(); ctrl?.abort(); });

  function drawIssues() {
    const list = sheet?.issues || [];
    const by = (severities) => list.filter(x => severities.includes(x.severity));
    const block = (kind, title, some) => (some.length ? notice(kind, [h('strong', {}, title), h('ul', { class: 'result-list' }, some.map(x => h('li', {}, t(x.key, x.args))))]) : null);
    replace(issues, block('error', t('library.issues.error'), by(['blocked', 'error'])), block('warning', t('library.issues.warning'), by(['warning', 'info'])));
  }

  function drawSheet() {
    replace(which, sheet.labels.length > 1 ? form({ compact: true, values: { label }, fields: [{ name: 'label', type: 'select', label: 'library.label', options: sheet.labels.map((l, i) => ({ value: i, text: l.name + ' – ' + t('library.size', { width: l.width, height: l.height }) })) }], onChange: (_n, v) => { label = Number(v.label); image(); } }) : null);
    fields = null;
    if (!sheet.inputs.length) { replace(values); return; }
    const start = Object.fromEntries(sheet.inputs.map((x, i) => ['v' + i, x.example ?? x.default ?? '']));
    const kept = shown?.id === file.id ? shown.values : null;
    fields = form({ compact: true, columns: 2, values: start, fields: inputFields(sheet.inputs), onChange: () => { if (shown) shown.values = fields.raw(); later(); } });
    if (kept) fields.setRaw(kept);
    // Werte für die Vorschau sind keine Eingaben, die verloren gehen könnten
    replace(values, h('details', { class: 'file-values', open: !!kept || o.open }, h('summary', {}, t('library.values.title', { count: sheet.inputs.length })), h('div', { class: 'stack' }, fields,
      h('div', { class: 'row' }, button({ label: 'library.values.reset', icon: 'undo', size: 'small', kind: 'quiet', onClick: () => { fields.reset(); if (shown) shown.values = null; image(); } }), sheet.exampleFile ? h('span', { class: 'muted small' }, t('library.values.from', { name: sheet.exampleFile })) : null))));
  }

  root.show = async (f, number = null) => {
    if (shown?.id !== f.id) { shown = { id: f.id, values: null }; label = 0; }
    file = f;
    revision = number && number !== f.revision ? number : null;
    picture.querySelector('img').alt = t('library.previewOf', { name: f.name });
    picture.querySelector('.pv-stage').setAttribute('aria-label', t('library.previewOf', { name: f.name }));
    bar.hidden = !revision;
    replace(bar, revision ? [chip(t('library.revision', { number: revision }), { tone: 'warning', icon: 'history' }), button({ label: 'library.showLatest', size: 'small', kind: 'quiet', onClick: () => root.show(file) })] : null);
    if (!hasPreview(f)) { picture.hidden = true; replace(issues, emptyState({ icon: 'file', title: t('library.noPreview'), compact: true })); replace(which); replace(values); return; }
    picture.hidden = false;
    sheet = null;
    if (f.kind === 'template') {
      try { sheet = await api.get(url(f.id, '/template'), { query: { revision: revision || undefined }, signal: ctx.signal, background: true }); } catch (e) { if (isAbort(e)) return; picture.setMessage(h('span', { class: 'muted' }, t('ui.preview.failed'))); replace(issues, problemNotice(e)); return; }
      if (file !== f) return;
      if (label >= sheet.labels.length) label = 0;
      drawSheet();
      drawIssues();
      if (!sheet.labels.length) { picture.setMessage(h('span', { class: 'muted' }, t('ui.preview.failed'))); return; }
    } else { fields = null; replace(which); replace(values); replace(issues); }
    await image();
  };
  return root;
}

// ---------- Eigenschaften, Revisionen, Verlauf ----------

function properties(file, ctx, small) {
  const place = file.path.slice(0, Math.max(0, file.path.length - file.name.length - 1));
  return h('div', { class: 'stack' },
    file.description ? h('p', { class: 'file-text' }, file.description) : null,
    kv([
      [t('library.field.folder'), h('a', { href: folderHref(file.folderId) }, place || t('library.root'))],
      [t('library.field.kind'), h('span', { class: 'row' }, kindIcon(file.kind, { size: 16 }), t('library.kind.' + file.kind))],
      [t('library.field.labelSize'), labelSize(file)], [t('library.field.size'), fmt.bytes(file.size)],
      [t('library.field.revision'), t('library.revisionOf', { number: file.revision, count: file.revisionCount })],
      file.state ? [t('library.field.published'), file.publishedRevision || t('library.notPublished')] : null,
      file.checkedOut ? [t('library.field.checkedOut'), h('span', { class: 'row' }, person(file.checkedOut.by), h('span', { class: 'muted' }, ago(file.checkedOut.since)))] : null,
      [t('library.field.updated'), h('span', { class: 'row' }, person(file.updatedBy), h('span', { class: 'muted' }, ago(file.updatedAt)))],
      [t('library.field.created'), h('span', { class: 'row' }, person(file.createdBy), h('span', { class: 'muted' }, ago(file.createdAt)))],
      [t('library.field.comment'), file.comment],
      [t('library.field.tags'), file.tags.length ? h('span', { class: 'chips' }, file.tags.map(x => chip(x, { onClick: () => ctx.navigate('#/vorlagen?folder=' + ROOT + '&tag=' + encodeURIComponent(formatPicks([{ value: x }]))) }))) : null],
      small ? null : [t('library.field.checksum'), h('span', { class: 'hash' }, file.contentSha256), { mono: true, copy: file.contentSha256 }],
    ], { skipEmpty: true }),
    file.actions.edit ? null : h('div', {}, button({ label: 'library.editFile', icon: 'edit', size: 'small', onClick: () => editFile(file) })),
    small ? null : h('section', {}, h('h3', { class: 'section-label' }, t('ui.usage.title')), usageList(ctx, '/library', { fileIds: [file.id] })));
}

async function revisions(file, ctx, showRevision) {
  const { items } = await api.get(url(file.id, '/revisions'), { signal: ctx.signal, background: true });
  const compare = (from, to) => ctx.navigate('#/vorlagen/vergleich/' + seg(file.id) + '?from=' + encodeURIComponent(from) + '&to=' + encodeURIComponent(to));
  const origin = (r) => t('library.origin.' + r.origin, { source: r.source || '' });
  return h('div', { class: 'stack' },
    items.length > 1 && file.kind !== 'other' && file.kind !== 'font' && file.kind !== 'data' ? h('div', {}, button({ label: 'library.action.compareLast', icon: 'layers', size: 'small', onClick: () => compare(items[1].number, items[0].number) })) : null,
    h('ol', { class: 'revisions' }, items.map((r) => {
      const more = button({ icon: 'more', title: 'ui.table.moreActions', size: 'small', kind: 'ghost', attrs: { 'aria-haspopup': 'menu' } });
      more.addEventListener('click', () => menu(more, [
        hasPreview(file) ? { label: 'library.action.show', icon: 'eye', onClick: () => showRevision(r.number) } : null,
        { label: 'library.action.download', icon: 'download', onClick: () => downloadFile(file, r.number) },
        file.kind === 'template' ? { label: 'library.report.action', icon: 'report', onClick: () => reportDialog([file], null, r.number) } : null,
        r.latest ? null : { label: 'library.action.compareLatest', icon: 'layers', onClick: () => compare(r.number, items[0].number), disabled: !['template', 'image'].includes(file.kind) },
        r.latest || file.actions.rollback ? null : { label: 'library.action.rollback', icon: 'undo', onClick: () => rollback(file, r.number) },
      ].filter(Boolean)));
      return h('li', {},
        h('div', { class: 'revision-head' }, h('strong', { class: 'revision-number' }, r.number), r.latest ? chip(t('library.latest'), { tone: 'accent' }) : null, r.published && r.state ? chip(t('library.published'), { tone: 'good', icon: 'check' }) : null, r.state && !r.published ? chip(stateName(r.state), { tone: STEP_TONE[r.state.status] }) : null, h('span', { class: 'grow' }), more),
        r.comment ? h('p', { class: 'file-text' }, r.comment) : null,
        h('p', { class: 'muted small' }, [r.createdBy?.name, origin(r), r.saves > 1 ? t('library.revision.saves', { count: r.saves }) : null, fmt.bytes(r.size)].filter(Boolean).join(' · '), ' · ', ago(r.createdAt)));
    })));
}

async function history(file, ctx) {
  const { items } = await api.get(url(file.id, '/history'), { signal: ctx.signal, background: true });
  if (!items.length) return emptyState({ icon: 'history', title: t('ui.table.empty'), compact: true });
  const say = (e) => (has('audit.action.' + e.action) ? t('audit.action.' + e.action) : e.action);
  const detail = (d) => [d?.revision ? t('library.revision', { number: d.revision }) : null, d?.path || null, d?.comment || null].filter(Boolean).join(' · ');
  return h('ul', { class: 'feed' }, items.map(e => h('li', {}, h('span', { class: 'feed-text' }, h('strong', {}, say(e)), detail(e.details) ? h('span', { class: 'muted' }, ' ' + detail(e.details)) : null), h('span', { class: 'muted small' }, e.by.name, ' · ', ago(e.at)))));
}

/** Reiter, die erst beim Öffnen laden. draw(id) liefert den Inhalt. */
function lazyTabs(items, active, label, draw, onChange) {
  const body = h('div', { class: 'tab-body' });
  let run = 0;
  let current = active;
  async function show(id, quiet) {
    current = id;
    const mine = ++run;
    if (!quiet) replace(body, loading());
    try { const el = await draw(id); if (mine === run) replace(body, el); } catch (e) { if (!isAbort(e) && mine === run) replace(body, errorNotice(e, () => show(id))); }
  }
  const bar = tabs({ items, active, label, onChange: (id) => { onChange?.(id); show(id); } });
  return { bar, body, show, refresh: () => show(current, true), select: (id) => { bar.select(id); show(id); } };
}

const TAB = { preview: { label: 'library.tab.preview', icon: 'eye' }, properties: { label: 'library.tab.properties', icon: 'info' }, revisions: { label: 'library.tab.revisions', icon: 'layers' }, history: { label: 'library.tab.history', icon: 'history' } };
/** Zusätze anderer Module: Reiter oder, mit bar, Leisten über der Vorschau. */
const filePanels = (file, bar) => getFilePanels().filter(p => !!p.bar === bar && can(p.permission) && (!p.visible || p.visible(file)));
const panelTabs = (file, plain) => filePanels(file, false).map(p => ({ id: p.id, label: p.label, icon: plain ? undefined : p.icon }));
/** Inhalt eines solchen Reiters oder null, wenn es keiner ist. */
async function panelBody(id, ctx, file) {
  const panel = filePanels(file, false).find(p => p.id === id);
  if (!panel) return null;
  const el = h('div', { class: 'stack' });
  await panel.render(el, ctx, file);
  return el;
}
/** Zeichnet die Leisten; jede in ihr eigenes Element, damit ein Fehler die anderen nicht mitnimmt. */
async function drawBars(host, ctx, file) {
  const list = filePanels(file, true);
  while (host.children.length < list.length) add(host, h('div'));
  await Promise.all(list.map(async (p, i) => {
    const el = /** @type {HTMLElement} */ (host.children[i]);
    try { await p.render(el, ctx, file); } catch (e) { if (!isAbort(e)) replace(el, errorNotice(e, () => drawBars(host, ctx, file))); }
  }));
}
const tabItems = (ids, plain) => ids.map(id => ({ id, ...TAB[id], ...(plain ? { icon: undefined } : {}) }));

/** Die wichtigsten Knöpfe je Zustand: anderer Module, Einchecken oder Auschecken. */
function mainButtons(file, small) {
  const size = small ? 'small' : undefined;
  return [
    ...moduleActions(file, true).map(({ quiet, ...a }) => button({ ...a, kind: quiet ? undefined : 'primary', size })),
    !file.actions.checkIn ? button({ label: 'library.action.checkIn', icon: 'upload', size, onClick: () => checkIn(file) }) : !file.actions.checkOut && !file.checkedOut ? button({ label: 'library.action.checkOut', icon: 'lock', size, onClick: () => checkOut(file) }) : null,
    file.actions.read ? null : button({ label: small ? undefined : 'library.action.download', title: small ? 'library.action.download' : undefined, icon: 'download', size, onClick: () => downloadFile(file) }),
  ].filter(Boolean);
}
function moreMenu(file, small) {
  const more = button({ icon: 'more', title: 'ui.table.moreActions', size: small ? 'small' : undefined, attrs: { 'aria-haspopup': 'menu' } });
  more.addEventListener('click', () => menu(more, fileMenu(file, { rights: file.rights })));
  return more;
}

/**
 * Detailbereich neben der Liste.
 * @param {object} ctx
 * @param {object} view split() der Seite
 * @returns {{open: (id: string, focus?: boolean) => Promise<void>, id: () => string|null, closed: () => void}}
 */
export function fileDetail(ctx, view) {
  let file = null;
  let tab = 'preview';
  let wanted = null;
  let parts = null;
  async function load(id, focus) {
    wanted = id;
    let f;
    try { f = await api.get(url(id), { signal: ctx.signal, background: file?.id === id }); } catch (e) {
      if (isAbort(e) || wanted !== id) return;
      if (e.status === 404 && file?.id === id) { view.hide(); return; }
      view.show({ title: t('library.file'), body: errorNotice(e, () => load(id, focus)), focus });
      return;
    }
    if (wanted !== id) return;
    const same = file?.id === id && view.isOpen();
    if (same) drawBars(parts.bars, ctx, f);
    if (same && f.version === file.version && f.revisionId === file.revisionId && f.state?.stepId === file.state?.stepId) { file = f; parts.head(); return; }
    file = f;
    if (same) { parts.head(); parts.tabs.refresh(); return; }
    const picture = filePreview(ctx, { height: '230px' });
    const top = h('div', { class: 'file-top' });
    const own = panelTabs(f, true);
    if (tab !== 'preview' && !TAB[tab] && !own.some(x => x.id === tab)) tab = 'preview';
    const list = lazyTabs([...tabItems(['preview', 'properties', 'revisions'], true), ...own, ...tabItems(['history'], true)], tab, f.name, async (x) => {
      tab = x;
      if (x === 'preview') { picture.show(file); return picture; }
      if (x === 'properties') return properties(file, ctx, true);
      if (x === 'revisions') return revisions(file, ctx, (n) => { list.select('preview'); picture.show(file, n); });
      return x === 'history' ? history(file, ctx) : panelBody(x, ctx, file);
    });
    const bars = h('div', { class: 'file-bars' });
    const head = () => replace(top, h('div', { class: 'row' }, fileChips(file), h('span', { class: 'muted small' }, [labelSize(file), t('library.revision', { number: file.revision })].filter(Boolean).join(' · '))), h('div', { class: 'row file-buttons' }, mainButtons(file, true), button({ icon: 'external', title: 'library.action.open', size: 'small', onClick: () => ctx.navigate(fileHref(file.id)) }), moreMenu(file, true)));
    parts = { head, tabs: list, bars };
    head();
    drawBars(bars, ctx, f);
    view.show({ title: f.name, body: h('div', { class: 'stack' }, top, bars, list.bar, list.body), focus });
    list.show(tab);
  }
  ctx.onDispose(live.on('library', (d) => {
    if (!file || !view.isOpen() || d?.id !== file.id) return;
    if (d.change === 'trashed') view.hide(); else load(file.id, false);
  }));
  ctx.onDispose(live.onResync(() => { if (file && view.isOpen()) load(file.id, false); }));
  return { open: load, id: () => (view.isOpen() ? wanted : null), closed: () => { file = null; wanted = null; parts = null; } };
}

/** Eigene Seite einer Datei, Ziel für Verweise aus Mails und anderen Programmen. */
export default {
  id: 'library.file', parent: 'library', route: '/vorlagen/datei/:id',
  async render(el, ctx) {
    const path = url(ctx.params.id);
    let [file, folders] = await Promise.all([api.get(path, { signal: ctx.signal }), loadFolders(ctx.signal)]);
    const head = h('div');
    const picture = filePreview(ctx, { height: 'min(56vh, 560px)', open: true });
    const items = [...tabItems(['properties', 'revisions']), ...panelTabs(file), ...tabItems(['history'])];
    const start = items.some(x => x.id === ctx.query.tab) ? ctx.query.tab : 'properties';
    const bars = h('div', { class: 'file-bars' });
    const show = (n) => { ctx.setQuery({ ...ctx.query, revision: n === file.revision ? null : n }); picture.show(file, n); picture.scrollIntoView({ block: 'nearest' }); };
    const list = lazyTabs(items, start, file.name, async (id) => (id === 'properties' ? properties(file, ctx, false) : id === 'revisions' ? revisions(file, ctx, show) : id === 'history' ? history(file, ctx) : panelBody(id, ctx, file)), (id) => ctx.setQuery({ ...ctx.query, tab: id === 'properties' ? null : id }));
    function draw() {
      ctx.title(file.name);
      replace(head, breadcrumb([...folders.chain(file.folderId).map(f => ({ text: f.name, href: folderHref(f.id) })), { text: file.name }]),
        pageHeader({ title: file.name, icon: { template: 'template', image: 'image', font: 'font', data: 'table' }[file.kind] || 'file', subtitle: h('span', { class: 'row' }, t('library.revision', { number: file.revision }), labelSize(file) ? h('span', {}, labelSize(file)) : null, fileChips(file)), actions: [...mainButtons(file, false), moreMenu(file, false)] }));
    }
    const refresh = async () => {
      try {
        const f = await api.get(path, { signal: ctx.signal, background: true });
        const changed = f.revisionId !== file.revisionId;
        if (f.folderId !== file.folderId) folders = await loadFolders(ctx.signal);
        file = f;
        draw();
        drawBars(bars, ctx, file);
        list.refresh();
        if (changed) picture.show(file, ctx.query.revision);
      } catch (e) { if (e.status === 404) ctx.missing(); else if (!isAbort(e)) toast(e); }
    };
    ctx.onDispose(live.on('library', (d) => { if (d?.type === 'folder' && d.change !== 'created') refresh(); else if (d?.id === file.id) { if (d.change === 'trashed') ctx.missing(); else refresh(); } }));
    ctx.onDispose(live.onResync(refresh));
    draw();
    drawBars(bars, ctx, file);
    el.append(head, bars, h('div', { class: 'file-page' }, h('section', { class: 'card', 'aria-label': t('library.tab.preview') }, picture), h('section', { class: 'card' }, list.bar, list.body)));
    list.show(start);
    picture.show(file, ctx.query.revision || null);
  },
};
