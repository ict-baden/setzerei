// SPDX-License-Identifier: MIT
// Ablage: links der Ordnerbaum, in der Mitte die Dateien als Liste oder Kacheln, rechts Einzelheiten zur gewählten Datei.
// Adresse: #/vorlagen?folder=<Ordner|root>&file=<Datei>. Die eigene Seite einer Datei steht unter #/vorlagen/datei/<Kennung>.

import { t, h, replace, api, ago, announce, breadcrumb, button, can, chip, chipList, dataList, debounce, dialog, droppedFiles, emptyState, errorNotice, fmt, icon, isAbort, keepFocus, live, menu, notice, pageHeader, person, registerCommand, registerSearch, registerSettings, registerTile, stat, seg, split, store, toast, tree } from '../kit.js';
import { exampleAction, templateSource } from '../first-steps.js';
import { reportDialog } from './library-report.js';
import { DRAG_TYPE, ROOT, fileHref, fileMarks, folderHref, folderTree, labelSize, loadFolders, shortName, thumb, fileChips } from '../library.js';
import { copy, copyTo, createFolder, downloadItems, fileMenu, folderMenu, libraryInfo, move, moveTo, remove, renameFile, renameFolder, uploadFiles } from './library-actions.js';
import filePage, { fileDetail } from './library-file.js';
import comparePage from './library-compare.js';
import trashPage from './library-trash.js';

const LAST = 'setzerei.library.folder';
const remember = (id) => { try { localStorage.setItem(LAST, id); } catch { /* Speicher gesperrt */ } };
const remembered = () => { try { return localStorage.getItem(LAST); } catch { return null; } };

/** Ausgeschnittene oder kopierte Dateien, bis sie eingefügt sind. */
let clipboard = null;

const VARIABLE_TYPES = ['prompt', 'counter', 'dateTime', 'constant', 'global', 'special'];
const KINDS = ['template', 'image', 'font', 'data', 'other'];
/** Breite, ab der der Detailbereich neben der Liste steht (style.css, .split). */
const SIDE_BY_SIDE = '(min-width: 1181px)';

