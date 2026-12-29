// SPDX-License-Identifier: MIT
// Computer mit Agent, Standorte und die Treiber an allen Computern; dazu Kachel der Übersicht, Suche und Befehl.

import { t, h, add, replace, api, seg, can, ago, button, card, chip, confirm, dataList, dialog, emptyState, form, isAbort, kv, pageHeader, split, table, toast, notice, registerCommand, registerSearch, registerTile } from '../kit.js';
import { throwRest } from './security-users.js';
import { groupField, groupOptions, printerGroups, printerPath } from './printers-common.js';
import {
  COMPUTER_RIGHTS, COMPUTER_STATES, blockQuestion, computerPath, computerState, connectPath, deleteComputer, deleteQuestion, editSite, followComputers, loadSites, printerCount, setBlocked, siteComputers, siteField, siteOptions, sitePath, sitePrinters,
  statePills, switcher,
} from './computers-common.js';

registerSearch({
  id: 'computers', order: 32, label: 'computers.nav', icon: 'monitor',
  search: async (q, signal) => (await api.get('/computers', { query: { q, limit: 6 }, signal, background: true })).items.map(c => ({ title: c.name, sub: [t('computers.state.' + c.state), c.site?.name].filter(Boolean).join(' · '), href: computerPath(c.id) })),
});
registerCommand({ id: 'computers.connect', order: 34, label: 'computers.connect', icon: 'monitor', permission: 'printers.computers', href: '#/computer/neu' });

registerTile({
  id: 'computers.state', order: 32, size: 'medium', permission: COMPUTER_RIGHTS,
  async render(el, ctx) {
    const draw = async () => {
      const [counts, { items }] = await Promise.all([api.get('/computers/summary', { signal: ctx.signal, background: true }), api.get('/computers', { query: { 'filter.state': 'disconnected,updateRequired', sort: 'name', limit: 5 }, signal: ctx.signal, background: true })]);
      replace(el, h('h2', { class: 'card-title' }, t('computers.tile')),
        items.length ? h('ul', { class: 'feed' }, items.map(c => h('li', {}, h('span', { class: 'feed-text' }, h('a', { href: computerPath(c.id) }, c.name), ' ', c.site ? h('span', { class: 'muted small' }, c.site.name) : null), computerState(c))))
          : counts.total ? emptyState({ icon: 'check', title: t(counts.connected ? 'computers.tile.good' : 'computers.tile.noneConnected', { count: counts.connected }), compact: true }) : emptyState({ icon: 'monitor', title: t('computers.empty'), text: t('computers.tile.text'), compact: true }),
        h('div', { class: 'tile-foot' }, h('a', { href: counts.total || !can('printers.computers') ? '#/computer' : '#/computer/neu' }, t(counts.total || !can('printers.computers') ? 'ui.common.showAll' : 'computers.connect'))));
    };
    followComputers(ctx, draw, ['computers']);
    await draw();
  },
});

