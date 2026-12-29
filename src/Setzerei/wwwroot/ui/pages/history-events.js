// SPDX-License-Identifier: MIT
// Meldungen und Fehler: Liste mit Einzelheiten daneben, erledigen einzeln und gesammelt.

import { t, h, api, seg, can, fmt, hashFor, live, dataList, dialog, form, kv, notice, pageHeader, split, button, isAbort, errorNotice, errorText, sharedViews, toast } from '../kit.js';
import { EVENT_SOURCES, SEVERITIES, choices, errorName, eventReasons, eventStatus, eventText, facet, jobName, jobState, named, originLink, personOf, severity } from './history-common.js';
import { jobPath } from './history-jobs.js';

const path = '/history/events';
/** Adresse einer Meldung. */
export const eventPath = (id) => '#/verlauf/ereignisse/' + seg(id);

/** Spalten der Meldungen, auch für die Liste zum Drucken. */
export const EVENT_COLUMNS = [
  { key: 'message', label: 'history.column.message', primary: true, minWidth: 220, wrap: true, render: eventText },
  { key: 'severity', label: 'history.column.severity', width: 120, hideBelow: 560, render: severity, under: severity },
  { key: 'status', label: 'history.column.status', width: 130, hideBelow: 640, render: eventStatus, under: (e) => (e.status === 'closed' ? null : eventStatus(e)) },
  { key: 'at', label: 'history.column.at', width: 150, sort: true, sortDesc: true, format: 'dateTime', hideBelow: 500, under: (e) => fmt.dateTimeShort(e.at) },
  { key: 'source', label: 'history.column.source', width: 140, hideBelow: 1100, render: (e) => named('history.source.', e.source) },
  { key: 'printer', label: 'history.column.printer', width: 170, sort: 'printerName', hideBelow: 1300, render: (e) => e.printer?.name },
  { key: 'template', label: 'history.column.template', width: 180, sort: 'fileName', hidden: true, render: (e) => e.file?.name },
  { key: 'computer', label: 'history.column.computer', width: 130, sort: true, hidden: true },
  { key: 'person', label: 'history.column.person', width: 170, hidden: true, render: (e) => personOf(e, e.actor), plain: (e) => (e.personHidden ? t('history.personHidden') : e.actor?.name) },
  { key: 'error', label: 'history.column.error', width: 260, hidden: true, render: (e) => (e.error ? errorText(e.error) : null) },
  { key: 'resolvedBy', label: 'history.column.resolvedBy', width: 160, hidden: true, render: (e) => e.resolvedBy?.name },
  { key: 'comment', label: 'history.column.comment', width: 220, hidden: true, render: (e) => e.resolvedComment },
];

/** Filter der Meldungen. levels: wählbare Stufen. */
export const eventFilters = (levels = SEVERITIES) => [
  { name: 'at', type: 'period', label: 'history.column.at', pinned: true },
  { name: 'severity', type: 'multi', label: 'history.column.severity', pinned: true, options: choices(levels, 'history.severity.') },
  { name: 'status', type: 'multi', label: 'history.column.status', pinned: true, options: choices(['open', 'resolved', 'closed'], 'history.status.') },
  { name: 'source', type: 'multi', label: 'history.column.source', options: choices(EVENT_SOURCES, 'history.source.') },
  facet(path, 'printer', 'history.column.printer'),
  facet(path, 'type', 'history.column.type', { text: typeName }),
  facet(path, 'error', 'history.column.error', { text: errorName }),
  facet(path, 'file', 'history.column.template'),
  facet(path, 'computer', 'history.column.computer'),
  facet(path, 'origin', 'history.column.origin'),
  can('history.viewAll') ? { name: 'person', type: 'person', label: 'history.column.person', kind: 'user' } : null,
].filter(Boolean);

/** Kurzer Name einer Ereignisart, z. B. „Drucker nicht erreichbar“. */
export function typeName(type) { return named('history.type.', type); }

/** Fragt nach einer Anmerkung und erledigt die Meldungen. Liefert das Ergebnis je Eintrag oder null. */
async function resolve(ids) {
  const f = form({ fields: [{ name: 'comment', type: 'textarea', label: 'history.column.comment', optional: true, maxLength: 1000, rows: 3, help: 'history.event.commentHelp' }] });
  return await dialog({
    title: t('history.event.resolveTitle', { count: ids.length }), icon: 'check', size: 'small', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'history.event.resolve', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      return v.ok ? api.post(path + '/resolve', { ids, comment: v.values.comment }) : false;
    } }],
  }).closed || null;
}

