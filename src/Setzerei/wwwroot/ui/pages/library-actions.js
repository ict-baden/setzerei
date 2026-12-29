// SPDX-License-Identifier: MIT
// Was man mit Dateien und Ordnern der Ablage tun kann: Menüs, Rückfragen, Aufrufe. Neu gezeichnet wird über das Live-Ereignis „library“.

import { t, h, api, seg, can, confirm, copyText, dialog, download, fileDrop, form, isAbort, showBulkResult, toast, upload } from '../kit.js';
import { getFileActions, getFolderActions } from '../registry.js';
import { ROOT, fileHref, folderHref, loadFolders, pickFolder, problemNotice, templateProblems } from '../library.js';
import { renameWarning, usageWarning } from '../usage.js';
import { uploadFiles } from './library-upload.js';

const url = (f, rest = '') => '/library/files/' + seg(f.id) + rest;

/** Regeln der Ablage, je Sitzung einmal geladen; nach einer Änderung der Einstellungen neu. */
let info = null;
export function libraryInfo(fresh = false) {
  if (fresh) info = null;
  info ??= api.get('/library/info', { background: true }).catch((e) => { info = null; throw e; });
  return info;
}

/** Meldet einen Fehler; bei Vorlagen mit dem ersten Grund. */
export function fail(e) {
  if (isAbort(e)) return;
  const reasons = templateProblems(e);
  toast(e, 'error');
  if (reasons.length) toast(reasons[0], 'error');
}

/** Führt fn aus und meldet einen Fehler. Ergebnis oder null. */
async function attempt(fn) {
  try { return await fn() ?? true; } catch (e) { fail(e); return null; }
}

/** Schickt den Inhalt einer Datei; nimmt der Server eine Vorlage nicht an, stehen alle Gründe im Dialog. */
async function send(dlg, work) {
  try { return await work(); } catch (e) {
    if (!templateProblems(e).length) throw e;
    dlg.setError(problemNotice(e));
    return false;
  }
}

/** Sagt, was aus hochgeladenem Inhalt wurde. r: { result, file } */
function stored(r, texts) {
  const same = r.result === 'unchanged';
  toast(t(same ? texts.unchanged : texts.revised, { name: r.file.name, revision: r.file.revision }), same ? 'info' : 'success');
  return r;
}

// ---------- Eine Datei ----------

export const downloadFile = (f, revision) => attempt(() => download(url(f, '/content'), { query: { revision } }));

export async function checkOut(f) {
  const r = await attempt(() => api.post(url(f, '/checkout')));
  if (r) toast(t('library.done.checkedOut', { name: f.name }), 'success', { action: { label: 'library.action.download', onClick: () => downloadFile(f) } });
  return r;
}

/** Einchecken: den gespeicherten Zwischenstand oder die bearbeitete Datei vom eigenen Rechner. */
export async function checkIn(f) {
  const rules = await attempt(() => libraryInfo());
  if (!rules) return null;
  const saved = f.checkedOut?.savedAt;
  let file = null;
  const picked = h('p', { class: 'muted small', 'aria-live': 'polite' }, saved ? t('library.checkIn.saved') : t('library.checkIn.none'));
  const drop = fileDrop({ compact: true, accept: [f.name.slice(f.name.lastIndexOf('.'))], maxBytes: rules.maxFileBytes, text: t('library.checkIn.drop'), onFiles: ([x]) => { file = x; picked.textContent = t('library.checkIn.picked', { name: x.name }); } });
  const comment = form({ fields: [{ name: 'comment', type: 'textarea', label: 'library.field.comment', rows: 2, maxLength: 1000, optional: !rules.commentRequired, help: 'library.checkIn.commentHelp' }] });
  const r = await dialog({
    title: t('library.checkIn.title', { name: f.name }), icon: 'upload', isDirty: () => !!file || comment.isDirty(), initialFocus: 'textarea',
    body: h('div', { class: 'stack' }, drop, picked, comment),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'library.action.checkIn', kind: 'primary', submit: true, onClick: async (dlg) => {
      const v = comment.getValues();
      if (!v.ok) return false;
      return await send(dlg, () => upload(url(f, '/checkin'), file || new Blob([]), { query: { comment: v.values.comment || undefined } }));
    } }],
  }).closed;
  return r && stored(r, { revised: 'library.done.checkedIn', unchanged: 'library.done.checkedInSame' });
}

export async function discard(f) {
  if (!await confirm({ title: t('library.action.discard'), text: t(f.checkedOut?.savedAt ? 'library.discard.saved' : 'library.discard.text', { name: f.name }), confirmLabel: 'library.discard.confirm', danger: true })) return null;
  return attempt(() => api.post(url(f, '/discard')));
}

