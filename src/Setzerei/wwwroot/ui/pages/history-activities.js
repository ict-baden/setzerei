// SPDX-License-Identifier: MIT
// Alles in einer Zeitfolge: Druckaufträge, Meldungen und Änderungen aus dem Systemverlauf.

import { t, h, can, fmt, dataList, icon, pageHeader, statusDot } from '../kit.js';
import { SEVERITIES, choices, eventText, jobName, jobState, named, personOf, severity } from './history-common.js';
import { eventPath } from './history-events.js';
import { jobPath } from './history-jobs.js';

const ICON = { job: 'print', event: 'bell', audit: 'shield' };

/** Text eines Eintrags. */
function text(a) {
  if (a.job) return t('history.activity.job', { name: jobName(a.job), printer: a.job.printer.name, count: a.job.labels });
  if (a.event) return eventText(a.event);
  return named('audit.action.', a.audit.action) + (a.audit.target?.name ? ': ' + named(a.audit.target.type === 'settings' ? 'settings.' : a.audit.target.type === 'task' ? 'tasks.' : '', a.audit.target.name) : '');
}
const state = (a) => (a.job ? jobState(a.job) : a.event ? severity(a.event) : statusDot(a.audit.result === 'success' ? 'good' : 'critical', named('audit.result.', a.audit.result)));
const who = (a) => (a.job ? personOf(a.job) : a.event ? personOf(a.event, a.event.actor) : personOf(a.audit, { ...a.audit.actor, name: a.audit.actor.name || named('audit.actorKind.', a.audit.actor.kind) }));
const href = (a) => (a.job ? jobPath(a.job.id) : a.event ? eventPath(a.event.id) : '#/verwaltung/verlauf/' + a.audit.number);

export default {
  id: 'history.activities', route: '/verlauf/aktivitaeten', nav: { section: 'history', label: 'history.nav.activities', icon: 'history', order: 50, permission: ['history.viewAll', 'history.viewAlerts', 'audit.view'] },
  render(el, ctx) {
    const kinds = [can('history.viewOwn') && 'job', can('history.viewAlerts') && 'event', can('audit.view') && 'audit'].filter(Boolean);
    const list = dataList({
      id: 'history.activities', ctx, path: '/history/activities', live: ['history', 'audit'], sort: '-at', label: t('history.nav.activities'), name: text, href, search: 'history.activity.search',
      columns: [
        { key: 'text', label: 'history.activity.what', primary: true, wrap: true, minWidth: 230, render: (a) => h('span', { class: 'activity' }, icon(ICON[a.kind], { size: 15 }), h('span', {}, text(a))) },
        { key: 'at', label: 'history.column.at', width: 150, sort: true, sortDesc: true, format: 'dateTime', hideBelow: 500, under: (a) => fmt.dateTimeShort(a.at) },
        { key: 'state', label: 'history.column.state', width: 150, hideBelow: 700, render: state, under: state },
        { key: 'kind', label: 'history.activity.kind', width: 140, hideBelow: 1000, render: (a) => t('history.activity.kind.' + a.kind) },
        { key: 'person', label: 'history.column.person', width: 180, hideBelow: 850, render: who },
        { key: 'printer', label: 'history.column.printer', width: 170, hidden: true, render: (a) => (a.job || a.event)?.printer?.name },
        { key: 'computer', label: 'history.column.computer', width: 140, hidden: true, render: (a) => (a.job || a.event)?.computer },
      ],
      filters: [
        { name: 'at', type: 'period', label: 'history.column.at', pinned: true },
        { name: 'kind', type: 'multi', label: 'history.activity.kind', pinned: true, options: choices(kinds, 'history.activity.kind.') },
        { name: 'person', type: 'person', label: 'history.column.person', pinned: true, kind: 'user' },
        { name: 'severity', type: 'multi', label: 'history.column.severity', options: choices(SEVERITIES, 'history.severity.') },
        { name: 'computer', type: 'text', label: 'history.column.computer' },
      ],
      empty: { icon: 'history', title: t('ui.table.empty') },
      views: [{ id: 'today', label: 'history.view.today', query: { at: 'today' } }],
    });
    ctx.onQuery(list.applyQuery);
    el.append(pageHeader({ title: t('history.nav.activities'), subtitle: t('history.activity.intro') }), list);
  },
};
