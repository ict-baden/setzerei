// SPDX-License-Identifier: MIT
// Papierkorb der Ablage: zurückholen, endgültig löschen, leeren.

import { t, api, ago, can, confirm, confirmDangerous, dataList, icon, h, pageHeader, person, showBulkResult, toast } from '../kit.js';
import { pickFolder } from '../library.js';
import { libraryInfo } from './library-actions.js';

export default {
  id: 'library.trash', route: '/vorlagen/papierkorb', nav: { section: 'templates', label: 'library.trash.title', icon: 'trash', order: 80, permission: 'library.trashView' },
  async render(el, ctx) {
    const rules = await libraryInfo(true);
    const restorable = can('library.trashRestore');
    const purgeable = can('library.trashPurge');
    /** Fehlt der alte Ordner, muss ein neuer her; er gilt dann nur für die Einträge, die keinen mehr haben. */
    async function restore(rows) {
      const lost = rows.filter(r => r.originMissing);
      const rest = rows.filter(r => !r.originMissing);
      let results = [];
      if (lost.length) {
        const target = await pickFolder({ title: t('library.trash.pickFolder', { count: lost.length }), confirmLabel: 'library.trash.restoreHere', right: 'write' });
        if (!target) return null;
        results = (await api.post('/library/trash/restore', { ids: lost.map(r => r.id), targetFolderId: target.id })).results;
      }
      if (rest.length) results = results.concat((await api.post('/library/trash/restore', { ids: rest.map(r => r.id) })).results);
      return { results };
    }
    const purgeText = (rows) => (rows.length === 1 ? t('library.trash.purgeOne', { name: rows[0].name }) : t('library.trash.purgeText', { count: rows.length }));
    const list = dataList({
      id: 'library.trash', ctx, path: '/library/trash', live: 'library', sort: '-deletedAt', label: t('library.trash.title'),
      columns: [
        { key: 'name', label: 'library.field.name', primary: true, sort: true, minWidth: 200, render: (r) => h('span', { class: 'row name-cell' }, icon(r.kind === 'folder' ? 'folder' : 'file', { size: 16 }), r.name) },
        { key: 'path', label: 'library.trash.from', sort: true, width: 220, hideBelow: 700, render: (r) => h('span', { class: r.originMissing ? 'muted' : undefined, title: r.originMissing ? t('library.trash.originMissing') : undefined }, r.path || t('library.root'), r.originMissing ? ' (' + t('library.trash.gone') + ')' : ''), under: (r) => r.path || t('library.root') },
        { key: 'fileCount', label: 'library.files', align: 'end', format: 'integer', width: 90, hideBelow: 1000 },
        { key: 'deletedAt', label: 'library.trash.deletedAt', sort: true, sortDesc: true, width: 150, hideBelow: 480, render: (r) => ago(r.deletedAt), under: (r) => ago(r.deletedAt) },
        { key: 'deletedBy', label: 'library.trash.deletedBy', width: 180, hideBelow: 800, render: (r) => person(r.deletedBy) },
        ...(rules.trashDays ? [{ key: 'purgeAt', label: 'library.trash.purgeAt', width: 150, hideBelow: 900, render: (r) => ago(r.purgeAt) }] : []),
      ],
      filters: [
        { name: 'kind', type: 'select', label: 'library.field.kind', pinned: true, options: ['file', 'folder'].map(x => ({ value: x, label: 'library.' + x })) },
        { name: 'deletedAt', type: 'period', label: 'library.trash.deletedAt', pinned: true },
      ],
      empty: { icon: 'trash', title: t('library.trash.empty'), text: t('library.trash.emptyText') },
      rowActions: (r) => [
        restorable && { label: 'library.trash.restore', icon: 'undo', onClick: async () => { try { const x = await restore([r]); if (x) { showBulkResult(x, () => r.name, 'library.done.restored'); list.reload(); } } catch (e) { toast(e); } } },
        purgeable && { label: 'library.trash.purge', icon: 'trash', danger: true, onClick: async () => {
          if (!await confirm({ title: t('library.trash.purge'), text: purgeText([r]), confirmLabel: 'library.trash.purge', danger: true })) return;
          try { showBulkResult(await api.post('/library/trash/purge', { ids: [r.id] }), () => r.name, 'library.done.purged'); list.reload(); } catch (e) { toast(e); }
        } },
      ],
      bulk: [
        { id: 'restore', label: 'library.trash.restore', icon: 'undo', permission: 'library.trashRestore', done: 'library.done.restored', run: (_ids, rows) => restore(rows) },
        { id: 'purge', label: 'library.trash.purge', icon: 'trash', danger: true, permission: 'library.trashPurge', done: 'library.done.purged', confirm: (rows) => ({ title: t('library.trash.purge'), text: purgeText(rows), confirmLabel: 'library.trash.purge' }), run: (ids) => api.post('/library/trash/purge', { ids }) },
      ],
    });
    async function empty() {
      if (!await confirmDangerous({ title: t('library.trash.emptyAll'), text: t('library.trash.emptyAllText'), typeToConfirm: t('library.trash.title'), confirmLabel: 'library.trash.emptyAll' })) return;
      try { const r = await api.post('/library/trash/empty'); toast(t('library.done.purged', { count: r.count }), 'success'); list.reload(); } catch (e) { toast(e); }
    }
    ctx.onQuery(list.applyQuery);
    el.append(pageHeader({ title: t('library.trash.title'), subtitle: rules.trashDays ? t('library.trash.introDays', { days: rules.trashDays }) : t('library.trash.intro'), actions: [purgeable && { label: 'library.trash.emptyAll', icon: 'trash', onClick: empty }] }), list);
  },
};