export async function release(f) {
  if (!await confirm({ title: t('library.action.release'), text: t('library.release.text', { name: f.name, owner: f.checkedOut?.by?.name || '?' }), confirmLabel: 'library.release.confirm', danger: true })) return null;
  return attempt(() => api.post(url(f, '/release')));
}

/** Neue Revision aus einer Datei des eigenen Rechners. */
export async function newRevision(f) {
  const rules = await attempt(() => libraryInfo());
  if (!rules) return null;
  let file = null;
  const picked = h('p', { class: 'muted small', 'aria-live': 'polite' });
  const drop = fileDrop({ compact: true, accept: [f.name.slice(f.name.lastIndexOf('.'))], maxBytes: rules.maxFileBytes, onFiles: ([x]) => { file = x; picked.textContent = t('library.checkIn.picked', { name: x.name }); } });
  const comment = form({ fields: [{ name: 'comment', type: 'textarea', label: 'library.field.comment', rows: 2, maxLength: 1000, optional: !rules.commentRequired, help: 'library.checkIn.commentHelp' }] });
  const r = await dialog({
    title: t('library.newRevision.title', { name: f.name }), icon: 'upload', isDirty: () => !!file || comment.isDirty(), body: h('div', { class: 'stack' }, drop, picked, comment),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'library.action.upload', kind: 'primary', submit: true, onClick: async (dlg) => {
      const v = comment.getValues();
      if (!v.ok) return false;
      if (!file) { dlg.setError(t('library.newRevision.pick')); return false; }
      return await send(dlg, () => upload(url(f, '/content'), file, { method: 'PUT', version: f.version, query: { comment: v.values.comment || undefined } }));
    } }],
  }).closed;
  return r && stored(r, { revised: 'library.done.revised', unchanged: 'library.done.unchanged' });
}

/** Macht eine Fassung wieder zur neuesten. o: { title, text, confirm, icon }, wenn es für die Person um etwas anderes geht als Zurücksetzen. */
export async function rollback(f, revision, o = {}) {
  const rules = await attempt(() => libraryInfo());
  if (!rules) return null;
  const comment = form({ fields: [{ name: 'comment', type: 'textarea', label: 'library.field.comment', rows: 2, maxLength: 1000, optional: !rules.commentRequired }] });
  const r = await dialog({
    title: o.title || t('library.rollback.title', { revision }), icon: o.icon || 'undo', size: 'small', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, o.text || t('library.rollback.text', { name: f.name, revision })), comment),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: o.confirm || 'library.action.rollback', kind: 'primary', submit: true, onClick: async () => {
      const v = comment.getValues();
      return v.ok ? await api.post(url(f, '/rollback'), { revision, comment: v.values.comment || null }) : false;
    } }],
  }).closed;
  if (r) toast(t('library.done.revised', { name: r.name, revision: r.revision }), 'success');
  return r;
}

/** Ordnet einen Fehler den Feldern zu; was dort nicht hinpasst, wirft es weiter. */
function shown(f, e) {
  if (e.key === 'common.nameTaken') { f.setError('name', t('common.nameTaken')); f.input('name')?.focus(); return false; }
  if (!Object.keys(e.fields || {}).length || f.setErrors(e).length) throw e;
  return false;
}

/** Name, Bemerkung und Schlagwörter einer Datei oder eines Ordners ändern. */
async function editItem({ title, icon, item, path, nameHint, nameOnly }) {
  const values = { name: nameHint ? item.name.slice(0, -nameHint.length) : item.name, description: item.description, tags: item.tags || [] };
  const known = nameOnly ? [] : (await attempt(() => api.get('/library/tags', { background: true })))?.items || [];
  const f = form({ values, fields: [
    { name: 'name', type: 'text', label: 'library.field.name', maxLength: 180, unit: nameHint || undefined },
    ...(nameOnly ? [] : [
      { name: 'description', type: 'textarea', label: 'library.field.description', rows: 3, maxLength: 2000, optional: true },
      { name: 'tags', type: 'chips', label: 'library.field.tags', optional: true, max: 50, help: 'library.field.tagsHelp', suggestions: known.map(x => x.name) },
    ]),
  ] });
  return dialog({
    title, icon, size: nameOnly ? 'small' : 'normal', body: h('div', { class: 'stack' }, f, renameWarning('/library', 'folderId' in item ? input([item], []) : input([], [item]))), isDirty: () => f.isDirty(),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
      if (!f.getValues().ok) return false;
      const changes = f.changes();
      if (!Object.keys(changes).length) return null;
      if (changes.name) changes.name += nameHint || '';
      try { return await api.patch(path, changes, { version: item.version }); } catch (e) { return shown(f, e); }
    } }],
  }).closed;
}