/** Gruppe oder Standort für mehrere Computer. */
async function changeDialog(ids, groups, sites) {
  const f = form({ fields: [
    { name: 'action', type: 'select', label: 'printers.bulk.what', options: [{ value: 'assignSite', label: 'computers.bulk.assignSite' }, { value: 'move', label: 'computers.bulk.move' }] },
    siteField(sites, { visibleIf: (v) => v.action === 'assignSite' }), groupField(groups, 'manage', { visibleIf: (v) => v.action === 'move' }),
  ] });
  return dialog({
    title: t('computers.bulk.title', { count: ids.length }), icon: 'edit', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.apply', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await api.post('/computers/bulk', { ids, ...v.values }); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
}

const list = {
  id: 'computers.list', route: '/computer', nav: { section: 'printers', label: 'computers.nav', icon: 'monitor', order: 25, when: () => can(COMPUTER_RIGHTS) },
  async render(el, ctx) {
    const may = can('printers.computers');
    let [sites, groups] = await Promise.all([loadSites(ctx.signal), printerGroups(ctx.signal)]);
    const bar = h('section', { class: 'card printer-bar', hidden: true, 'aria-label': t('computers.nav') });
    let counts = null;
    const drawBar = () => { if (counts) statePills(bar, counts, () => ctx.query, (q) => { ctx.setQuery(q); view.applyQuery(ctx.query); drawBar(); }); };
    const listCtx = Object.create(ctx, { setQuery: { value: (q) => { ctx.setQuery(q); drawBar(); } } });
    const run = (action) => (ids) => api.post('/computers/bulk', { action, ids });
    const view = dataList({
      id: 'computers', ctx: listCtx, path: '/computers', live: ['computers', 'printers'], sort: 'name', href: (c) => computerPath(c.id), label: t('computers.nav'), search: 'computers.search', rowClass: (c) => (c.state === 'blocked' ? 'row-muted' : ''),
      columns: [
        { key: 'name', label: 'computers.field.name', primary: true, sort: true, minWidth: 170 },
        { key: 'state', label: 'computers.field.state', width: 220, sort: true, render: computerState, hideBelow: 560, under: computerState },
        { key: 'siteName', label: 'computers.field.site', width: 160, sort: true, render: (c) => c.site?.name, hideBelow: 760, under: (c) => c.site?.name },
        { key: 'printers', label: 'computers.field.printers', width: 160, render: printerCount, hideBelow: 640 },
        { key: 'newQueues', label: 'computers.field.newQueues', width: 150, hideBelow: 900, render: (c) => (c.newQueues ? chip(t('computers.newQueues', { count: c.newQueues }), { color: 'accent' }) : null) },
        { key: 'waitingJobs', label: 'computers.field.waiting', width: 130, align: 'end', format: 'integer', hideBelow: 1000 },
        { key: 'groupName', label: 'printers.field.group', width: 150, sort: true, render: (c) => c.group?.name, hideBelow: 1150 },
        { key: 'agentVersion', label: 'computers.field.agentVersion', width: 120, sort: true, hideBelow: 1250 },
        { key: 'system', label: 'computers.field.system', width: 200, sort: true, hidden: true },
        { key: 'machine', label: 'computers.field.machine', width: 150, sort: true, hidden: true },
        { key: 'address', label: 'computers.field.from', width: 150, mono: true, hidden: true },
        { key: 'seenAt', label: 'computers.field.seenAt', width: 150, sort: true, sortDesc: true, hidden: true, render: (c) => ago(c.seenAt, t('computers.never')) },
        { key: 'createdAt', label: 'computers.field.createdAt', width: 150, sort: true, sortDesc: true, hidden: true, format: 'dateTime' },
      ],
      filters: [
        { name: 'siteId', type: 'select', label: 'computers.field.site', pinned: true, options: () => siteOptions(sites) },
        { name: 'state', type: 'multi', label: 'computers.field.state', options: COMPUTER_STATES.map(x => ({ value: x, label: 'computers.state.' + x })) },
        { name: 'groupId', type: 'select', label: 'printers.field.group', options: () => groupOptions(groups) },
      ],
      rowActions: (c) => (c.canManage ? [
        c.state !== 'blocked' && { label: c.state === 'pending' ? 'computers.connectNow' : 'computers.reconnect', icon: 'key', onClick: () => ctx.navigate(connectPath(c.id)) },
        { label: c.state === 'blocked' ? 'computers.unblock' : 'computers.block', icon: c.state === 'blocked' ? 'unlock' : 'block', onClick: async () => { try { if (await setBlocked(c, c.state !== 'blocked')) view.reload(); } catch (e) { toast(e); } } },
        { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: async () => { try { if (await deleteComputer(c)) view.reload(); } catch (e) { toast(e); } } },
      ].filter(Boolean) : []),
      bulk: may ? [
        { id: 'change', label: 'computers.bulk.change', icon: 'edit', run: (ids) => changeDialog(ids, groups, sites) },
        { id: 'block', label: 'computers.block', icon: 'block', confirm: blockQuestion, run: run('block') }, { id: 'unblock', label: 'computers.unblock', icon: 'unlock', run: run('unblock') },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, done: 'ui.list.bulkDeleted', confirm: deleteQuestion, run: run('delete') },
      ] : [],
      empty: { icon: 'monitor', title: t('computers.empty'), text: t(may ? 'computers.emptyText' : 'computers.emptyNoRight'), actions: may ? [{ label: 'computers.connect', icon: 'plus', kind: 'primary', onClick: () => ctx.navigate('#/computer/neu') }] : [] },
    });
    const refresh = async () => { [counts, sites] = await Promise.all([api.get('/computers/summary', { signal: ctx.signal, background: true }), loadSites(ctx.signal)]); drawBar(); };
    ctx.onQuery((q) => { view.applyQuery(q); drawBar(); });
    followComputers(ctx, refresh, ['computers']);
    add(el, [pageHeader({ title: t('computers.nav'), subtitle: t('computers.intro'), actions: [may && { label: 'computers.connect', icon: 'plus', kind: 'primary', onClick: () => ctx.navigate('#/computer/neu') }].filter(Boolean) }), switcher(ctx, '/computer'), bar, view]);
    await refresh();
  },
};

// ---------- Standorte ----------

const sitesPage = {
  id: 'computers.sites', parent: 'computers.list', route: '/standorte',
  async render(el, ctx) {
    const may = can('printers.computers');
    let sites = await loadSites(ctx.signal);
    const view = table({
      label: t('computers.sites'), rows: sites, key: 'id', filter: sites.length > 8, sort: { key: 'name' }, onRowClick: (s) => open(s.id),
      empty: { icon: 'globe', title: t('computers.site.none'), text: t('computers.site.intro'), actions: may ? [{ label: 'computers.site.create', icon: 'plus', kind: 'primary', onClick: () => create() }] : [] },
      columns: [
        { key: 'name', label: 'computers.field.siteName', minWidth: 160, render: (s) => h('a', { href: sitePath(s.id), class: 'row-link' }, s.name) },
        { key: 'computers', label: 'computers.nav', width: 220, value: (s) => s.computers.total, render: siteComputers, hideBelow: 480, under: (s) => (s.computers.total ? siteComputers(s) : null) },
        { key: 'printers', label: 'computers.field.printers', width: 200, value: (s) => s.printers.total, render: sitePrinters, hideBelow: 700, under: (s) => (s.printers.total ? sitePrinters(s) : null) },
        { key: 'address', label: 'computers.field.address', minWidth: 180, hideBelow: 950, render: (s) => s.address?.replace(/\s*\n\s*/g, ', ') },
        { key: 'contact', label: 'computers.field.contact', width: 180, hideBelow: 1150 },
      ],
      rowActions: may ? (s) => [{ label: 'computers.site.edit', icon: 'edit', onClick: () => edit(s) }, { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: () => remove(s) }] : undefined,
    });
    const area = split(view, { label: t('computers.sites'), onClose: () => ctx.setQuery({}) });
    const reload = async () => {
      sites = await loadSites(ctx.signal);
      view.update(sites);
      if (ctx.query.id) await show(ctx.query.id, false);
    };
    const open = (id) => { ctx.setQuery({ id }); show(id); };
    async function create() { try { const s = await editSite(); if (s) { toast(t('computers.site.created', { name: s.name }), 'success'); await reload(); } } catch (e) { toast(e); } }
    async function edit(s) { try { if (await editSite(s)) { toast(t('ui.common.saved'), 'success'); await reload(); } } catch (e) { toast(e); } }
    async function remove(s) {
      try {
        if (!await confirm({ title: t('computers.site.delete'), text: t('computers.site.deleteText', { name: s.name }), confirmLabel: 'ui.common.delete', danger: true })) return;
        await api.del('/sites/' + seg(s.id), { version: s.version });
        toast(t('computers.site.deleted', { name: s.name }), 'success');
        ctx.setQuery({});
        area.hide();
        await reload();
      } catch (e) { toast(e); }
    }
    async function show(id, focus = true) {
      const s = sites.find(x => x.id === id);
      if (!s) { area.hide(); return; }
      const box = h('div', { class: 'stack' });
      area.show({
        title: s.name, focus, actions: may ? [{ icon: 'edit', title: 'computers.site.edit', kind: 'ghost', onClick: () => edit(s) }, { icon: 'trash', title: 'computers.site.delete', kind: 'ghost', onClick: () => remove(s) }] : [],
        body: [kv([[t('computers.field.address'), s.address && h('span', { class: 'lines' }, s.address)], [t('computers.field.contact'), s.contact], [t('computers.field.description'), s.description]], { skipEmpty: true }), box],
      });
      try {
        const query = (q) => ({ query: { 'filter.siteId': id, limit: 50, ...q }, signal: ctx.signal, background: true });
        const { items } = await api.get('/computers', query({ sort: 'name' }));
        if (ctx.query.id !== id) return;
        replace(box, h('h3', { class: 'section-label' }, t('computers.count', { count: s.computers.total })),
          items.length ? h('ul', { class: 'feed' }, items.map(c => h('li', {}, h('span', { class: 'feed-text' }, h('a', { href: computerPath(c.id) }, c.name)), computerState(c)))) : h('p', { class: 'muted small' }, t('computers.site.emptyText')),
          s.printers.total ? h('p', {}, h('a', { href: '#/drucker?siteId=' + encodeURIComponent(id) }, t('computers.site.toPrinters', { count: s.printers.total }))) : null);
      } catch (e) { if (!isAbort(e)) replace(box, notice('error', e.message)); }
    }
    followComputers(ctx, reload);
    ctx.onQuery((q) => { if (q.id) show(q.id); else area.hide(); });
    add(el, [pageHeader({ title: t('computers.sites'), subtitle: t('computers.site.intro'), actions: may ? [{ label: 'computers.site.create', icon: 'plus', kind: 'primary', onClick: create }] : [] }), switcher(ctx, '/standorte'), area]);
    if (ctx.query.id) await show(ctx.query.id, false);
  },
};

// ---------- Treiber ----------

const driversPage = {
  id: 'computers.drivers', parent: 'computers.list', route: '/computer/treiber', permission: COMPUTER_RIGHTS,
  async render(el, ctx) {
    const [sites, computers] = await Promise.all([loadSites(ctx.signal), api.all('/computers', { query: { sort: 'name' }, signal: ctx.signal })]);
    const summary = h('div', { class: 'driver-summary' });
    const queues = dataList({
      id: 'computers.queues', ctx, path: '/computers/queues', live: 'computers', sort: 'driver', label: t('computers.queues.title'), search: 'computers.queues.search', exportPath: '/computers/queues/export', key: (x) => x.queue.id, name: (x) => x.queue.name, exportFormats: ['csv'],
      columns: [
        { key: 'name', label: 'computers.field.queue', primary: true, sort: true, minWidth: 180, render: (x) => x.queue.name },
        { key: 'computer', label: 'computers.field.computer', width: 160, sort: true, hideBelow: 520, render: (x) => h('a', { href: computerPath(x.computer.id) }, x.computer.name), under: (x) => x.computer.name },
        { key: 'driver', label: 'computers.field.driver', width: 230, sort: true, hideBelow: 760, render: (x) => x.queue.driver, under: (x) => [x.queue.driver, x.queue.driverVersion].filter(Boolean).join(' · ') },
        { key: 'driverVersion', label: 'computers.field.driverVersion', width: 130, sort: true, hideBelow: 760, render: (x) => x.queue.driverVersion },
        { key: 'printer', label: 'computers.field.printer', width: 170, hideBelow: 950, render: (x) => (x.queue.printer ? h('a', { href: printerPath(x.queue.printer.id) }, x.queue.printer.name) : h('span', { class: 'muted' }, t(x.queue.known ? 'computers.queues.hidden' : 'computers.queues.unknown'))) },
        { key: 'port', label: 'computers.field.port', width: 160, sort: true, mono: true, hideBelow: 1150, render: (x) => x.queue.port },
        { key: 'siteName', label: 'computers.field.site', width: 150, sort: true, hideBelow: 1250, render: (x) => x.site?.name },
        { key: 'model', label: 'printers.field.model', width: 170, sort: true, hidden: true, render: (x) => x.queue.model },
        { key: 'system', label: 'computers.field.system', width: 180, sort: true, hidden: true },
        { key: 'reportedAt', label: 'computers.field.reportedAt', width: 150, hidden: true, render: (x) => ago(x.reportedAt) },
      ],
      filters: [
        { name: 'driver', type: 'text', label: 'computers.field.driver', pinned: true }, { name: 'driverVersion', type: 'text', label: 'computers.field.driverVersion' },
        { name: 'computerId', type: 'select', label: 'computers.field.computer', pinned: true, options: computers.map(c => ({ value: c.id, text: c.name })) },
        { name: 'siteId', type: 'select', label: 'computers.field.site', options: siteOptions(sites) },
        { name: 'known', type: 'select', label: 'computers.queues.known', options: [{ value: 'true', label: 'ui.common.yes' }, { value: 'false', label: 'ui.common.no' }] },
      ],
      empty: { icon: 'printer', title: t('computers.queues.empty'), text: t('computers.queues.emptyText') },
    });
    const filter = (driver, version) => { ctx.setQuery({ driver, ...(version ? { driverVersion: version } : {}) }); queues.applyQuery(ctx.query); queues.scrollIntoView({ block: 'nearest' }); };
    async function draw() {
      const { items } = await api.get('/computers/drivers', { signal: ctx.signal, background: true });
      const mixed = items.filter(d => d.versions.length > 1);
      replace(summary, !items.length ? null : !mixed.length ? notice('success', t('computers.drivers.uniform', { count: items.length }))
        : card({ title: t('computers.drivers.mixed'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('computers.drivers.mixedText')), h('ul', { class: 'feed' }, mixed.map(d => h('li', {},
          h('span', { class: 'feed-text' }, button({ text: d.driver, kind: 'quiet', size: 'small', onClick: () => filter(d.driver) })),
          h('span', { class: 'chips' }, d.versions.map(v => (v.version ? button({ text: t('computers.drivers.version', { version: v.version, count: v.queues }), size: 'small', onClick: () => filter(d.driver, v.version) }) : chip(t('computers.drivers.noVersion', { count: v.queues })))))))) ) }));
    }
    followComputers(ctx, draw, ['computers']);
    ctx.onQuery(queues.applyQuery);
    add(el, [pageHeader({ title: t('computers.drivers'), subtitle: t('computers.drivers.intro') }), switcher(ctx, '/computer/treiber'), summary, queues]);
    await draw();
  },
};

export default [list, driversPage, sitesPage];
