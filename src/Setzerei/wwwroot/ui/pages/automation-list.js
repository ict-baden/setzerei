// SPDX-License-Identifier: MIT
// Automatiken: Liste mit Zustand und Zählern, Kachel der Übersicht, Suche und Befehl.

import {
  t, h, replace, api, can, fmt, live, debounce, dataList, pageHeader, statusDot, emptyState, isAbort, ago, errorText, registerCommand, registerSearch, registerTile,
} from '../kit.js';
import { SOURCES } from '../automation-model.js';
import { AUTOMATION_STATES, LIST, NEW, askMode, automationHref, automationState, control, copyAutomation, deleteAutomation, sourceLine, sourceName } from './automation-common.js';

registerSearch({
  id: 'automations', order: 45, label: 'ui.nav.automation', icon: 'automation', permission: 'automation.view',
  search: async (q, signal) => (await api.get('/automations', { query: { q, limit: 5 }, signal, background: true })).items.map(a => ({ title: a.name, sub: sourceLine(a), href: automationHref(a.id) })),
});
registerCommand({ id: 'automation.create', label: 'automation.create', icon: 'automation', permission: 'automation.manage', run: () => { location.hash = '#' + NEW; } });

registerTile({
  id: 'automation.state', order: 40, size: 'medium', permission: 'automation.view',
  async render(el, ctx) {
    const draw = async () => {
      const [bad, on] = await Promise.all([api.get('/automations', { query: { 'filter.attention': 'true', limit: 6, sort: 'name' }, signal: ctx.signal, background: true }), api.get('/automations', { query: { 'filter.state': 'running,problem', limit: 6, sort: '-lastRunAt' }, signal: ctx.signal, background: true })]);
      const rows = [...bad.items, ...on.items.filter(a => !bad.items.some(b => b.id === a.id))].slice(0, 6);
      replace(el, h('div', { class: 'tile-head' }, h('h2', { class: 'card-title' }, t('ui.nav.automation'))), rows.length ? h('ul', { class: 'feed' }, rows.map(a => h('li', {},
        h('span', { class: 'feed-text' }, h('a', { href: automationHref(a.id) }, a.name), h('span', { class: 'cell-under' }, t('automation.todayLine', { runs: a.today.runs, labels: a.today.labels }))),
        h('span', { class: 'row small' }, a.errors ? statusDot('critical', t('automation.errorCount', { count: a.errors })) : automationState(a)))))
        : emptyState({ icon: 'automation', title: t('automation.empty'), compact: true }), h('p', { class: 'tile-foot' }, h('a', { href: '#' + LIST }, t('ui.common.showAll'))));
    };
    await draw();
    const again = debounce(() => draw().catch(e => { if (!isAbort(e)) console.warn(e); }), 2000);
    ctx.onDispose(live.on('automation', again));
    ctx.onDispose(live.onResync(again));
    ctx.onDispose(() => again.cancel());
  },
});