const extension = (name) => { const i = name.lastIndexOf('.'); return i > 0 ? name.slice(i) : ''; };
export const renameFile = (f) => editItem({ title: t('library.action.rename'), icon: 'edit', item: f, path: url(f), nameHint: extension(f.name), nameOnly: true });
export const editFile = (f) => editItem({ title: t('library.editFile'), icon: 'edit', item: f, path: url(f), nameHint: extension(f.name) });

/** Stilllegen oder wieder aktivieren, beides mit Rückfrage und Grund: Der steht im Verlauf. */
export async function retire(f, on) {
  const what = on ? 'library.retire.' : 'library.activate.';
  const used = on ? await usageWarning('/library', input([f], [])) : null;
  const reason = form({ fields: [{ name: 'comment', type: 'textarea', label: 'library.retire.reason', rows: 2, maxLength: 1000, optional: true }] });
  const r = await dialog({
    title: t(what + 'title', { name: f.name }), icon: on ? 'block' : 'check', size: 'small', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t(what + 'text')), used, reason),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: on ? 'library.action.retire' : 'library.action.activate', kind: 'primary', submit: true, onClick: async () => {
      const v = reason.getValues();
      return v.ok ? await api.patch(url(f), { retired: on, comment: v.values.comment }, { version: f.version }) : false;
    } }],
  }).closed;
  if (r) toast(t(on ? 'library.done.retired' : 'library.done.activated', { name: f.name }), 'success');
  return r;
}

// ---------- Mehrere Dateien und Ordner ----------

const input = (files, folders, target) => ({ fileIds: files.map(f => f.id), folderIds: folders.map(f => f.id), targetFolderId: target });
const nameOf = (files, folders) => { const names = new Map([...files, ...folders].map(x => [x.id, x.name])); return (id) => names.get(id) || id; };

/** Sagt, was aus dem Verschieben oder Kopieren wurde, auch wenn Namen eine laufende Nummer bekamen. */
function transferred(r, files, folders, doneKey, action) {
  const done = r.results.filter(x => x.ok);
  if (r.results.some(x => !x.ok)) { showBulkResult(r, nameOf(files, folders), doneKey); return; }
  const was = nameOf(files, folders);
  const renamed = done.filter(x => x.name && x.name !== was(x.id));
  toast(renamed.length ? t('library.done.renamed', { count: done.length, name: renamed[0].name }) : t(doneKey, { count: done.length }), 'success', action ? { action } : {});
}

/** Verschiebt nach target (Kennung, null = Wurzel) und bietet an, es zurückzunehmen. */
export async function moveTo(files, folders, target) {
  files = files.filter(f => (f.folderId || null) !== target);
  folders = folders.filter(f => (f.parentId === ROOT || !f.parentId ? null : f.parentId) !== target);
  if (!files.length && !folders.length) return null;
  const r = await attempt(() => api.post('/library/move', input(files, folders, target)));
  if (!r) return null;
  // zurück an die alten Orte, je Herkunft ein Aufruf
  const origins = new Map();
  const moved = new Set(r.results.filter(x => x.ok).map(x => x.id));
  for (const [list, of] of [[files, (f) => f.folderId], [folders, (f) => (f.parentId === ROOT ? null : f.parentId)]]) for (const x of list) if (moved.has(x.id)) {
    const from = of(x) || '';
    if (!origins.has(from)) origins.set(from, [[], []]);
    origins.get(from)[list === files ? 0 : 1].push(x);
  }
  transferred(r, files, folders, 'library.done.moved', { label: 'library.undo', onClick: () => attempt(async () => {
    for (const [from, [a, b]] of origins) { const back = await api.post('/library/move', input(a, b, from || null)); if (back.results.some(x => !x.ok)) showBulkResult(back, nameOf(a, b), 'library.done.moved'); }
  }) });
  return r;
}

export async function move(files, folders = [], model) {
  const target = await pickFolder({ note: renameWarning('/library', input(files, folders)), title: t('library.move.title', { count: files.length + folders.length }), confirmLabel: 'library.action.moveHere', right: 'write', exclude: folders.map(f => f.id), start: files[0]?.folderId ?? folders[0]?.parentId, folders: model });
  return target ? moveTo(files, folders, target.id) : null;
}

