// SPDX-License-Identifier: MIT
// Übernahme von Beständen: Ordner mit Vorlagen, Bildern und Daten, Einstellungen von Plakette oder ein Archiv der Ablage. Erst prüfen, dann übernehmen.

import {
  t, h, add, replace, api, seg, ago, announce, breadcrumb, button, card, chip, confirm, dataList, debounce, dialog, download, errorNotice, errorText, fileDrop, fmt, form, icon, isAbort, keepFocus, kv, live, loading, notice, pageHeader, progress,
  registerCommand, registerSearch, setBusy, stat, statusDot, toast, tree, upload,
} from '../kit.js';
import { fileHref, folderHref } from '../library.js';
import { asArchive } from '../exchange-files.js';
import { throwRest } from './security-users.js';
import { errorNote, folderNames, pathText, targetField } from './exchange-common.js';

const LIST = '/vorlagen/uebernahmen';
const importHref = (id) => '#' + LIST + '/' + seg(id);
const STATE_DOT = { collecting: 'unknown', checking: 'busy', ready: 'warning', running: 'busy', done: 'good', partial: 'warning', failed: 'critical', canceled: 'off' };
const SEVERITY = { ok: 'good', info: 'unknown', warning: 'warning', error: 'critical' };
const PARALLEL = 3;

const importState = (i) => statusDot(STATE_DOT[i.state], t(i.canceling ? 'exchange.run.canceling' : 'exchange.import.state.' + i.state), { title: i.error ? errorText(i.error) : undefined });
const today = () => t('exchange.import.defaultName', { date: fmt.date(new Date()) });

registerCommand({ id: 'exchange.import', label: 'exchange.import.start', icon: 'package', permission: 'library.import', run: () => { location.hash = '#' + LIST + '?neu=1'; } });

registerSearch({
  id: 'exchange.imports', order: 81, label: 'ui.nav.imports', icon: 'package', permission: 'library.import',
  search: async (q, signal) => (await api.get('/imports', { query: { q, limit: 5 }, signal, background: true })).items.map(i => ({ title: i.name, sub: t('exchange.import.state.' + i.state), href: importHref(i.id) })),
});

// ---------- Anfangen ----------

/** Wahl eines freigegebenen Ordners auf dem Server oder eines ZIP darin. */
function placeField(roots) {
  return ({ changed }) => {
    let value = null;
    const shown = h('p', { class: 'muted small', role: 'status' });
    const nodes = tree({
      label: t('exchange.import.serverFolder'), maxHeight: '260px', key: (n) => n.root + '|' + n.path, name: (n) => n.name,
      load: async (n) => (n ? (await api.get('/imports/folders/browse', { query: { root: n.root, path: n.path } })).items.map(x => ({ root: n.root, path: x.path, name: x.name, archive: x.archive })) : roots.filter(r => r.reachable).map(r => ({ root: r.path, path: '', name: r.path }))),
      hasChildren: (n) => !n.archive, render: (n) => [icon(n.archive ? 'package' : 'folder', { size: 16 }), h('span', {}, n.name)],
      onSelect: (n) => { value = { root: n.root, path: n.path || null }; shown.textContent = t('exchange.import.chosen', { path: [n.root, n.path].filter(Boolean).join('/') }); changed(); },
    });
    const el = /** @type {any} */ (h('div', { class: 'stack-small' }, nodes, shown));
    el.getValue = () => value;
    el.setValue = () => {};
    return el;
  };
}