const browse = {
  id: 'library', route: '/vorlagen', nav: { section: 'templates', label: 'library.title', icon: 'template', order: 10 },
  async render(el, ctx) {
    let model = await loadFolders(ctx.signal);
    const known = (id) => (id && model.get(id) ? id : null);
    const lost = ctx.query.folder && !known(ctx.query.folder);
    let current = known(ctx.query.folder) || (ctx.query.file || ctx.query.tag ? null : known(remembered())) || ROOT;
    let content = ctx.query.content === '1';
    const folder = () => model.get(current) || model.root;

    // ----- Baum -----
    /** Ziel eines Ablegens prüfen: eigene Ordner nie in sich selbst, und nur mit Schreibrecht. */
    const droppable = (target, data) => {
      if (!target?.rights.includes('write')) return false;
      const folders = data?.kind === 'node' ? data.keys : data?.folderIds || [];
      return !folders.length || !model.within(target.id, folders);
    };
    async function dropped(target, data) {
      if (!target) return;
      if (data.kind === 'files') { uploadFiles({ folder: target, info: libraryInfo, files: await data.dropped }); return; }
      const folders = (data.kind === 'node' ? data.keys : data.folderIds || []).map(model.get).filter(Boolean);
      const files = (data.fileIds || []).map(id => list.rows().find(f => f.id === id) || { id, name: id });
      await moveTo(files, folders, target.id === ROOT ? null : target.id);
    }
    const view = tree({
      ...folderTree(() => model), label: t('library.folders'), selected: current, path: [ROOT, ...model.chain(current).slice(0, -1).map(f => f.id)], frame: false,
      onSelect: (f) => go(f.id), aside: (f) => (f.fileCount ? fmt.integer(f.fileCount) : null),
      onRename: (f) => { if (f.id !== ROOT && f.rights.includes('manage')) renameFolder(f); },
      onMenu: (f, anchor) => menu(anchor, folderMenu(f, model, ctx)),
      draggable: (f) => f.id !== ROOT && f.rights.includes('delete'), dragType: DRAG_TYPE, canDrop: droppable, onDrop: dropped,
    });
    const side = h('nav', { class: 'lib-tree', 'aria-label': t('library.folders') }, view);

    /** Auf schmalen Fenstern steckt der Baum in einem Dialog. */
    async function showTree() {
      const r = dialog({ title: t('library.folders'), icon: 'folder', size: 'small', actions: [], body: () => tree({ ...folderTree(() => model), label: t('library.folders'), selected: current, path: [ROOT, ...model.chain(current).slice(0, -1).map(f => f.id)], maxHeight: '65vh', frame: false, onSelect: (f) => { go(f.id); r.close(); }, aside: (f) => (f.fileCount ? fmt.integer(f.fileCount) : null) }) });
      await r.closed;
    }

    // ----- Kopf und Unterordner -----
    const head = h('div');
    const strip = h('div', { class: 'folder-strip' });
    const search = h('div', { class: 'lib-search', hidden: true });
    let searching = false;

    /** Zeichnet Kopf und Unterordner neu, wenn sich an ihnen etwas geändert hat; der Fokus bleibt auf derselben Karte. */
    const redrawHead = () => keepFocus(root, drawHead);
    function drawHead() {
      const f = folder();
      const chain = model.chain(f.id);
      ctx.title(f.id === ROOT ? t('library.title') : f.name);
      const more = button({ icon: 'more', title: 'ui.table.moreActions', focus: 'folder-more', attrs: { 'aria-haspopup': 'menu' } });
      more.addEventListener('click', () => menu(more, folderMenu(folder(), model, ctx)));
      replace(head, chain.length > 1 ? breadcrumb(chain.map((x, i) => ({ text: x.name, href: i < chain.length - 1 ? folderHref(x.id) : undefined }))) : null,
        pageHeader({ title: f.name, subtitle: f.description || f.tags.length || f.workflowId || f.protectedBy ? h('span', { class: 'row' }, f.description, f.tags.length ? chipList(f.tags) : null, f.workflowId ? chip(t('approval.folder.chip'), { icon: 'check', title: t('approval.folder.chipHelp') }) : null, f.protectedBy ? chip(t('exchange.folder.chip', { name: f.protectedBy }), { icon: 'lock', title: t('exchange.folder.chipHelp') }) : null) : null, actions: [
          button({ label: 'library.folders', icon: 'folder', className: 'lib-tree-button', focus: 'folders', onClick: showTree }),
          f.rights.includes('write') && { label: 'library.folder.create', icon: 'plus', focus: 'new-folder', onClick: async () => { const made = await createFolder(folder()); if (made?.id) go(made.id); } },
          f.rights.includes('write') && { label: 'library.action.upload', icon: 'upload', kind: 'primary', focus: 'upload', onClick: () => uploadFiles({ folder: folder(), info: libraryInfo }) },
          more] }));
      const title = head.querySelector('h1');
      title.tabIndex = -1; // nimmt nach einem Wechsel den Fokus, auch über ein Neuzeichnen hinweg
      title.dataset.focus = 'title';
      drawStrip();
    }
    function drawStrip() {
      const kids = model.children(current);
      strip.hidden = searching || !kids.length;
      strip.classList.toggle('is-main', !folder().fileCount); // ohne eigene Dateien sind die Ordner der Inhalt
      replace(strip, kids.map((f) => {
        const a = h('a', { class: ['folder-card', f.passage && 'is-passage'], dataset: { focus: 'folder:' + f.id }, href: folderHref(f.id), draggable: f.rights.includes('delete') ? 'true' : 'false' }, icon('folder', { size: 18 }), h('span', { class: 'folder-name' }, f.name), f.fileCount ? h('span', { class: 'muted small' }, fmt.integer(f.fileCount)) : null);
        a.addEventListener('contextmenu', (e) => { e.preventDefault(); menu(a, folderMenu(f, model, ctx), { x: e.clientX, y: e.clientY }); });
        a.addEventListener('dragstart', (e) => { e.dataTransfer.setData(DRAG_TYPE, JSON.stringify({ kind: 'items', fileIds: [], folderIds: [f.id] })); e.dataTransfer.effectAllowed = 'move'; });
        dropTarget(a, () => f);
        return a;
      }));
    }

    /** Macht ein Element zum Ziel für Dateien vom Rechner und aus der Ablage. */
    function dropTarget(node, target, filesOnly = false) {
      let depth = 0;
      const wants = (e) => { const types = e.dataTransfer?.types || []; return target().rights.includes('write') && (types.includes('Files') || (!filesOnly && types.includes(DRAG_TYPE))); };
      const mark = () => node.classList.toggle('is-drop', depth > 0);
      node.addEventListener('dragenter', (e) => { if (wants(e)) { e.preventDefault(); depth++; mark(); } });
      node.addEventListener('dragover', (e) => { if (wants(e)) { e.preventDefault(); e.dataTransfer.dropEffect = e.dataTransfer.types.includes('Files') ? 'copy' : 'move'; } });
      node.addEventListener('dragleave', () => { depth = Math.max(0, depth - 1); mark(); });
      node.addEventListener('drop', (e) => {
        depth = 0;
        mark();
        if (!wants(e)) return;
        e.preventDefault();
        e.stopPropagation();
        if (e.dataTransfer.types.includes('Files')) { dropped(target(), { kind: 'files', dropped: droppedFiles(e.dataTransfer) }); return; }
        let data;
        try { data = JSON.parse(e.dataTransfer.getData(DRAG_TYPE)); } catch { return; }
        if (droppable(target(), data)) dropped(target(), data); else announce(t('ui.tree.cannotDrop'), { assertive: true });
      });
    }

    // ----- Dateien -----
    const keep = () => ({ folder: current, file: detail.id(), content: content ? '1' : null });
    const rightsOf = (f) => model.get(f.folderId)?.rights || [];
    function drawSearch(q) {
      const was = searching;
      searching = !!q;
      search.hidden = !q;
      if (was !== searching) drawStrip();
      if (!q) return;
      const inside = h('input', { type: 'checkbox', class: 'check', checked: content, 'data-focus': 'content' });
      inside.addEventListener('change', () => { content = inside.checked; ctx.setQuery({ ...ctx.query, content: content ? '1' : null }); list.restart(); });
      if (!search.childElementCount || search.dataset.folder !== current) {
        search.dataset.folder = current;
        replace(search, icon('search', { size: 15 }), h('span', {}, current === ROOT ? t('library.search.everywhere') : t('library.search.within', { folder: folder().name })), h('label', { class: 'pop-check' }, inside, h('span', {}, t('library.search.content'))),
          h('span', { class: 'muted' }, t('library.search.tip', { example: 'text:Achtung width:>=100' })));
      }
    }
    const hits = (f) => (f.hits?.length ? h('span', { class: 'cell-under' }, f.hits.slice(0, 3).map(x => h('span', { title: x.value }, h('span', { class: 'muted' }, (x.name || t('library.hit.' + x.kind)) + ': '), x.value.length > 60 ? x.value.slice(0, 60) + '…' : x.value))) : null);
    const place = (f) => (searching ? h('span', { class: 'cell-under' }, icon('folder', { size: 12 }), f.path.slice(0, Math.max(0, f.path.length - f.name.length - 1)) || t('library.root')) : null);
    const group = (name) => 'library.filter.group.' + name;
    /** Filter mit den Werten, die in den Dateien hier wirklich vorkommen. */
    const occurring = (name, label, where) => ({
      name, label, group: group(where), type: 'pick',
      load: async (q, query, signal) => (await api.get('/library/files/facets/' + name, { query: { ...query, sort: null, q, folder: current, deep: true }, signal, background: true })).items
        .map(x => ({ value: x.value, label: x.labelKey ? t(x.labelKey) : x.label, count: x.count })),
    });
    const within = (name, where, field) => ({ name, field, label: 'library.filter.' + name, group: group(where), type: 'text' });
    const measure = (name) => ({ name, label: 'library.filter.' + name, group: group('label'), type: 'text', pattern: /^([<>]=?)?\s*\d+([.,]\d+)?$/, help: 'library.filter.sizeHelp', toApi: (v) => ({ ['filter.' + name]: v.replace(',', '.').replace(/\s+/g, '') }) });
    const several = (action) => (ids) => api.post('/library/files/bulk', { action, ids });
    const list = dataList({
      id: 'library', live: 'library', sort: 'name', label: t('library.files'), search: 'library.search', key: (f) => f.id, contextMenu: true,
      ctx: { ...ctx, setQuery: (q) => ctx.setQuery({ ...q, ...keep() }) },
      load: (query, signal) => {
        drawSearch(query.q);
        const deep = !!query.q || Object.keys(query).some(k => k.startsWith('filter.'));
        return api.get('/library/files', { query: { ...query, folder: current, deep: deep || undefined, content: query.q && content ? true : undefined }, signal });
      },
      columns: [
        { key: 'name', label: 'library.field.name', primary: true, sort: true, minWidth: 230, render: (f) => h('span', { class: 'file-cell' }, thumb(f, 160), h('span', { class: 'file-cell-text' }, h('span', { class: 'file-name' }, f.name), place(f), hits(f))) },
        { key: 'marks', label: 'library.field.state', width: 190, hideBelow: 620, render: (f) => fileChips(f), under: (f) => fileMarks(f).map(m => m.text).join(', ') },
        { key: 'revision', label: 'library.field.revision', width: 90, hideBelow: 760, mono: true },
        { key: 'labelSize', label: 'library.field.labelSize', width: 130, hideBelow: 900, render: labelSize },
        { key: 'updatedAt', label: 'library.field.updated', width: 130, sort: true, sortDesc: true, hideBelow: 560, render: (f) => ago(f.updatedAt), under: (f) => ago(f.updatedAt) },
        { key: 'updatedBy', label: 'library.field.updatedBy', width: 170, hideBelow: 1000, render: (f) => person(f.updatedBy) },
        { key: 'tags', label: 'library.field.tags', width: 180, hidden: true, render: (f) => (f.tags.length ? chipList(f.tags, { max: 2 }) : null) },
        { key: 'size', label: 'library.field.size', width: 100, align: 'end', sort: true, hidden: true, format: 'bytes' },
        { key: 'kind', label: 'library.field.kind', width: 130, sort: true, hidden: true, render: (f) => t('library.kind.' + f.kind) },
        { key: 'createdAt', label: 'library.field.created', width: 130, sort: true, sortDesc: true, hidden: true, render: (f) => ago(f.createdAt) },
      ],
      tile: (f) => [thumb(f, 480), h('span', { class: 'file-name', title: f.name }, shortName(f)), h('span', { class: 'muted small tile-sub' }, [searching ? f.path.slice(0, Math.max(0, f.path.length - f.name.length - 1)) || t('library.root') : labelSize(f) || t('library.kind.' + f.kind), f.revision].join(' · ')), fileChips(f)],
      filters: [
        { name: 'kind', type: 'multi', label: 'library.field.kind', pinned: true, options: KINDS.map(x => ({ value: x, label: 'library.kind.' + x })) },
        occurring('tag', 'library.field.tag', 'file'),
        { name: 'updatedAt', type: 'period', label: 'library.field.updated', group: 'library.filter.group.file' },
        { name: 'updatedBy', type: 'person', kind: 'user', label: 'library.filter.updatedBy', group: 'library.filter.group.file' },
        occurring('step', 'library.filter.step', 'file'),
        { name: 'retired', type: 'select', group: 'library.filter.group.file', label: 'library.mark.retired', options: [{ value: 'true', label: 'ui.common.yes' }, { value: 'false', label: 'ui.common.no' }] },
        { name: 'problems', type: 'select', group: 'library.filter.group.file', label: 'library.filter.problems', options: [{ value: 'true', label: 'ui.common.yes' }, { value: 'false', label: 'ui.common.no' }] },
        { name: 'checkedOutBy', type: 'person', kind: 'user', label: 'library.filter.checkedOutBy', group: 'library.filter.group.file' },
        measure('width'), measure('height'), occurring('printer', 'library.filter.printer', 'label'),
        within('text', 'content'), occurring('font', 'library.filter.font', 'content'), within('barcode', 'content'), occurring('barcodeType', 'library.filter.barcodeType', 'content'), within('image', 'content'), within('objectName', 'content', 'textName'),
        occurring('variable', 'library.filter.variable', 'variables'), { name: 'variableType', type: 'multi', label: 'library.filter.variableType', group: 'library.filter.group.variables', options: VARIABLE_TYPES.map(x => ({ value: x, label: 'library.variableType.' + x })) },
        within('variableDescription', 'variables'), within('variablePrompt', 'variables'), within('variableDefault', 'variables'),
      ],
      views: [
        { id: 'mine', label: 'library.view.mine', query: { checkedOutBy: store.me.id + '~' + store.me.displayName } },
        { id: 'recent', label: 'library.view.recent', query: { updatedAt: 'last7d', sort: '-updatedAt' } },
        { id: 'problems', label: 'library.view.problems', query: { problems: 'true' } },
      ],
      // Neben der Liste bleibt der Fokus in ihr, damit Entf, F2 und Pfeile weiter gelten; ein überdeckender Detailbereich bekommt ihn.
      onOpen: (f) => { list.setActive(f.id); detail.open(f.id, !matchMedia(SIDE_BY_SIDE).matches); announce(f.name); ctx.setQuery({ ...ctx.query, file: f.id }); },
      rowActions: (f) => fileMenu(f, { rights: rightsOf(f), model, open: true }),
      rowClass: (f) => [f.retired && 'row-muted', clipboard?.cut && clipboard.files.some(x => x.id === f.id) && 'is-cut'].filter(Boolean).join(' '),
      drag: { type: DRAG_TYPE, data: (rows) => ({ kind: 'items', fileIds: rows.map(r => r.id), folderIds: [] }) },
      empty: () => (model.children(current).length ? { line: t(folder().rights.includes('write') ? 'library.empty.lineWrite' : 'library.empty.line') }
        : folder().rights.includes('write') ? { icon: 'template', title: t('library.empty.title'), text: templateSource('library.empty.text'), actions: [{ label: 'library.action.upload', icon: 'upload', kind: 'primary', onClick: () => uploadFiles({ folder: folder(), info: libraryInfo }) }, exampleAction(current === ROOT ? null : current, ctx)] }
          : { icon: 'template', title: t('library.empty.title'), text: t('library.empty.readOnly') }),
      bulk: [
        { id: 'download', label: 'library.action.download', icon: 'download', run: (_ids, rows) => downloadItems(rows) },
        { id: 'archive', label: 'exchange.archive.action', icon: 'package', permission: 'library.import', run: async (ids) => { await (await import('./exchange-import.js')).exportArchive({ fileIds: ids }); return null; } },
        { id: 'move', label: 'library.action.move', icon: 'folder', run: (_ids, rows) => move(rows, [], model).then(() => null) },
        { id: 'copy', label: 'library.action.copy', icon: 'copy', run: (_ids, rows) => copy(rows, [], model).then(() => null) },
        { id: 'checkOut', label: 'library.action.checkOut', icon: 'lock', done: 'library.done.checkedOutMany', run: several('checkOut') },
        { id: 'checkIn', label: 'library.action.checkIn', icon: 'upload', done: 'library.done.checkedInMany', run: several('checkIn') },
        { id: 'report', label: 'library.report.action', icon: 'report', run: (_ids, rows) => reportDialog(rows).then(() => null) },
        { id: 'compare', label: 'library.action.compare', icon: 'layers', run: async (_ids, rows) => { if (rows.length !== 2 || rows[0].kind !== rows[1].kind) { toast(t('library.compare.two'), 'warning'); return null; } ctx.navigate('#/vorlagen/vergleich/' + seg(rows[0].id) + '?other=' + seg(rows[1].id)); return null; } },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, run: (_ids, rows) => remove(rows).then(() => null) },
      ],
      onKey: (e, rows) => {
        const mod = (e.ctrlKey || e.metaKey) && !e.altKey;
        const key = e.key.toLowerCase();
        if (e.key === 'Delete' && rows.length) { remove(rows); return true; }
        if (e.key === 'F2' && rows.length === 1) { renameFile(rows[0]); return true; }
        if (mod && (key === 'x' || key === 'c') && rows.length && !getSelection()?.toString()) {
          clipboard = { cut: key === 'x', files: rows };
          list.reload();
          toast(t(clipboard.cut ? 'library.clipboard.cut' : 'library.clipboard.copied', { count: rows.length }));
          return true;
        }
        return false;
      },
    });
    async function paste(target) {
      if (!clipboard) return;
      if (!target.rights.includes('write')) { toast(t('library.pick.noRight'), 'warning'); return; }
      const { cut, files } = clipboard;
      if (cut) clipboard = null;
      const id = target.id === ROOT ? null : target.id;
      await (cut ? moveTo(files, [], id) : copyTo(files, [], id));
    }

    // ----- Einzelheiten -----
    const area = split(h('div', { class: 'lib-files' }, strip, search, list), { onClose: () => { list.setActive(null); detail.closed(); const { file: _f, ...rest } = ctx.query; ctx.setQuery(rest); } });
    const detail = fileDetail(ctx, area);
    const openFile = (id, focus) => { list.setActive(id); detail.open(id, focus); };

    list.addEventListener('dblclick', (e) => {
      const target = /** @type {HTMLElement} */ (e.target);
      const key = target.closest('input, button, a') ? null : /** @type {HTMLElement} */ (target.closest('[data-key]'))?.dataset.key;
      if (key) ctx.navigate(fileHref(key));
    });

    // ----- Wechsel des Ordners, Zurück und Vorwärts, Live -----
    function go(id) { ctx.navigate(folderHref(id)); }
    ctx.onQuery(async (query) => {
      // Gerade angelegte Ordner kennt das Modell noch nicht
      if (query.folder && !known(query.folder)) {
        try { model = await loadFolders(ctx.signal); await view.reload(); } catch (e) { if (isAbort(e)) return; toast(e); }
        if (ctx.query.folder !== query.folder) return; // inzwischen ging es weiter
      }
      const next = known(query.folder) || ROOT;
      const moved = next !== current;
      content = query.content === '1';
      current = next;
      if (moved) {
        remember(current);
        view.select(current, [ROOT, ...model.chain(current).slice(0, -1).map(f => f.id)]);
        area.hide();
        ctx.query = query;
        drawHead();
        // die Karte oder der Pfad, über den es hierher ging, ist weg: weiter an der Überschrift, sie nennt den neuen Ordner
        if ([null, document.body, document.getElementById('main')].includes(document.activeElement)) {
          head.querySelector('h1').focus({ preventScroll: true });
        }
      }
      list.applyQuery(query);
      if (moved) list.restart();
      if (query.file && query.file !== detail.id()) openFile(query.file, false); else if (!query.file) area.hide();
    });
    const refreshFolders = debounce(async () => {
      try {
        model = await loadFolders(ctx.signal);
        if (!model.get(current)) { current = ROOT; list.restart(); }
        await view.reload();
        redrawHead();
      } catch (e) { if (!isAbort(e)) console.warn(e); }
    }, 300);
    ctx.onDispose(live.on('library', refreshFolders));
    ctx.onDispose(live.onResync(refreshFolders));
    ctx.onDispose(() => refreshFolders.cancel());

    const root = h('div', { class: 'lib' }, side, h('div', { class: 'lib-main' }, head, lost ? notice('warning', t('library.folderGone')) : null, area));
    root.addEventListener('keydown', (e) => {
      if (!(e.ctrlKey || e.metaKey) || e.altKey || e.key.toLowerCase() !== 'v' || e.defaultPrevented || !clipboard || /** @type {HTMLElement} */ (e.target).matches('input, textarea, select')) return;
      e.preventDefault();
      // im Baum in den Ordner unter dem Fokus, sonst in den offenen
      const node = known(/** @type {HTMLElement} */ (e.target).closest?.('[role=treeitem]')?.dataset.key);
      paste(node ? model.get(node) : folder());
    });
    dropTarget(area.firstElementChild, folder, true);
    drawHead();
    if (current !== ROOT) remember(current);
    ctx.setQuery({ ...ctx.query, folder: current });
    el.append(root);
    if (ctx.query.file) openFile(ctx.query.file, !matchMedia(SIDE_BY_SIDE).matches);
  },
};

