// SPDX-License-Identifier: MIT
// Hochladen vieler Dateien und ganzer Ordner: Fortschritt je Datei, Anhalten, Wiederholen, Entscheidung bei vergebenen Namen.

import { t, h, replace, button, checkFile, chip, dialog, errorText, fileDrop, fmt, form, icon, isAbort, notice, progress, toast, upload } from '../kit.js';
import { ROOT, templateProblems } from '../library.js';

/** So viele Dateien laufen gleichzeitig. Mit Unterordnern eine: Sie legt den Ordner an, den die nächste braucht. */
const PARALLEL = 3;

/** Aus Dateien eines Auswahlfelds für ganze Ordner: Unterordner steht in webkitRelativePath. */
const withPath = (file) => ({ file, path: (file.webkitRelativePath || '').split('/').slice(0, -1).join('/') });

/**
 * Dialog zum Hochladen.
 * @param {{folder: object, info: () => Promise<object>, files?: Array<{file: File, path: string}>}} o folder: Ziel; files: schon gewählte
 */
export async function uploadFiles(o) {
  let rules;
  try { rules = await o.info(); } catch (e) { toast(e); return; }
  const rows = [];
  let started = false;
  let paused = false;
  let changed = 0;
  const list = h('ul', { class: 'upload-list' });
  const summary = h('div', { 'aria-live': 'polite' });
  const comment = form({ fields: [{ name: 'comment', type: 'textarea', label: 'library.field.comment', rows: 2, maxLength: 1000, optional: true, help: rules.commentRequired ? 'library.upload.commentRequired' : 'library.upload.commentHelp' }] });
  const accept = rules.extensions;

  const take = (files) => {
    for (const { file, path } of files) {
      if (rows.some(r => r.file.name === file.name && r.path === path && r.state !== 'done')) continue;
      const row = { file, path, state: 'waiting', el: h('li', { class: 'upload-row' }), bar: progress({ value: 0, max: 1 }), ctrl: null, error: null };
      try { checkFile(file, { accept, maxBytes: rules.maxFileBytes }); } catch (e) { row.state = 'refused'; row.error = e; }
      rows.push(row);
      list.append(row.el);
      draw(row);
    }
    update();
    if (started) pump();
  };
  const drop = fileDrop({ multiple: true, text: t('library.upload.drop'), onFiles: (files) => take(files.map(file => ({ file, path: '' }))), onDropped: take });
  const folderInput = h('input', { type: 'file', class: 'sr-only', tabindex: '-1', 'aria-hidden': 'true', webkitdirectory: true, multiple: true });
  folderInput.addEventListener('change', () => { take([.../** @type {any} */ (folderInput).files].map(withPath)); folderInput.value = ''; });

  const STATE = {
    done: (r) => chip(t('library.upload.' + r.result, { revision: r.revision }), { tone: r.result === 'unchanged' ? undefined : 'good', icon: 'check' }),
    skipped: () => chip(t('library.upload.skipped')),
    refused: () => chip(t('library.upload.refused'), { tone: 'critical', icon: 'error' }),
    failed: () => chip(t('library.upload.failed'), { tone: 'critical', icon: 'error' }),
    conflict: () => chip(t('library.upload.conflict'), { tone: 'warning', icon: 'alert' }),
  };
  function draw(r) {
    const act = (label, ic, onClick) => button({ title: label, icon: ic, size: 'small', kind: 'ghost', onClick });
    const reasons = r.error ? templateProblems(r.error) : [];
    replace(r.el,
      h('div', { class: 'upload-main' }, icon('file', { size: 16 }), h('span', { class: 'upload-name' }, r.path ? h('span', { class: 'muted' }, r.path + '/') : null, r.file.name),
        r.state === 'waiting' ? h('span', { class: 'muted small' }, fmt.bytes(r.file.size)) : r.state === 'running' ? r.bar : STATE[r.state](r),
        r.state === 'running' ? act('library.upload.stop', 'stop', () => r.ctrl.abort())
          : r.state === 'failed' || r.state === 'skipped' ? act('ui.common.retry', 'refresh', () => { r.state = 'waiting'; r.error = null; draw(r); update(); pump(); })
            : r.state === 'waiting' || r.state === 'refused' ? act('ui.common.remove', 'close', () => { rows.splice(rows.indexOf(r), 1); r.el.remove(); update(); }) : null),
      r.error && r.state !== 'conflict' ? h('div', { class: 'upload-error small' }, errorText(r.error), reasons.length ? h('ul', { class: 'result-list' }, reasons.map(x => h('li', {}, x))) : null) : null,
      r.state === 'conflict' ? h('div', { class: 'upload-choice' }, button({ label: 'library.upload.asRevision', size: 'small', onClick: () => decide([r], 'revision') }), button({ label: 'library.upload.keepBoth', size: 'small', onClick: () => decide([r], 'rename') }), button({ label: 'library.upload.skip', size: 'small', kind: 'ghost', onClick: () => skip([r]) })) : null);
  }
  function decide(some, conflict) {
    if (conflict === 'revision' && rules.commentRequired && !comment.raw().comment) { comment.setError('comment', t('library.commentRequired')); comment.focusFirst(); return; }
    for (const r of some) { r.conflict = conflict; r.state = 'waiting'; r.error = null; draw(r); }
    update();
    pump();
  }
  function skip(some) { for (const r of some) { r.state = 'skipped'; r.error = null; draw(r); } update(); }

  async function send(r) {
    r.state = 'running';
    r.ctrl = new AbortController();
    r.bar.set(0, 1);
    draw(r);
    try {
      const x = await upload('/library/files', r.file, {
        signal: r.ctrl.signal, onProgress: (sent, total) => r.bar.set(sent, total),
        query: { folder: o.folder.id === ROOT ? undefined : o.folder.id, path: r.path || undefined, name: r.file.name, conflict: r.conflict || undefined, comment: comment.raw().comment?.trim() || undefined },
      });
      r.state = 'done';
      r.result = x.result;
      r.revision = x.file.revision;
      if (x.result !== 'unchanged') changed++;
    } catch (e) {
      if (isAbort(e)) r.state = 'skipped';
      else { r.state = e.key === 'common.nameTaken' ? 'conflict' : 'failed'; r.error = e; }
    }
    draw(r);
    update();
    pump();
  }
  function pump() {
    if (!started || paused) return;
    const limit = rows.some(r => r.path) ? 1 : PARALLEL;
    for (const r of rows) {
      if (rows.filter(x => x.state === 'running').length >= limit) return;
      if (r.state === 'waiting') send(r);
    }
  }
  const count = (state) => rows.filter(r => r.state === state).length;
  function update() {
    const open = count('waiting') + count('running');
    const conflicts = rows.filter(r => r.state === 'conflict');
    dlg.buttons.start.hidden = started && !open;
    dlg.buttons.start.disabled = !rows.some(r => r.state === 'waiting') && !started;
    dlg.buttons.start.querySelector('.btn-label').textContent = t(!started ? 'library.action.upload' : paused ? 'library.upload.resume' : 'library.upload.pause');
    dlg.buttons.close.querySelector('.btn-label').textContent = t(started && !open ? 'ui.common.close' : 'ui.common.cancel');
    const finished = started && !open;
    replace(summary,
      conflicts.length > 1 ? notice('warning', t('library.upload.conflicts', { count: conflicts.length }), [{ label: 'library.upload.asRevision', onClick: () => decide(conflicts, 'revision') }, { label: 'library.upload.keepBoth', onClick: () => decide(conflicts, 'rename') }, { label: 'library.upload.skip', kind: 'ghost', onClick: () => skip(conflicts) }]) : null,
      finished && !conflicts.length ? notice(count('failed') + count('refused') ? 'warning' : 'success', t('library.upload.finished', { done: count('done'), rest: rows.length - count('done') })) : null,
      started && open ? h('p', { class: 'muted small' }, t('library.upload.progress', { done: count('done'), total: rows.length })) : null);
  }

  const dlg = dialog({
    title: t('library.upload.title', { folder: o.folder.name }), icon: 'upload', size: 'wide', isDirty: () => rows.some(r => r.state === 'waiting' || r.state === 'running' || r.state === 'conflict'),
    body: h('div', { class: 'stack' }, drop, h('div', { class: 'row' }, button({ label: 'library.upload.pickFolder', icon: 'folderOpen', size: 'small', kind: 'quiet', onClick: () => folderInput.click() }), folderInput), summary, list, comment),
    onClose: () => { paused = true; for (const r of rows) r.ctrl?.abort(); },
    actions: [
      { id: 'close', label: 'ui.common.cancel', value: null },
      { id: 'start', label: 'library.action.upload', kind: 'primary', submit: true, onClick: () => {
        if (!started) { if (!comment.getValues().ok) return false; started = true; } else paused = !paused;
        update();
        pump();
        return false;
      } },
    ],
  });
  if (o.files?.length) take(o.files); else update();
  await dlg.closed;
  return changed;
}
