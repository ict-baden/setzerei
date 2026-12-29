// SPDX-License-Identifier: MIT
// Gemeinsames zur Ablage für alle Seiten: Symbole, Vorschaubilder, Zustände, Auswahl eines Ordners oder einer Datei. Beschreibung: KIT.md.

import { t, fmt } from './i18n.js';
import { icon } from './icons.js';
import { api, apiUrl, isAbort } from './api.js';
import { debounce, seg } from './util.js';
import { h, replace } from './kit/dom.js';
import { chip, emptyState, errorNotice, errorText, loading, notice } from './kit/controls.js';
import { dialog } from './kit/dialog.js';
import { tree } from './kit/tree.js';
import { shownName } from './names.js';

/** Kennung der Wurzel in Adressen und im Baum; in der API ist sie null. */
export const ROOT = 'root';

/** Art gezogener Dateien und Ordner der Ablage: JSON { kind: 'items', fileIds, folderIds, from }. */
export const DRAG_TYPE = 'application/x-setzerei-library';

const KIND_ICON = { template: 'template', image: 'image', font: 'font', data: 'table', other: 'file' };

/** Symbol zu einer Dateiart. */
export function kindIcon(kind, opts) {
  return icon(KIND_ICON[kind] || 'file', opts);
}

/** Adresse einer Datei oder eines Ordners in der Oberfläche. */
export const fileHref = (id) => '#/vorlagen/datei/' + seg(id);
export const folderHref = (id) => '#/vorlagen?folder=' + seg(id || ROOT);

/** Name ohne die Endung, die bei Vorlagen immer gleich ist; für Kacheln, wo wenig Platz ist. */
export const shortName = (file) => (file.kind === 'template' ? file.name.replace(/\.plakette$/i, '') : file.name);

/** Lässt sich zu dieser Datei ein Bild zeigen? */
export function hasPreview(file) {
  return file.kind === 'template' || file.kind === 'image' || file.kind === 'font' || /\.pdf$/i.test(file.name);
}

/** Adresse des Vorschaubilds; die Prüfsumme darin sorgt dafür, dass nach einer Änderung ein neues geladen wird. */
export function previewUrl(file, opts = {}) {
  return apiUrl('/library/files/' + seg(file.id) + '/preview', { examples: true, v: file.contentSha256?.slice(0, 12), ...opts });
}

/** Kleines Vorschaubild; ohne Bild das Symbol der Art. opts wie bei previewUrl(), z. B. { revision }. */
export function thumb(file, size = 320, opts = {}) {
  const box = h('span', { class: ['thumb', 'thumb-' + file.kind], 'aria-hidden': 'true' });
  const fallback = () => replace(box, kindIcon(file.kind, { size: 26 }));
  if (!hasPreview(file)) { fallback(); return box; }
  const img = h('img', { src: previewUrl(file, { size, ...opts }), alt: '', loading: 'lazy', decoding: 'async', draggable: 'false' });
  img.addEventListener('error', fallback);
  box.append(img);
  return box;
}

/** Farbe eines Schritts der Freigabe nach seiner Bedeutung. */
export const STEP_TONE = { published: 'good', locked: 'accent' };

/** Name des Schritts, in dem eine Fassung steht. */
export const stateName = (state) => shownName({ name: state.stepName, nameKey: state.stepNameKey });

/**
 * Was an einer Datei auffällt: ausgecheckt, Schritt der Freigabe, stillgelegt, Befunde.
 * @returns {Array<{text: string, tone?: string, icon?: string, title?: string}>} für chip() und chipList()
 */
export function fileMarks(file) {
  const lock = file.checkedOut;
  return [
    file.issue === 'blocked' || file.issue === 'error' ? { text: t('library.mark.error'), tone: 'critical', icon: 'error', title: t('library.mark.errorHelp') } : null,
    lock ? { text: lock.mine ? t('library.mark.mine') : t('library.mark.checkedOut', { name: lock.by?.name || '?' }), tone: lock.mine ? 'accent' : 'warning', icon: lock.mine ? 'edit' : 'lock', title: t('library.mark.since', { at: fmt.dateTime(lock.since) }) } : null,
    file.state ? { text: stateName(file.state), tone: STEP_TONE[file.state.status], title: t('library.mark.step') } : null,
    file.state?.dueAt ? { text: fmt.date(file.state.dueAt), icon: 'clock', title: t('library.mark.due', { at: fmt.dateTime(file.state.dueAt) }) } : null,
    file.retired ? { text: t('library.mark.retired'), icon: 'block' } : null,
  ].filter(Boolean);
}

/** Kennzeichen einer Datei als Chips oder null. */
export function fileChips(file) {
  const marks = fileMarks(file);
  return marks.length ? h('span', { class: 'chips chips-wrap' }, marks.map(m => chip(m.text, m))) : null;
}