// ---------- Anmeldestellen ----------

registerSearch({
  id: 'library', order: 10, label: 'library.title', icon: 'template',
  search: async (q, signal) => (await api.get('/library/files', { query: { q, deep: true, limit: 8 }, signal, background: true })).items.map(f => ({ title: f.name, sub: f.path.slice(0, Math.max(0, f.path.length - f.name.length - 1)) || t('library.root'), icon: f.kind === 'template' ? 'template' : f.kind === 'image' ? 'image' : 'file', href: fileHref(f.id) })),
});

registerCommand({ id: 'library.trash', label: 'library.trash.title', icon: 'trash', permission: 'library.trashView', href: '#/vorlagen/papierkorb' });

registerTile({
  id: 'library.recent', order: 20, size: 'wide',
  async render(el, ctx) {
    const { items } = await api.get('/library/files', { query: { folder: ROOT, deep: true, sort: '-updatedAt', limit: 6, 'filter.kind': 'template' }, signal: ctx.signal, background: true });
    replace(el, h('h2', { class: 'card-title' }, t('library.recent')), items.length ? h('div', { class: 'recent-files' }, items.map(f => h('a', { href: fileHref(f.id) }, thumb(f, 320), h('span', { class: 'file-name', title: f.name }, shortName(f)), h('span', { class: 'muted small' }, ago(f.updatedAt)))))
      : emptyState({ icon: 'template', title: t('ui.table.empty'), compact: true }), h('div', { class: 'tile-foot' }, h('a', { href: '#/vorlagen' }, t('ui.common.showAll'))));
  },
});