export async function copyTo(files, folders, target) {
  const r = await attempt(() => api.post('/library/copy', input(files, folders, target)));
  if (r) transferred(r, files, folders, 'library.done.copied');
  return r;
}

/** Was das Kopieren in diesen Ordner für die Freigabe heißt; leer, solange weder dort noch hier ein Ablauf gilt. */
function copyHint(files, folders, model, target) {
  if (target.workflowId) return t(folders.length ? 'library.copy.intoWorkflowFolders' : 'library.copy.intoWorkflow');
  const governed = files.some(f => model.get(f.folderId)?.workflowId) || model.all.some(f => f.workflowId && model.within(f.id, folders.map(x => x.id)));
  return governed ? t(folders.length ? 'library.copy.outOfWorkflowFolders' : 'library.copy.outOfWorkflow') : '';
}

export async function copy(files, folders = [], model) {
  model ??= await attempt(() => loadFolders());
  if (!model) return null;
  const target = await pickFolder({ hint: (f) => copyHint(files, folders, model, f), title: t('library.copy.title', { count: files.length + folders.length }), confirmLabel: 'library.action.copyHere', right: 'write', exclude: folders.map(f => f.id), start: files[0]?.folderId ?? folders[0]?.parentId, folders: model });
  return target ? copyTo(files, folders, target.id) : null;
}

export async function remove(files, folders = []) {
  if (!files.length && !folders.length) return null;
  const one = files.length + folders.length === 1 ? (files[0] || folders[0]).name : null;
  const rules = await attempt(() => libraryInfo());
  if (!rules) return null;
  const text = one ? t(folders.length ? 'library.delete.folder' : 'library.delete.file', { name: one }) : t('library.delete.several', { count: files.length + folders.length });
  const used = await usageWarning('/library', input(files, folders));
  if (!await confirm({ title: t('library.delete.title'), text: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, text), used, h('p', { class: 'muted small' }, rules.trashDays ? t('library.delete.trashDays', { days: rules.trashDays }) : t('library.delete.trash'))), confirmLabel: 'ui.common.delete', danger: true })) return null;
  const r = await attempt(() => api.post('/library/delete', input(files, folders)));
  if (r) showBulkResult(r, nameOf(files, folders), 'library.done.deleted');
  return r;
}

/** Mehreres als ZIP, eine einzelne Datei als sie selbst. */
export async function downloadItems(files, folders = []) {
  if (files.length === 1 && !folders.length) return downloadFile(files[0]);
  const stop = toast(t('library.downloading'), 'info', { duration: 60_000 });
  try { return await attempt(() => download('/library/downloads', { method: 'POST', body: input(files, folders) })); } finally { stop(); }
}

export async function copyLink(hash) {
  if (await attempt(() => copyText(location.origin + location.pathname + hash))) toast(t('library.done.linkCopied'), 'success');
}

// ---------- Ordner ----------

const parentOf = (folder) => (folder.id === ROOT ? null : folder.id);

export async function createFolder(parent) {
  const f = form({ fields: [{ name: 'name', type: 'text', label: 'library.field.name', maxLength: 180 }] });
  return dialog({
    title: t('library.folder.create'), icon: 'folder', size: 'small', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await api.post('/library/folders', { name: v.values.name, parentId: parentOf(parent) }); } catch (e) { return shown(f, e); }
    } }],
  }).closed;
}
export const renameFolder = (f) => editItem({ title: t('library.action.rename'), icon: 'edit', item: f, path: '/library/folders/' + seg(f.id), nameOnly: true });
export const editFolder = (f) => editItem({ title: t('library.editFolder'), icon: 'folder', item: f, path: '/library/folders/' + seg(f.id) });

