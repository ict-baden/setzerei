// SPDX-License-Identifier: MIT
// Druckergruppen als Baum: anlegen, umbenennen, verschieben (auch durch Ziehen), löschen; daneben Zustand und Drucker der gewählten Gruppe.

import { t, h, add, replace, api, seg, can, live, pageHeader, kv, tree, treeFromList, split, form, dialog, confirm, toast, emptyState, chip, rightsText, icon, isAbort, notice, registerSearch } from '../kit.js';
import { throwRest } from './security-users.js';
import { groupPath, printerGroups, printerPath, printerStatus } from './printers-common.js';

const path = (id) => '#/drucker/gruppen?id=' + encodeURIComponent(id);

registerSearch({
  id: 'printerGroups', order: 31, label: 'printers.nav.groups', icon: 'tree',
  search: async (q, signal) => (await printerGroups(signal)).filter(g => groupPath(g).toLowerCase().includes(q.toLowerCase())).slice(0, 5).map(g => ({ title: g.name, sub: groupPath(g), href: path(g.id) })),
});

/** Anlegen (group fehlt) oder ändern. */
async function editGroup(groups, group, parentId) {
  const below = new Set(group ? [group.id] : []);
  for (const g of groups) if (g.parentId && below.has(g.parentId)) below.add(g.id); // Eltern stehen vor ihren Kindern
  const targets = groups.filter(g => g.rights.includes('manage') && !below.has(g.id)).map(g => ({ value: g.id, text: groupPath(g) }));
  const parent = groups.find(g => g.id === group?.parentId);
  if (parent && !targets.some(x => x.value === parent.id)) targets.unshift({ value: parent.id, text: groupPath(parent) });
  const f = form({
    values: { name: group?.name, parentId: group ? group.parentId ?? null : parentId ?? null, description: group?.description },
    fields: [
      { name: 'name', type: 'text', label: 'printers.field.name', maxLength: 100 },
      { name: 'parentId', type: 'select', label: 'printers.group.parent', optional: true, hideOptional: true, emptyLabel: 'printers.group.top', options: targets, help: 'printers.group.parentHelp' },
      { name: 'description', type: 'textarea', rows: 2, label: 'printers.field.description', maxLength: 1000, optional: true },
    ],
  });
  return dialog({
    title: t(group ? 'printers.group.edit' : 'printers.group.create'), icon: 'tree', body: f, isDirty: f.isDirty,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: group ? 'ui.common.save' : 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return group ? await api.patch('/printer-groups/' + seg(group.id), f.changes(), { version: group.version }) : await api.post('/printer-groups', v.values); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
}

/** Löscht eine Gruppe. Ist sie nicht leer, rückt ihr Inhalt auf Wunsch eine Ebene höher. */
async function deleteGroup(groups, group) {
  const children = groups.filter(g => g.parentId === group.id).length;
  const full = group.printerCount + children + group.computerCount > 0;
  const parent = groups.find(g => g.id === group.parentId);
  let text = !full ? t('printers.group.deleteEmpty', { name: group.name })
    : t(parent ? 'printers.group.deleteMove' : 'printers.group.deleteMoveTop', { name: group.name, printers: group.printerCount, groups: children, ...(parent ? { parent: parent.name } : {}) });
  if (group.computerCount) text += ' ' + t('printers.group.deleteComputers', { count: group.computerCount });
  if (!await confirm({ title: t('printers.group.delete'), text, confirmLabel: full ? 'printers.group.moveAndDelete' : 'ui.common.delete', danger: true })) return false;
  await api.del('/printer-groups/' + seg(group.id), { version: group.version, query: full ? { moveContents: 'true' } : undefined });
  toast(t('printers.group.deleted', { name: group.name }), 'success');
  return true;
}

const dotOf = (c) => (c.error + c.offline ? 'critical' : c.warning ? 'warning' : c.ready ? 'good' : c.total ? 'unknown' : 'off');

export default {
  id: 'printers.groups', route: '/drucker/gruppen', nav: { section: 'printers', label: 'printers.nav.groups', icon: 'tree', order: 20 },
  async render(el, ctx) {
    const may = can('printers.manageGroups');
    let groups = await printerGroups(ctx.signal);
    const host = h('div');
    const area = split(host, { label: t('printers.nav.groups'), onClose: () => { ctx.setQuery({}); } });
    let view = null;

    function drawTree(selected) {
      if (!groups.length) {
        view = null;
        replace(host, emptyState({ icon: 'tree', title: t('printers.group.empty'), text: t('printers.group.intro'), actions: may ? [{ label: 'printers.group.create', icon: 'plus', onClick: () => create() }] : [] }));
        return;
      }
      const base = treeFromList(groups);
      view = tree({
        ...base, label: t('printers.nav.groups'), selected, path: groups.map(g => g.id),
        render: (g) => [h('span', { class: ['dot', 'dot-' + dotOf(g.counts)], 'aria-hidden': 'true' }), h('span', { class: 'tree-text' }, g.name)],
        aside: (g) => [g.counts.error + g.counts.offline ? h('span', { class: 'critical-text' }, t('printers.faultCount', { count: g.counts.error + g.counts.offline })) : null, chip(String(g.counts.total), { title: t('printers.group.printerCount', { count: g.counts.total }) })],
        onSelect: (g) => { ctx.setQuery({ id: g.id }); show(g.id); }, onRename: may ? (g) => edit(g) : undefined,
        draggable: (g) => may && g.rights.includes('manage'),
        canDrop: (target, data) => data.kind === 'node' && (!target || (target.rights.includes('manage') && !isBelow(target.id, data.keys[0]))) && (data.node ?? groups.find(g => g.id === data.keys[0]))?.parentId !== (target?.id ?? undefined),
        onDrop: (target, data) => move(groups.find(g => g.id === data.keys[0]), target),
      });
      replace(host, view);
    }
    const isBelow = (id, top) => { for (let g = groups.find(x => x.id === id); g; g = groups.find(x => x.id === g.parentId)) if (g.id === top) return true; return false; };

    const shape = (list) => list.map(g => [g.id, g.parentId, g.name, g.rights.join()].join('|')).join('\n');
    async function reload(selected = ctx.query.id) {
      const next = await printerGroups(ctx.signal);
      if (view && shape(next) === shape(groups)) {
        // nur Zahlen und Zustände: Der Baum bleibt stehen, mit Fokus und zugeklappten Ästen
        next.forEach((g, i) => Object.assign(groups[i], g));
        view.refresh();
      } else {
        groups = next;
        drawTree(selected);
      }
      if (selected && groups.some(g => g.id === selected)) await show(selected, false); else area.hide();
    }
    async function create(parentId) {
      try { const r = await editGroup(groups, null, parentId); if (r) { toast(t('printers.group.created', { name: r.name }), 'success'); ctx.setQuery({ id: r.id }); await reload(r.id); } } catch (e) { toast(e); }
    }
    async function edit(g) {
      try { if (await editGroup(groups, g)) { toast(t('ui.common.saved'), 'success'); await reload(g.id); } } catch (e) { toast(e); }
    }
    async function move(g, target) {
      if (!g) return;
      try {
        if (!await confirm({ title: t('printers.group.move'), text: target ? t('printers.group.moveText', { name: g.name, target: target.name }) : t('printers.group.moveTopText', { name: g.name }), confirmLabel: 'printers.group.move' })) return;
        await api.patch('/printer-groups/' + seg(g.id), { parentId: target?.id ?? null }, { version: g.version });
        toast(t('ui.common.saved'), 'success');
        await reload(g.id);
      } catch (e) { toast(e); }
    }

    async function show(id, focus = true) {
      const g = groups.find(x => x.id === id);
      if (!g) return;
      const box = h('div', { class: 'stack' });
      const manage = may && g.rights.includes('manage');
      const parent = groups.find(x => x.id === g.parentId);
      area.show({
        title: g.name, focus,
        actions: manage ? [{ icon: 'plus', title: 'printers.group.createBelow', kind: 'ghost', onClick: () => create(g.id) }, { icon: 'edit', title: 'printers.group.edit', kind: 'ghost', onClick: () => edit(g) },
          { icon: 'trash', title: 'printers.group.delete', kind: 'ghost', onClick: async () => { try { if (await deleteGroup(groups, g)) { ctx.setQuery({}); await reload(null); } } catch (e) { toast(e); } } }] : [],
        body: [kv([
          [t('printers.group.parent'), parent ? groupPath(parent) : t('printers.group.top')], [t('printers.field.description'), g.description],
          [t('printers.group.yourRights'), rightsText(g.rights, 'security.printerRight')],
        ], { skipEmpty: true }), box],
      });
      try {
        const { items, total } = await api.get('/printers', { query: { group: g.id, sort: 'attention', limit: 50 }, signal: ctx.signal, background: true });
        if (ctx.query.id !== g.id) return;
        replace(box, h('div', { class: 'row' }, h('h3', { class: 'section-label grow' }, t('printers.group.printerCount', { count: total })), total ? h('a', { class: 'small', href: '#/drucker?group=' + encodeURIComponent(g.id) }, t('printers.group.inList')) : null),
          items.length ? h('ul', { class: 'feed' }, items.map(p => h('li', {}, h('span', { class: 'feed-text' }, h('a', { href: printerPath(p.id) }, p.name), p.group.id !== g.id ? h('span', { class: 'muted small' }, ' ' + p.group.name) : null), printerStatus(p)))) : h('p', { class: 'muted small' }, t('printers.group.noPrinters')));
      } catch (e) { if (!isAbort(e)) replace(box, notice('error', e.message)); }
    }

    let timer = null;
    const soon = () => { timer ??= setTimeout(() => { timer = null; if (!document.querySelector('dialog[open]')) reload().catch(e => { if (!isAbort(e)) console.warn(e); }); }, 1000); };
    ctx.onDispose(live.on('printers', soon));
    ctx.onDispose(live.onResync(soon));
    ctx.onDispose(() => clearTimeout(timer));
    ctx.onQuery((q) => { if (q.id) { view?.select(q.id); show(q.id); } else area.hide(); });
    add(el, [pageHeader({ title: t('printers.nav.groups'), subtitle: t('printers.group.intro'), actions: [may && { label: 'printers.group.create', icon: 'plus', kind: 'primary', onClick: () => create() }] }),
      area, can('roles.manage') && groups.length ? h('p', { class: 'muted small groups-hint' }, icon('role', { size: 14 }), ' ', t('printers.group.rightsHint'), ' ', h('a', { href: '#/benutzer/rollen' }, t('ui.nav.roles'))) : null]);
    drawTree(ctx.query.id);
    if (ctx.query.id) await show(ctx.query.id, false);
  },
};