function body(d, actions) {
  const { event: e, job } = d;
  const reasons = eventReasons(e);
  const chain = (list) => h('ul', { class: 'feed' }, list.map(x => h('li', {}, h('a', { class: 'feed-text', href: eventPath(x.id) }, eventText(x)), h('span', { class: 'row small' }, severity(x), h('span', { class: 'muted' }, fmt.dateTimeShort(x.at))))));
  const run = e.source === 'automation' && e.args?.run && can('automation.view') ? e.args : null;
  const failedJob = e.error?.args?.job;
  const section = (key, content) => h('section', {}, h('h3', { class: 'section-label' }, t(key)), content);
  return h('div', { class: 'stack' },
    e.error ? notice(e.severity === 'warning' ? 'warning' : 'error', errorText(e.error)) : null,
    reasons.length ? h('ul', { class: 'plain-list' }, reasons.map(x => h('li', {}, x))) : null,
    kv([
      [t('history.column.severity'), severity(e)], [t('history.column.at'), fmt.dateTime(e.at)], [t('history.column.status'), eventStatus(e)], [t('history.column.source'), named('history.source.', e.source)],
      [t('history.column.printer'), e.printer?.name], [t('history.column.template'), e.file?.name], [t('history.column.person'), personOf(e, e.actor)], [t('history.column.computer'), e.computer], [t('history.column.origin'), originLink(e.origin, e.source)],
      run ? [t('automation.run.one'), h('a', { href: '#/automatisierung-ausfuehrungen/' + seg(run.run) }, t('automation.run.number', { number: run.number }))] : null,
      failedJob ? [t('history.column.job'), h('a', { href: jobPath(failedJob) }, t('automation.run.show'))] : null,
      e.resolvedAt ? [t('history.column.resolvedAt'), fmt.dateTime(e.resolvedAt)] : null, [t('history.column.resolvedBy'), e.resolvedBy?.name], [t('history.column.comment'), e.resolvedComment],
      e.archiveId ? [t('history.nav.archive'), t('history.fromArchive')] : null,
    ], { skipEmpty: true }),
    e.detail ? section('history.column.detail', h('pre', { class: 'code-block' }, e.detail)) : null,
    job ? section('history.column.job', h('div', { class: 'feed' }, h('div', { class: 'row' }, h('a', { href: jobPath(job.id) }, jobName(job)), jobState(job)))) : null,
    d.parents.length ? section('history.event.cause', chain(d.parents)) : null, d.children.length ? section('history.event.followed', chain(d.children)) : null,
    h('details', { class: 'more-fields' }, h('summary', {}, t('history.job.technical')), kv([[t('history.column.type'), h('span', { class: 'mono' }, e.type)], [t('history.event.id'), h('span', { class: 'mono' }, e.id)]])),
    actions.length ? h('div', { class: 'row' }, actions) : null);
}

/** Seite für alle Meldungen oder nur für Fehler. */
function page(o) {
  return {
    id: o.id, route: o.route + '/:id?', nav: { ...o.nav, section: 'history', permission: 'history.viewAlerts' },
    render(el, ctx) {
      const done = async (ids) => { const r = await resolve(ids); if (r) list.reload(); return r; };
      const list = dataList({
        id: o.id, ctx, path, live: 'history', sort: '-at', label: t(o.nav.label), search: 'history.event.search', name: eventText, onOpen: (e) => open(e.id), fixedQuery: o.fixedQuery,
        columns: EVENT_COLUMNS, filters: eventFilters(o.levels), viewStore: o.views ? sharedViews('history.events', { canShare: can('operations.alerts') }) : undefined,
        exportPath: can('history.export') ? path + '/export' : undefined, exportFormats: ['xlsx', 'csv', 'jsonl'],
        toolbar: [button({ icon: 'print', title: 'history.print.open', kind: 'ghost', onClick: () => ctx.navigate(hashFor('/verlauf/druckliste/' + o.print, ctx.query)) })],
        bulk: [{ id: 'resolve', label: 'history.event.resolve', icon: 'check', run: resolve, done: 'history.event.resolved' }],
        rowActions: (e) => (e.status === 'open' ? [{ label: 'history.event.resolve', icon: 'check', onClick: () => done([e.id]).catch(toast) }] : []),
        empty: o.empty(), views: [{ id: 'open', label: 'history.view.openEvents', query: { status: 'open' } }, { id: 'today', label: 'history.view.today', query: { at: 'today' } }],
      });
      let shown = null;
      const view = split(list, { onClose: () => { shown = null; list.setActive(null); } });
      async function open(id, quiet = false) {
        shown = id;
        list.setActive(id);
        try {
          const d = await api.get(path + '/' + seg(id), { signal: ctx.signal, background: quiet });
          if (shown !== id) return;
          view.show({ title: eventText(d.event), focus: !quiet, body: body(d, d.canResolve ? [button({ label: 'history.event.resolve', icon: 'check', kind: 'primary', onClick: async () => { const r = await done([id]).catch(toast); if (r) open(id, true); } })] : []) });
        } catch (e) { if (!isAbort(e) && shown === id && !quiet) view.show({ title: t('history.event.gone'), body: errorNotice(e) }); }
      }
      ctx.onQuery(list.applyQuery);
      ctx.onDispose(live.on('history', (x) => { if (x?.event && x.event === shown) open(shown, true); }));
      el.append(pageHeader({ title: t(o.nav.label), subtitle: t(o.intro) }), view);
      if (ctx.params.id) open(ctx.params.id);
    },
  };
}

export default [
  page({
    id: 'history.errors', route: '/verlauf/fehler', print: 'fehler', nav: { label: 'history.nav.errors', icon: 'error', order: 20 }, intro: 'history.error.intro', levels: ['critical', 'error'], fixedQuery: { 'filter.severity': 'error,critical' },
    empty: () => ({ icon: 'success', title: t('history.error.empty'), text: t('history.error.emptyText') }),
  }),
  page({
    id: 'history.events', route: '/verlauf/ereignisse', print: 'ereignisse', nav: { label: 'history.nav.events', icon: 'bell', order: 30 }, intro: 'history.event.intro', views: true,
    empty: () => ({ icon: 'bell', title: t('history.event.empty'), text: t('history.event.emptyText') }),
  }),
];