export default {
  id: 'automation.list', route: LIST, nav: { section: 'automation', label: 'automation.nav.list', icon: 'automation', order: 10, permission: 'automation.view' },
  render(el, ctx) {
    const edit = can('automation.manage');
    const steer = can('automation.control');
    const bulk = (action) => (ids) => api.post('/automations/bulk', { action, ids });
    const add = { label: 'automation.create', icon: 'plus', kind: 'primary', onClick: () => ctx.navigate('#' + NEW) };
    const on = (a) => ['running', 'problem'].includes(a.state);
    const problem = (a) => (a.state === 'problem' && a.problem ? h('span', { class: 'text-critical' }, errorText(a.problem)) : null);
    const state = (a) => h('span', {}, automationState(a), a.hasChanges && a.activeNumber ? h('span', { class: 'cell-under' }, t('automation.hasChanges')) : null);
    const list = dataList({
      id: 'automations', ctx, path: '/automations', live: 'automation', sort: 'name', href: (a) => automationHref(a.id), label: t('automation.nav.list'),
      columns: [
        { key: 'name', label: 'automation.field.name', primary: true, sort: true, minWidth: 220, under: problem },
        { key: 'state', label: 'automation.field.state', width: 170, sort: true, hideBelow: 420, render: state, under: automationState },
        { key: 'source', label: 'automation.source', width: 260, hideBelow: 900, render: (a) => h('span', { title: a.sourceText }, sourceLine(a)) },
        { key: 'today', label: 'automation.field.today', width: 190, hideBelow: 760, render: (a) => (a.today.runs ? t('automation.todayLine', { runs: a.today.runs, labels: a.today.labels }) : h('span', { class: 'muted' }, t('automation.nothingToday'))) },
        { key: 'errors', label: 'automation.field.errors', width: 110, sort: true, sortDesc: true, hideBelow: 560, render: (a) => (a.errors ? statusDot('critical', fmt.integer(a.errors)) : h('span', { class: 'muted' }, '0')), under: (a) => (a.errors ? h('span', { class: 'text-critical' }, t('automation.errorCount', { count: a.errors })) : null) },
        { key: 'waiting', label: 'automation.field.waiting', width: 100, hidden: true, render: (a) => fmt.integer(a.waiting) },
        { key: 'lastRunAt', label: 'automation.field.lastRun', width: 150, sort: true, sortDesc: true, hideBelow: 1100, render: (a) => ago(a.lastRunAt, t('automation.never')) },
        { key: 'updatedAt', label: 'automation.field.updated', width: 200, sort: true, sortDesc: true, hidden: true, render: (a) => fmt.dateTimeShort(a.updatedAt) + (a.updatedBy?.name ? ' · ' + a.updatedBy.name : '') },
      ],
      filters: [
        { name: 'state', type: 'multi', label: 'automation.field.state', pinned: true, options: AUTOMATION_STATES.map(value => ({ value, label: 'automation.state.' + value })) },
        { name: 'source', type: 'multi', label: 'automation.source', options: Object.keys(SOURCES).map(value => ({ value, text: sourceName(value) })) },
        { name: 'trial', type: 'select', label: 'automation.trial', options: [{ value: 'true', label: 'ui.common.yes' }, { value: 'false', label: 'ui.common.no' }] },
      ],
      views: [{ id: 'attention', label: 'automation.view.attention', query: { attention: 'true' } }],
      empty: { icon: 'automation', title: t('automation.empty'), text: t('automation.intro'), actions: edit ? [add] : [] },
      rowActions: (a) => [
        steer && on(a) ? { label: 'automation.action.stop', icon: 'pause', onClick: async () => { if (await control(a, 'stop')) list.reload(); } } : null,
        steer && a.state === 'stopped' ? { label: 'automation.action.start', icon: 'play', onClick: async () => { const mode = await askMode({ title: t('automation.startTitle', { name: a.name }), text: t('automation.startText') }); if (mode && await control(a, 'start', { trial: mode === 'trial' })) list.reload(); } } : null,
        steer && a.errors ? { label: 'automation.action.acknowledge', icon: 'check', onClick: async () => { if (await control(a, 'acknowledge')) list.reload(); } } : null,
        edit ? { label: 'automation.action.copy', icon: 'copy', onClick: () => copyAutomation(a, ctx) } : null,
        edit && !on(a) ? { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: async () => { if (await deleteAutomation(a)) list.reload(); } } : null,
      ].filter(Boolean),
      bulk: [
        { id: 'start', label: 'automation.action.start', icon: 'play', permission: 'automation.control', run: bulk('start'), confirm: (rows) => ({ title: t('automation.action.start'), text: t('automation.startMany', { count: rows.length }), confirmLabel: 'automation.action.start' }) },
        { id: 'stop', label: 'automation.action.stop', icon: 'pause', permission: 'automation.control', run: bulk('stop') },
        { id: 'acknowledge', label: 'automation.action.acknowledge', icon: 'check', permission: 'automation.control', run: bulk('acknowledge') },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, permission: 'automation.manage', run: bulk('delete'), confirm: (rows) => ({ title: t('automation.delete'), text: [t('automation.deleteMany', { count: rows.length }), rows.some(r => r.waiting) && t('automation.deleteManyWaiting', { count: rows.reduce((n, r) => n + r.waiting, 0) })].filter(Boolean).join(' '), confirmLabel: 'ui.common.delete' }) },
      ],
    });
    ctx.onQuery(list.applyQuery);
    el.append(pageHeader({ title: t('automation.nav.list'), subtitle: t('automation.intro'), actions: edit ? [add] : [] }), list);
  },
};