registerSettings({
  id: 'library.general',
  async extra(el, ctx) {
    libraryInfo(true).catch(() => {});
    if (!can('operations.storage')) return;
    try {
      const u = await api.get('/library/usage', { signal: ctx.signal, background: true });
      el.append(h('h3', { class: 'section-label' }, t('library.usage.title')), h('div', { class: 'stats' },
        stat({ label: t('library.files'), value: fmt.integer(u.files), sub: t('library.usage.latest', { size: fmt.bytes(u.latestBytes) }) }),
        stat({ label: t('library.tab.revisions'), value: fmt.integer(u.revisions), sub: t('library.usage.all', { size: fmt.bytes(u.revisionBytes) }) }),
        stat({ label: t('library.trash.title'), value: fmt.integer(u.trashFiles), sub: fmt.bytes(u.trashBytes) }),
        stat({ label: t('library.usage.stored'), value: fmt.bytes(u.storedBytes), sub: t('library.usage.storedHelp') })));
    } catch (e) { if (!isAbort(e)) el.append(errorNotice(e)); }
  },
});

registerSettings({
  id: 'library.fonts',
  async extra(el, ctx) {
    try {
      const f = await api.get('/library/fonts', { signal: ctx.signal, background: true });
      if (f.folderMissing) el.append(notice('warning', t('library.notice.fontFolderMissing', { path: f.folderPath })));
      el.append(h('details', { class: 'help' }, h('summary', {}, t('library.fonts.available', { count: f.families.length })), h('div', { class: 'chips font-list' }, f.families.map(x => chip(x)))));
    } catch (e) { if (!isAbort(e)) el.append(errorNotice(e)); }
  },
});

export default [browse, filePage, comparePage, trashPage];