async function begin(ctx) {
  try {
    const [names, roots] = await Promise.all([folderNames(ctx.signal), api.get('/imports/folders', { signal: ctx.signal }).then(r => r.items)]);
    const usable = roots.some(r => r.reachable);
    const f = form({
      values: { way: 'upload', name: today(), targetFolderId: null }, fields: [
        { name: 'way', type: 'radio', cards: true, label: 'exchange.import.way', options: [
          { value: 'upload', label: 'exchange.import.way.upload', help: 'exchange.import.way.uploadHelp', icon: 'upload' },
          { value: 'folder', label: 'exchange.import.way.folder', help: usable ? 'exchange.import.way.folderHelp' : 'exchange.import.way.folderNone', icon: 'monitor', disabled: !usable }] },
        { name: 'place', type: 'custom', label: 'exchange.import.serverFolder', visibleIf: (v) => v.way === 'folder', control: placeField(roots) },
        { name: 'targetFolderId', type: 'custom', label: 'exchange.import.target', optional: true, hideOptional: true, help: 'exchange.import.targetHelp', control: targetField(names, { right: 'write' }) },
        { name: 'name', type: 'text', label: 'exchange.import.name', maxLength: 200, help: 'exchange.import.nameHelp' },
      ],
    });
    const made = await dialog({
      title: t('exchange.import.start'), icon: 'package', size: 'wide', body: f,
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.next', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        const { way, name, place, targetFolderId } = v.values;
        try { return await api.post('/imports', { way, name, ...(place || {}), options: { targetFolderId } }); } catch (e) { if (e?.fields) e.fields = Object.fromEntries(Object.entries(e.fields).map(([k, x]) => [{ root: 'place', path: 'place' }[k] || k.replace(/^options\./, ''), x])); return throwRest(f, e); }
      } }],
    }).closed;
    if (made) ctx.navigate(importHref(made.id));
  } catch (e) { if (!isAbort(e)) toast(e); }
}

const list = {
  id: 'exchange.imports', route: LIST, nav: { section: 'templates', label: 'ui.nav.imports', icon: 'package', order: 60, permission: 'library.import' },
  render(el, ctx) {
    const start = { label: 'exchange.import.start', icon: 'plus', kind: 'primary', onClick: () => begin(ctx) };
    const imports = dataList({
      id: 'exchange.imports', ctx, path: '/imports', live: 'imports', sort: '-createdAt', href: (i) => importHref(i.id), label: t('ui.nav.imports'),
      columns: [
        { key: 'name', label: 'exchange.import.name', primary: true, sort: true, minWidth: 200 },
        { key: 'state', label: 'security.field.status', sort: true, width: 180, render: importState, hideBelow: 420, under: importState },
        { key: 'done', label: 'exchange.import.items', width: 150, hideBelow: 650, render: (i) => (['done', 'partial', 'running', 'canceled'].includes(i.state) ? t('exchange.run.numbers', { done: i.done, total: i.total }) : i.total ? t('ui.table.rows', { count: i.total }) : null) },
        { key: 'targetPath', label: 'exchange.import.target', width: 200, hideBelow: 950, render: (i) => (i.targetPath == null ? t('exchange.folders.gone') : i.targetPath || t('library.root')) },
        { key: 'createdAt', label: 'exchange.run.started', sort: true, sortDesc: true, width: 150, render: (i) => ago(i.createdAt), hideBelow: 550 },
        { key: 'createdBy', label: 'exchange.import.by', width: 160, render: (i) => i.createdBy?.name, hideBelow: 1100 },
      ],
      filters: [{ name: 'state', type: 'multi', label: 'security.field.status', pinned: true, options: Object.keys(STATE_DOT).map(x => ({ value: x, label: 'exchange.import.state.' + x })) }],
      empty: { icon: 'package', title: t('exchange.import.empty'), text: t('exchange.import.intro'), actions: [start] },
      bulk: [{ id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, confirm: (rows) => ({ title: t('exchange.import.delete'), text: t('exchange.import.deleteText', { count: rows.length }), confirmLabel: 'ui.common.delete' }), run: (ids) => api.post('/imports/bulk', { action: 'delete', ids }) }],
    });
    ctx.onQuery(imports.applyQuery);
    el.append(pageHeader({ title: t('ui.nav.imports'), subtitle: t('exchange.import.intro'), actions: [start] }), imports);
    if (ctx.query.neu) { ctx.setQuery({}); begin(ctx); }
  },
};

// ---------- Eine Übernahme ----------

/** Vorgesehener oder erreichter Stand eines Gegenstands. */
function itemState(i) {
  if (i.state === 'done') return statusDot(i.outcome === 'skipped' ? 'off' : 'good', t('exchange.import.outcome.' + (i.outcome ?? 'added')));
  if (i.state === 'pending') return statusDot(SEVERITY[i.severity], t('exchange.import.severity.' + i.severity));
  return statusDot({ excluded: 'off', refused: 'critical', failed: 'critical' }[i.state], t('exchange.import.itemState.' + i.state), { title: i.error ? errorText(i.error) : undefined });
}
const issueText = (x) => t(x.key, x.args);
const firstIssue = (i) => (i.error ? errorText(i.error) : i.issues.length ? issueText(i.issues[0]) + (i.issues.length > 1 ? ' ' + t('exchange.import.moreIssues', { count: i.issues.length - 1 }) : '') : i.same === false && i.state === 'pending' ? t('exchange.import.exists') : null);

