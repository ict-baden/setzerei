// SPDX-License-Identifier: MIT
// Ablauf eines Ordners: geerbt, keiner oder ein eigener, mit Vorschau, was das für vorhandene Dateien heißt.

import { t, h, replace, api, seg, can, debounce, dialog, form, isAbort, notice, shownName, toast } from '../kit.js';
import { WORKFLOWS } from './approval-common.js';

/** Öffnet den Dialog. folder: Ordner aus dem Modell der Ablage. */
export async function folderWorkflow(folder) {
  const path = '/approval/folders/' + seg(folder.id);
  let now;
  try { now = await api.get(path); } catch (e) { toast(e); return; }
  const top = now.folderId == null;
  const inherited = now.inherited ? t('approval.folder.inheritsWorkflow', { workflow: shownName(now.inherited), folder: now.inheritedFrom?.path || t('library.root') }) : t('approval.folder.inheritsNone');
  const effect = h('div', { class: 'stack', 'aria-live': 'polite' });
  let run = 0;
  let impact = null;
  const input = () => { const v = f.raw(); return { mode: v.mode, workflowId: v.mode === 'own' ? v.workflowId : null }; };
  /** Danach gilt kein Ablauf: Entwürfe sind dann sofort druckbar. */
  const free = (x) => x.mode === 'none' || (x.mode === 'inherit' && !now.inherited);
  const same = (x) => (top && x.mode === 'none' && now.mode === 'inherit') || (x.mode === now.mode && (x.mode !== 'own' || x.workflowId === now.workflow?.id));
  const f = form({
    values: { mode: top && now.mode === 'inherit' ? 'none' : now.mode, workflowId: now.mode === 'own' ? now.workflow?.id : now.choices[0]?.id, existing: 'keep' }, disabled: !now.canChange,
    fields: [
      { name: 'mode', type: 'radio', label: 'approval.folder.mode', options: [
        top ? null : { value: 'inherit', text: t('approval.folder.inherit'), helpText: inherited },
        { value: 'own', text: t(top ? 'approval.folder.ownRoot' : 'approval.folder.own'), helpText: t('approval.folder.ownHelp'), disabled: !now.choices.length },
        { value: 'none', text: t('approval.folder.none'), helpText: t('approval.folder.noneHelp') }].filter(Boolean) },
      { name: 'workflowId', type: 'select', label: 'approval.workflow', options: now.choices.map(w => ({ value: w.id, text: shownName(w) })), visibleIf: (v) => v.mode === 'own' },
      { name: 'existing', type: 'radio', label: 'approval.folder.existing', options: [{ value: 'keep', label: 'approval.folder.keep', help: 'approval.folder.keepHelp' }, { value: 'restart', label: 'approval.folder.restart', help: 'approval.folder.restartHelp' }], visibleIf: (v) => !!impact?.released && !free(v) },
      { name: 'comment', type: 'textarea', label: 'approval.folder.reason', rows: 2, maxLength: 1000, optional: true, visibleIf: () => !!impact },
    ],
    onChange: (name) => { if (name === 'mode' || name === 'workflowId') preview(); },
  });
  const preview = debounce(async () => {
    const mine = ++run;
    const wanted = input();
    impact = null;
    if (same(wanted)) { replace(effect); f.setValues({}); return; }
    try {
      const r = await api.post(path + '/impact', wanted, { background: true });
      if (mine !== run) return;
      impact = r;
      f.setValues({}); // zeigt die Fragen, die erst jetzt Sinn haben
      replace(effect, notice(r.drafts || (r.released && !free(wanted)) ? 'warning' : 'info', [h('strong', {}, t('approval.folder.effect')), h('ul', { class: 'plain-list' },
        h('li', {}, t('approval.folder.effectFolders', { folders: r.folders, files: r.files })), r.drafts ? h('li', {}, t(free(wanted) ? 'approval.folder.effectPublished' : 'approval.folder.effectDrafts', { count: r.drafts })) : null, r.released && !free(wanted) ? h('li', {}, t('approval.folder.effectReleased', { count: r.released })) : null)]));
    } catch (e) { if (!isAbort(e) && mine === run) replace(effect, notice('error', e.message)); }
  }, 200);
  const r = await dialog({
    title: t('approval.folder.title', { folder: folder.name }), icon: 'check', onClose: () => { run++; preview.cancel(); },
    body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text muted' }, t('approval.folder.intro')), now.enabled ? null : notice('warning', t('approval.folder.disabled')), now.canChange ? null : notice('info', t('approval.folder.readOnly')), f, effect,
      can('approval.view') ? h('p', { class: 'small' }, h('a', { href: WORKFLOWS }, t('approval.folder.toWorkflows'))) : null),
    actions: now.canChange ? [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async (ctrl) => {
      const v = f.getValues();
      if (!v.ok) return false;
      const wanted = input();
      if (same(wanted)) return null;
      try { return await api.put(path, { ...wanted, existing: v.values.existing || 'keep', comment: v.values.comment || null }); } catch (e) {
        const rest = f.setErrors(e);
        if (Object.keys(e.fields || {}).length && !rest.length) return false;
        if (rest.length) { ctrl.setError(rest.join(' ')); return false; }
        throw e;
      }
    } }] : [{ label: 'ui.common.close', value: null }],
  }).closed;
  if (r) toast(t('approval.folder.saved', { folder: folder.name }), 'success');
}