/** Etikettengröße, z. B. „100 × 50 mm“, oder leer. */
export function labelSize(file) {
  return file.width && file.height ? t('library.size', { width: file.width, height: file.height }) : '';
}

/** Gründe eines Fehlers an einer Vorlage als Texte. */
export function templateProblems(e) {
  return Object.values(e?.fields || {}).flat().map(x => t(x.key, x.args));
}

/** Fehler als Hinweis, bei Vorlagen mit allen Gründen. */
export function problemNotice(e, retry) {
  const list = templateProblems(e);
  return list.length ? notice('error', [errorText(e), h('ul', { class: 'result-list' }, list.map(x => h('li', {}, x)))]) : errorNotice(e, retry);
}

// ---------- Ordner ----------

/**
 * Ordner der Ablage als Modell: Knoten { id, parentId, name, rights, … }, oben die Wurzel mit der Kennung ROOT.
 * @param {AbortSignal} [signal]
 */
export async function loadFolders(signal) {
  const data = await api.get('/library/folders', { signal, background: true });
  const root = { id: ROOT, parentId: null, name: t('library.root'), path: '', rights: data.rootRights, workflowId: data.rootWorkflowId, fileCount: data.rootFileCount, tags: [] };
  const all = [root, ...data.items.map(f => ({ ...f, parentId: f.parentId || ROOT }))];
  const byId = new Map(all.map(f => [f.id, f]));
  const kids = new Map();
  for (const f of all) if (f.parentId) { if (!kids.has(f.parentId)) kids.set(f.parentId, []); kids.get(f.parentId).push(f); }
  const names = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });
  for (const list of kids.values()) list.sort((a, b) => names.compare(a.name, b.name));
  const model = {
    root, all,
    get: (id) => byId.get(id || ROOT) || null,
    children: (id) => kids.get(id || ROOT) || [],
    /** Ordner von der Wurzel bis zu diesem, ihn selbst eingeschlossen. */
    chain(id) { const out = []; for (let f = byId.get(id || ROOT); f; f = byId.get(f.parentId)) out.unshift(f); return out; },
    /** Liegt id in (oder unter) einem der Ordner? */
    within: (id, ids) => model.chain(id).some(f => ids.includes(f.id)),
    can: (id, right) => !!byId.get(id || ROOT)?.rights.includes(right),
  };
  return model;
}

/** Zeile eines Ordners im Baum. */
export function folderLabel(folder, open) {
  return [icon(folder.id === ROOT ? 'layers' : open ? 'folderOpen' : 'folder', { size: 16 }), h('span', { class: ['tree-text', folder.passage && 'muted'] }, folder.name)];
}

/** Angaben für tree() aus dem Modell; get liefert das jeweils neueste. */
export function folderTree(get) {
  return {
    load: async (n) => (n ? get().children(n.id) : [get().root]),
    hasChildren: (n) => get().children(n.id).length > 0,
    render: (n, s) => folderLabel(n, s.open),
  };
}

/**
 * Lässt einen Ordner wählen.
 * @param {{title: string, confirmLabel?: string, right?: string, exclude?: string[], start?: string|null, folders?: object, hint?: (folder: object) => string, note?: HTMLElement}} o title: fertiger
 *   Text; confirmLabel: Schlüssel; right: dieses Recht muss man am Ziel haben, z. B. „write“; exclude: Ordner, die samt Inhalt nicht
 *   als Ziel taugen (beim Verschieben die Ordner selbst); start: Ordner, der zuerst markiert ist; folders: schon geladenes Modell;
 *   hint: fertiger Hinweis zum markierten Ziel, leer für keinen; note: Element unter dem Baum
 * @returns {Promise<{id: string|null, name: string, path: string}|null>} id null = Wurzel; null bei Abbruch
 */
export async function pickFolder(o) {
  const folders = o.folders || await loadFolders();
  let picked = folders.get(o.start) || folders.root;
  const reason = (f) => (o.exclude?.length && folders.within(f.id, o.exclude) ? t('library.pick.inside') : o.right && !f.rights.includes(o.right) ? t('library.pick.noRight') : null);
  const say = h('div', { 'aria-live': 'polite' });
  const show = () => { const why = reason(picked); const hint = why ? '' : o.hint?.(picked); replace(say, why ? notice('warning', why) : h('p', { class: 'muted small' }, t('library.pick.target', { path: picked.path || picked.name })), hint ? notice('info', hint) : null); };
  const view = tree({ ...folderTree(() => folders), label: t('library.folders'), maxHeight: '50vh', selected: picked.id, path: folders.chain(picked.id).map(f => f.id), onSelect: (n) => { picked = n; show(); } });
  show();
  return await dialog({
    title: o.title, icon: 'folder', body: h('div', { class: 'stack' }, view, say, o.note),
    actions: [{ label: 'ui.common.cancel', value: null }, {
      label: o.confirmLabel || 'ui.common.ok', kind: 'primary', submit: true,
      onClick: () => (reason(picked) ? false : { id: picked.id === ROOT ? null : picked.id, name: picked.name, path: picked.path }),
    }],
  }).closed || null;
}