/** Menü eines Ordners. model: Ordner der Ablage; ctx: Seite. */
export function folderMenu(folder, model, ctx) {
  const may = (right) => folder.rights.includes(right);
  const top = folder.id === ROOT;
  return [
    may('write') && { label: 'library.action.uploadHere', icon: 'upload', onClick: () => uploadFiles({ folder, info: libraryInfo }) },
    may('write') && { label: 'library.folder.create', icon: 'plus', onClick: async () => { const f = await createFolder(folder); if (f?.id) ctx.navigate(folderHref(f.id)); } },
    may('read') && { label: 'library.action.downloadFolder', icon: 'download', onClick: () => (top ? downloadItems([], model.children(ROOT)) : downloadItems([], [folder])), disabled: top && !model.children(ROOT).length },
    may('read') && can('library.import') && { label: 'exchange.archive.action', icon: 'package', onClick: async () => (await import('./exchange-import.js')).exportArchive(top ? {} : { folderIds: [folder.id], name: folder.name }) },
    { label: 'library.action.copyLink', icon: 'link', onClick: () => copyLink(folderHref(folder.id)) },
    null,
    ...(top ? [] : [
      may('manage') && { label: 'library.editFolder', icon: 'edit', onClick: () => editFolder(folder) },
      may('delete') && { label: 'library.action.move', icon: 'folder', onClick: () => move([], [folder], model) },
      may('read') && { label: 'library.action.copy', icon: 'copy', onClick: () => copy([], [folder], model) },
    ]),
    ...(top ? [] : getFolderActions().filter(a => (!a.permission || can(a.permission)) && (!a.visible || a.visible(folder))).map(a => ({ label: a.label, icon: a.icon, onClick: () => attempt(() => a.run(folder)) }))),
    may('read') && { label: 'library.report.action', icon: 'report', onClick: async () => (await import('./library-report.js')).reportDialog([], folder) },
    may('see') && can(['approval.view', 'approval.manage']) && { label: 'approval.folder.open', icon: 'check', onClick: async () => (await import('./approval-folder.js')).folderWorkflow(folder) },
    can('roles.manage') && { label: 'library.rights.open', icon: 'shield', onClick: async () => (await import('./library-rights.js')).folderRights(folder) },
    null,
    !top && may('delete') && { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: () => remove([], [folder]) },
  ].filter((x, i, a) => x || (x === null && a.slice(i + 1).some(Boolean)));
}

// ---------- Menü einer Datei ----------

/** Angemeldete Aktionen anderer Module, die zu dieser Datei passen. */
export function moduleActions(f, primary) {
  return getFileActions().filter(a => !!a.primary === primary && (!a.permission || can(a.permission)) && (!a.visible || a.visible(f)))
    .map(a => ({ label: a.label, icon: a.icon, quiet: a.quiet, onClick: () => (a.href ? location.assign(a.href(f)) : attempt(() => a.run(f))) }));
}

/**
 * Menü einer Datei. rights: Rechte an ihrem Ordner; hinter den Einträgen prüft der Server noch einmal.
 * @param {object} f
 * @param {{rights: string[], model?: object, open?: boolean}} o open: Eintrag „Öffnen“ zeigen (in Listen)
 */
export function fileMenu(f, o) {
  const may = (right) => o.rights.includes(right);
  const lock = f.checkedOut;
  const free = !lock || lock.mine;
  const write = may('write') && free;
  return [
    // was man mit der Datei meistens tut, zuerst; auf ihrer eigenen Seite ist es ein Knopf
    ...(o.open ? moduleActions(f, true) : []),
    o.open && { label: 'library.action.open', icon: 'external', onClick: () => location.assign(fileHref(f.id)) },
    ...moduleActions(f, false),
    may('read') && { label: 'library.action.download', icon: 'download', onClick: () => downloadFile(f) },
    may('read') && f.kind === 'template' && { label: 'library.report.action', icon: 'report', onClick: async () => (await import('./library-report.js')).reportDialog([f]) },
    { label: 'library.action.copyLink', icon: 'link', onClick: () => copyLink(fileHref(f.id)) },
    null,
    may('write') && !lock && { label: 'library.action.checkOut', icon: 'lock', onClick: () => checkOut(f) },
    may('write') && lock?.mine && { label: 'library.action.checkIn', icon: 'upload', onClick: () => checkIn(f) },
    lock?.mine && { label: 'library.action.discard', icon: 'undo', onClick: () => discard(f) },
    may('manage') && lock && !lock.mine && { label: 'library.action.release', icon: 'unlock', onClick: () => release(f) },
    write && !lock && { label: 'library.action.newRevision', icon: 'upload', onClick: () => newRevision(f) },
    null,
    write && { label: 'library.action.rename', icon: 'edit', hint: 'F2', onClick: () => renameFile(f) },
    write && may('delete') && { label: 'library.action.move', icon: 'folder', onClick: () => move([f], [], o.model) },
    may('read') && { label: 'library.action.copy', icon: 'copy', onClick: () => copy([f], [], o.model) },
    may('manage') && free && { label: f.retired ? 'library.action.activate' : 'library.action.retire', icon: f.retired ? 'check' : 'block', onClick: () => retire(f, !f.retired) },
    null,
    may('delete') && free && { label: 'ui.common.delete', icon: 'trash', danger: true, hint: t('library.key.delete'), onClick: () => remove([f]) },
  ].filter((x, i, a) => x || (x === null && a.slice(i + 1).some(Boolean)));
}

export { loadFolders, uploadFiles };