function showEntry(i) {
  dialog({
    title: i.name, icon: { printer: 'printer', variable: 'layers', folder: 'folder' }[i.kind] ?? 'file', size: 'wide', actions: [{ label: 'ui.common.close', value: null }],
    body: h('div', { class: 'stack' }, i.error ? errorNote(i.error) : null,
      i.issues.length ? h('ul', { class: 'issue-list' }, i.issues.map(x => h('li', { class: 'issue-' + x.severity }, icon(x.severity === 'error' ? 'error' : x.severity === 'warning' ? 'alert' : 'info', { size: 16 }), h('span', {}, issueText(x))))) : h('p', { class: 'muted' }, t('exchange.import.noIssues')),
      i.paths.length ? h('section', {}, h('h3', { class: 'section-label' }, t('exchange.import.paths')), h('p', { class: 'muted small' }, t('exchange.import.pathsHelp')), h('ul', { class: 'path-changes' }, i.paths.map(p => h('li', {}, h('span', { class: 'mono' }, p.from), icon('arrowRight', { size: 14 }), h('span', { class: 'mono' }, p.to), p.certain ? null : chip(t('exchange.import.guessed'), { tone: 'warning' }))))) : null,
      kv([[t('exchange.items.kind'), t('exchange.import.kind.' + i.kind)], [t('exchange.item.path'), i.localId && ['file', 'folder'].includes(i.kind) ? h('a', { href: (i.kind === 'file' ? fileHref : folderHref)(i.localId) }, i.path) : i.path], [t('library.field.size'), i.size ? fmt.bytes(i.size) : null], [t('exchange.items.versions'), i.versions ? fmt.integer(i.versions) : null]], { skipEmpty: true })),
  });
}

const optionFields = (names) => [
  { name: 'targetFolderId', type: 'custom', label: 'exchange.import.target', optional: true, hideOptional: true, help: 'exchange.import.targetHelp', control: targetField(names, { right: 'write' }) },
  { name: 'existing', type: 'radio', label: 'exchange.import.existing', options: ['skip', 'revise', 'rename'].map(x => ({ value: x, label: 'exchange.import.existing.' + x, help: 'exchange.import.existing.' + x + '.help' })) },
  { name: 'versions', type: 'bool', label: 'exchange.import.versions', help: 'exchange.import.versionsHelp' },
  { name: 'printers', type: 'bool', label: 'exchange.import.printers', help: 'exchange.import.printersHelp' },
  { name: 'enablePrinters', type: 'bool', label: 'exchange.import.enablePrinters', help: 'exchange.import.enablePrintersHelp', visibleIf: (v) => v.printers },
  { name: 'variables', type: 'bool', label: 'exchange.import.variables', help: 'exchange.import.variablesHelp' },
];