/**
 * Lässt eine Datei der Ablage wählen: im Baum, über die Suche oder durch Eingeben des Pfads.
 * @param {{title: string, confirmLabel?: string, kinds?: string[], folderId?: string|null, exclude?: string}} o title: fertiger Text;
 *   kinds: nur diese Arten (template, image, font, data, other); folderId: Ordner, der zuerst offen ist; exclude: Datei, die fehlt
 * @returns {Promise<object|null>} die Datei wie in /library/files oder null
 */
export async function pickFile(o) {
  const folders = await loadFolders();
  let folder = folders.get(o.folderId) || folders.root;
  let picked = null;
  let ctrl = null;
  const kinds = o.kinds?.length ? o.kinds.join(',') : undefined;
  const list = h('div', { class: 'file-picks', role: 'listbox', 'aria-label': t('library.files') });
  const search = h('input', { type: 'search', class: 'input', autocomplete: 'off', spellcheck: 'false', placeholder: t('ui.list.search'), 'aria-label': t('ui.list.search') });
  const path = h('input', { type: 'text', class: 'input', autocomplete: 'off', spellcheck: 'false', 'aria-label': t('library.pick.path'), placeholder: t('library.pick.pathExample') });
  const choose = (file, el) => {
    picked = file;
    path.value = file.path;
    for (const x of list.children) x.setAttribute('aria-selected', String(x === el));
  };
  const show = (items) => {
    const found = items.filter(f => f.id !== o.exclude);
    replace(list, found.length ? found.map((f, i) => {
      const el = h('div', { role: 'option', class: 'file-pick', tabindex: i ? '-1' : '0', 'aria-selected': 'false' }, thumb(f, 160), h('span', { class: 'file-pick-text' }, h('span', {}, f.name), h('span', { class: 'muted small' }, search.value.trim() ? f.path : labelSize(f) || fmt.bytes(f.size))));
      el.addEventListener('click', () => choose(f, el));
      el.addEventListener('dblclick', () => dlg.buttons.pick.click());
      return el;
    }) : emptyState({ icon: 'search', title: t('ui.table.noMatch'), compact: true }));
  };
  const load = async () => {
    ctrl?.abort();
    ctrl = new AbortController();
    const { signal } = ctrl;
    const q = search.value.trim();
    replace(list, loading());
    try {
      const page = await api.get('/library/files', { signal, query: { folder: folder.id, deep: q ? true : undefined, q: q || undefined, 'filter.kind': kinds, limit: 200 } });
      if (!signal.aborted) show(page.items);
    } catch (e) { if (!isAbort(e)) replace(list, errorNotice(e, load)); }
  };
  list.addEventListener('keydown', (e) => {
    const items = [...list.querySelectorAll('[role=option]')];
    const i = items.indexOf(/** @type {any} */ (document.activeElement));
    const to = { ArrowDown: i + 1, ArrowUp: i - 1, Home: 0, End: items.length - 1 }[e.key];
    if (to !== undefined && items[to]) { e.preventDefault(); items[to].focus(); items[to].click(); }
    else if (e.key === ' ' && i >= 0) { e.preventDefault(); items[i].click(); }
  });
  const later = debounce(load, 250);
  search.addEventListener('input', later);
  path.addEventListener('input', () => { picked = null; });
  const view = tree({ ...folderTree(() => folders), label: t('library.folders'), selected: folder.id, path: folders.chain(folder.id).map(f => f.id), onSelect: (n) => { folder = n; load(); } });
  const dlg = dialog({
    title: o.title, icon: 'file', size: 'wide', isDirty: () => false, onClose: () => { later.cancel(); ctrl?.abort(); },
    body: h('div', { class: 'file-picker' }, view, h('div', { class: 'stack' }, search, list), h('label', { class: 'file-pick-path' }, h('span', { class: 'field-label' }, t('library.pick.path')), path)),
    actions: [{ label: 'ui.common.cancel', value: null }, {
      id: 'pick', label: o.confirmLabel || 'ui.common.ok', kind: 'primary', submit: true,
      onClick: async (ctrlDlg) => {
        const typed = path.value.trim().replace(/^\/+/, '');
        if (!picked && !typed) { ctrlDlg.setError(t('library.pick.first')); return false; }
        const file = picked || await api.get('/library/files/find', { query: { path: typed } });
        if (o.kinds?.length && !o.kinds.includes(file.kind)) { ctrlDlg.setError(t('library.pick.wrongKind')); return false; }
        return file;
      },
    }],
  });
  load();
  return await dlg.closed || null;
}