const detail = {
  id: 'exchange.import', parent: 'exchange.imports', route: LIST + '/:id', permission: 'library.import',
  async render(el, ctx) {
    const url = '/imports/' + seg(ctx.params.id);
    let item = await api.get(url, { signal: ctx.signal });
    const names = await folderNames(ctx.signal);
    ctx.title(item.name);
    const head = h('div');
    const body = h('div', { class: 'stack stack-even' });
    const listHost = h('div', { class: 'list-after' });
    const bar = progress({ value: 0, label: item.name });
    let entries = null;
    let sending = null;
    ctx.guard(() => !!sending);

    // ----- Hochladen -----
    const chooser = /** @type {HTMLInputElement} */ (h('input', { type: 'file', class: 'sr-only', tabindex: '-1', 'aria-hidden': 'true' }));
    chooser.setAttribute('webkitdirectory', '');
    chooser.addEventListener('change', () => { const files = [...chooser.files].map(file => ({ file, path: file.webkitRelativePath || file.name })); chooser.value = ''; send(files); });
    const drop = fileDrop({ multiple: true, text: t('exchange.import.drop'), onFiles: (files) => send(files.map(file => ({ file, path: file.name }))), onDropped: (files) => send(files.map(x => ({ file: x.file, path: x.path ? x.path + '/' + x.file.name : x.file.name }))) });
    drop.append(button({ label: 'exchange.import.chooseFolder', icon: 'folder', kind: 'quiet', onClick: () => chooser.click() }), chooser);
    const upBar = progress({ value: 0, label: t('exchange.import.uploading') });
    const upText = h('span', { role: 'status' });
    const upBox = h('div', { class: 'stack-small', hidden: true }, h('div', { class: 'row' }, upText, h('span', { class: 'grow' }), button({ label: 'ui.common.cancel', size: 'small', onClick: () => sending?.abort() })), upBar);
    const upErrors = h('div');

    /** Überträgt Dateien, drei zugleich; was scheitert, lässt sich gesammelt wiederholen. */
    async function send(files, { check = item.state === 'ready' } = {}) {
      if (sending || !files.length) return;
      const first = asArchive(files);
      const control = new AbortController();
      sending = control;
      const stop = () => control.abort();
      ctx.signal.addEventListener('abort', stop, { once: true });
      const bytes = files.reduce((n, x) => n + x.file.size, 0) || 1;
      const loaded = new Map();
      const failed = [];
      let done = 0;
      const show = () => { upBar.set([...loaded.values()].reduce((a, b) => a + b, 0), bytes); upText.textContent = t('exchange.import.uploaded', { done, total: files.length }); };
      replace(upErrors);
      upBox.hidden = false;
      drop.setDisabled(true);
      show();
      const queue = [...files];
      const worker = async (most = Infinity) => {
        for (let n = 0; n < most && queue.length && !control.signal.aborted; n++) {
          const x = queue.shift();
          try {
            await upload(url + '/files', x.file, { method: 'PUT', query: { path: x.path }, headers: { 'Content-Type': 'application/octet-stream' }, signal: control.signal, onProgress: (n) => { loaded.set(x.path, n); show(); } });
            done++;
          } catch (e) { if (isAbort(e)) return; failed.push({ ...x, error: e }); }
          loaded.set(x.path, x.file.size);
          show();
        }
      };
      // Das Verzeichnis eines Archivs geht voraus: Es sagt dem Server, was darin eine Datei der Ablage ist.
      if (first) { queue.splice(queue.indexOf(first), 1); queue.unshift(first); await worker(1); }
      await Promise.all(Array.from({ length: PARALLEL }, () => worker()));
      ctx.signal.removeEventListener('abort', stop);
      sending = null;
      if (ctx.signal.aborted) return;
      upBox.hidden = true;
      drop.setDisabled(false);
      if (failed.length) replace(upErrors, notice('error', [h('p', {}, t('exchange.import.uploadFailed', { count: failed.length })), h('ul', { class: 'result-list' }, failed.slice(0, 20).map(x => h('li', {}, h('strong', {}, x.path), h('span', {}, errorText(x.error)))))], { label: 'ui.common.retry', icon: 'refresh', onClick: () => send(failed) }));
      else announce(t('exchange.import.uploaded', { done, total: files.length }));
      if (check && done && !failed.length && !control.signal.aborted) await act('check')(); else await refresh.now();
    }

    const act = (name, opts = {}) => async (e) => {
      const b = e?.currentTarget;
      if (b) setBusy(b, true);
      try { item = await api.post(url + '/' + name, undefined, opts.version ? { version: item.version } : undefined); draw(); } catch (x) { toast(x); refresh.now(); } finally { if (b) setBusy(b, false); }
    };

    async function editOptions() {
      const o = item.options;
      const f = form({ values: { ...o, targetFolderId: o.targetFolderId ?? null }, fields: optionFields(names) });
      const next = await dialog({
        title: t('exchange.import.options'), icon: 'settings', size: 'wide', body: f,
        actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
          const v = f.getValues();
          if (!v.ok) return false;
          try { return await api.patch(url, { options: { ...o, ...v.values } }, { version: item.version }); } catch (e) { return throwRest(f, e); }
        } }],
      }).closed;
      if (next) { item = next; draw(); }
    }

    // ----- Zeichnen -----
    const target = () => (item.targetPath == null ? h('span', { class: 'text-critical' }, t('exchange.folders.gone')) : item.options.targetFolderId ? h('a', { href: folderHref(item.options.targetFolderId) }, item.targetPath) : t('library.root'));
    function optionsCard() {
      const o = item.options;
      const parts = [o.versions && 'versions', o.printers && 'printers', o.variables && 'variables'].filter(Boolean).map(x => t('exchange.import.' + x));
      return card({ title: t('exchange.import.options'), actions: [button({ label: 'ui.common.edit', icon: 'edit', size: 'small', onClick: editOptions })], body: kv([
        [t('exchange.import.target'), target()], [t('exchange.import.existing'), t('exchange.import.existing.' + o.existing)], [t('exchange.import.also'), parts.join(', ') || t('ui.common.no')],
        o.printers && item.summary?.printers ? [t('exchange.import.printersAfter'), t(o.enablePrinters ? 'exchange.import.printersOn' : 'exchange.import.printersOff')] : null]) });
    }
    /** Fehlende Dateien, die sich noch dazulegen lassen; der Pfad steht schon fest. */
    function missingCard(s) {
      if (!s?.missingFiles) return null;
      const addTo = (path) => { const input = /** @type {HTMLInputElement} */ (h('input', { type: 'file' })); input.addEventListener('change', () => { if (input.files.length) send([{ file: input.files[0], path }], { check: true }); }); input.click(); };
      return card({ title: t('exchange.import.missing', { count: s.missingFiles }), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t(item.way === 'upload' ? 'exchange.import.missingText' : 'exchange.import.missingServer')),
        h('ul', { class: 'path-list path-list-long' }, s.missing.map(m => h('li', {}, icon('image', { size: 15 }), h('span', { class: 'grow' }, h('span', { class: 'mono' }, m.path), h('span', { class: 'muted small' }, t('exchange.import.missingUsed', { count: m.templates }))),
          item.way === 'upload' && item.state === 'ready' ? button({ label: 'exchange.import.addFile', icon: 'plus', size: 'small', onClick: () => addTo(m.path) }) : null)))) });
    }
    function numbers(s) {
      const count = (key, value, tone) => (value ? stat({ label: t(key), value: fmt.integer(value), tone }) : null);
      if (['done', 'partial', 'running', 'canceled'].includes(item.state)) return h('div', { class: 'stats' }, stat({ label: t('exchange.import.count.done'), value: fmt.integer(item.done), tone: item.done ? 'good' : undefined }), stat({ label: t('exchange.import.count.failed'), value: fmt.integer(item.failed), tone: item.failed ? 'critical' : undefined }), count('exchange.import.count.skipped', item.skipped));
      return h('div', { class: 'stats' }, stat({ label: t('exchange.import.count.templates'), value: fmt.integer(s.templates) }), stat({ label: t('exchange.import.count.files'), value: fmt.integer(s.files) }), count('exchange.import.count.versions', s.versions), count('exchange.import.count.printers', s.printers), count('exchange.import.count.variables', s.variables), count('exchange.import.count.folders', s.folders),
        count('exchange.import.count.existing', s.existing), count('exchange.import.count.same', s.same), count('exchange.import.count.rewritten', s.rewritten), stat({ label: t('exchange.import.count.errors'), value: fmt.integer(s.errors), tone: s.errors ? 'critical' : 'good' }), count('exchange.import.count.warnings', s.warnings, 'warning'));
    }
    /** Was gar nicht erst angenommen wurde: Auch das soll niemand erst beim Suchen merken. */
    function ignoredNote() {
      if (!item.ignored) return null;
      const rest = item.ignored - item.ignoredPaths.length;
      return h('details', { class: 'more-fields' }, h('summary', {}, t('exchange.import.ignored', { count: item.ignored })),
        h('ul', { class: 'path-list path-list-long' }, item.ignoredPaths.map(p => h('li', {}, icon('file', { size: 15 }), h('span', { class: 'mono' }, p)))), rest > 0 ? h('p', { class: 'muted small' }, t('exchange.import.ignoredMore', { count: rest })) : null);
    }
    function draw() {
      ctx.title(item.name);
      const s = item.summary;
      keepFocus(head, () => replace(head, breadcrumb([{ text: t('ui.nav.imports'), href: ctx.listHref(LIST) }, { text: item.name }]), pageHeader({
        title: item.name, icon: 'package', subtitle: h('span', { class: 'row' }, importState(item), item.folderPath ? h('span', { class: 'mono' }, item.folderPath) : null, item.createdBy?.name, ago(item.createdAt)), actions: [
          item.state === 'collecting' ? { label: 'exchange.import.check', icon: 'check', kind: 'primary', focus: 'go', disabled: !item.total, onClick: act('check') } : null,
          item.state === 'ready' ? { label: 'exchange.import.run', icon: 'check', kind: 'primary', focus: 'go', disabled: !item.total, onClick: act('start', { version: true }) } : null,
          ['partial', 'failed', 'canceled'].includes(item.state) ? { label: 'exchange.run.resume', icon: 'play', kind: 'primary', focus: 'go', onClick: act('start', { version: true }) } : null,
          item.state === 'ready' && item.way === 'folder' ? { label: 'exchange.import.recheck', icon: 'refresh', focus: 'recheck', onClick: act('check') } : null,
          ['checking', 'running'].includes(item.state) ? { label: 'exchange.run.cancel', icon: 'stop', focus: 'cancel', disabled: item.canceling, onClick: act('cancel') } : { label: 'ui.common.delete', icon: 'trash', focus: 'delete', onClick: remove }].filter(Boolean),
      })), document.getElementById('main'));
      const up = item.way === 'upload' && ['collecting', 'ready'].includes(item.state);
      bar.hidden = !['checking', 'running'].includes(item.state);
      bar.set(item.done + item.failed, Math.max(1, item.total));
      replace(body, item.error ? errorNote(item.error) : null,
        item.state === 'collecting' && !item.total ? notice('info', t('exchange.import.collectText')) : null,
        item.state === 'collecting' && item.total ? notice('info', t('exchange.import.collected', { count: item.total, size: fmt.bytes(item.bytes) })) : null,
        item.state === 'checking' ? h('div', { class: 'row', role: 'status' }, loading(), h('span', {}, t('exchange.import.checking'))) : null,
        item.state === 'ready' && !item.total ? notice('warning', t('exchange.import.nothing')) : item.state === 'ready' ? notice(s?.errors ? 'warning' : 'success', t(s?.errors ? 'exchange.import.readyErrors' : 'exchange.import.ready', { count: s?.errors ?? 0 })) : null,
        item.state === 'done' ? notice(s?.errors ? 'warning' : 'success', t(s?.errors ? 'exchange.import.doneExcept' : 'exchange.import.done', { count: s?.errors ?? 0 }), { label: 'exchange.import.openTarget', onClick: () => ctx.navigate(item.targetPath == null || !item.options.targetFolderId ? '#/vorlagen' : folderHref(item.options.targetFolderId)) }) : item.state === 'partial' ? notice('warning', t('exchange.import.partial', { count: item.failed })) : item.state === 'canceled' ? notice('info', t('exchange.import.canceled')) : null,
        s?.archive ? notice('info', t('exchange.import.archive', { server: s.archive })) : s?.settings && !['done', 'partial'].includes(item.state) ? notice('info', t('exchange.import.settingsFound')) : null,
        ['done', 'partial'].includes(item.state) && s?.printers && item.options.printers && !item.options.enablePrinters && ctx.can('printers.manage') ? notice('info', t('exchange.import.printersWait'), { label: 'ui.nav.printers', onClick: () => ctx.navigate('#/drucker') }) : null,
        up ? item.state === 'collecting' ? card({ body: [drop, upBox, upErrors] }) : null : null, bar,
        s && item.state !== 'checking' ? numbers(s) : null, ignoredNote(), ['ready', 'collecting'].includes(item.state) && s ? missingCard(s) : null, ['ready', 'collecting', 'canceled', 'failed'].includes(item.state) ? optionsCard() : null,
        up && item.state === 'ready' ? h('details', { class: 'more-fields' }, h('summary', {}, t('exchange.import.addMore')), drop, upBox, upErrors) : null);
      listHost.hidden = !item.total && !entries || item.state === 'checking';
      if (!listHost.hidden && !entries) buildList();
    }

    function buildList() {
      const select = (include) => async (ids) => { item = await api.post(url + '/selection', { ids, include }); draw(); return { results: ids.map(id => ({ id, ok: true })) }; };
      entries = dataList({
        id: 'exchange.importItems', ctx, path: url + '/items', sort: 'position', label: t('exchange.import.items'), onOpen: showEntry, name: (i) => i.path, exportPath: url + '/items/export', exportFormats: ['xlsx', 'csv', 'jsonl'],
        columns: [
          { key: 'path', label: 'exchange.item.path', primary: true, sort: true, minWidth: 240, wrap: true, render: (i) => pathText(i.path) },
          { key: 'state', label: 'exchange.items.state', width: 190, render: itemState, hideBelow: 480, under: itemState },
          { key: 'issues', label: 'exchange.items.findings', width: 330, wrap: true, render: firstIssue, hideBelow: 900, under: firstIssue },
          { key: 'kind', label: 'exchange.items.kind', sort: true, width: 130, render: (i) => t('exchange.import.kind.' + i.kind), hideBelow: 1150 },
          { key: 'size', label: 'library.field.size', sort: true, width: 100, align: 'end', render: (i) => (i.size ? fmt.bytes(i.size) : null), hideBelow: 1250 },
        ],
        filters: [
          { name: 'severity', type: 'multi', label: 'exchange.items.severity', pinned: true, options: ['error', 'warning', 'info', 'ok'].map(x => ({ value: x, label: 'exchange.import.severity.' + x })) },
          { name: 'state', type: 'multi', label: 'exchange.items.state', options: ['pending', 'excluded', 'refused', 'done', 'failed'].map(x => ({ value: x, label: 'exchange.import.itemState.' + x })) },
          { name: 'kind', type: 'multi', label: 'exchange.items.kind', options: ['file', 'folder', 'version', 'printer', 'variable', 'meta'].map(x => ({ value: x, label: 'exchange.import.kind.' + x })) },
        ],
        rowActions: (i) => [{ label: 'exchange.item.details', icon: 'info', onClick: () => showEntry(i) },
          item.state === 'ready' && ['pending', 'excluded'].includes(i.state) ? { label: i.state === 'pending' ? 'exchange.import.exclude' : 'exchange.import.include', icon: i.state === 'pending' ? 'block' : 'check', onClick: () => select(i.state !== 'pending')([i.id]).then(() => entries.reload(), toast) } : null].filter(Boolean),
        bulk: [{ id: 'exclude', label: 'exchange.import.exclude', icon: 'block', run: select(false) }, { id: 'include', label: 'exchange.import.include', icon: 'check', run: select(true) }],
        empty: { line: t('exchange.import.noItems') },
      });
      ctx.onQuery(entries.applyQuery);
      replace(listHost, h('h2', { class: 'section-title' }, t('exchange.import.items')), entries);
    }
    async function remove() {
      if (!await confirm({ title: t('exchange.import.delete'), text: t(item.done ? 'exchange.import.deleteDone' : 'exchange.import.deleteOpen', { name: item.name }), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await api.del(url); toast(t('exchange.import.deleted', { name: item.name }), 'success'); ctx.navigate(ctx.listHref(LIST)); } catch (e) { toast(e); }
    }

    const load = async () => {
      try {
        const before = item.state;
        item = await api.get(url, { signal: ctx.signal, background: true });
        if (before !== item.state) announce(t('exchange.import.state.' + item.state));
        if (!sending) draw();
        entries?.reload();
      } catch (e) { if (!isAbort(e)) replace(body, errorNotice(e, load)); }
    };
    const refresh = Object.assign(debounce(load, 300), { now: load });
    ctx.onDispose(live.on('imports', (x) => { if (x.id === item.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    const timer = setInterval(() => { if (['checking', 'running'].includes(item.state)) refresh(); }, 4000);
    ctx.onDispose(() => { clearInterval(timer); refresh.cancel(); });
    add(el, head, body, listHost);
    draw();
  },
};

// ---------- Archiv der Ablage ----------

/**
 * Fragt, was ins Archiv soll, und lädt es herunter.
 * @param {{folderIds?: string[], fileIds?: string[], name?: string}} what leer: die ganze Ablage
 */
export async function exportArchive(what) {
  const all = !what.folderIds?.length && !what.fileIds?.length;
  const f = form({ values: { revisions: true }, fields: [{ name: 'revisions', type: 'radio', label: 'exchange.archive.contents', options: [{ value: true, label: 'exchange.archive.all', help: 'exchange.archive.allHelp' }, { value: false, label: 'exchange.archive.current', help: 'exchange.archive.currentHelp' }] }] });
  await dialog({
    title: t('exchange.archive.title'), icon: 'package', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, all ? t('exchange.archive.textAll') : t('exchange.archive.text', { name: what.name ?? '', count: (what.folderIds?.length ?? 0) + (what.fileIds?.length ?? 0) })), f),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'library.action.download', icon: 'download', kind: 'primary', submit: true, onClick: async () => {
      await download('/library/export', { method: 'POST', body: { all, folderIds: what.folderIds ?? [], fileIds: what.fileIds ?? [], revisions: f.getValues().values.revisions } });
      return true;
    } }],
  }).closed;
}

export default [list, detail];
