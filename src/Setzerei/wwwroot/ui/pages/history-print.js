// SPDX-License-Identifier: MIT
// Liste zum Drucken: Druckaufträge oder Meldungen mit denselben Filtern wie die Liste, nach Tagen gruppiert, mit Summen.

import { t, h, api, can, fmt, store, replace, button, breadcrumb, emptyState, hashFor, isoDay, notice, pageHeader, periodLabel, picksText, toApiQuery } from '../kit.js';
import { EVENT_COLUMNS, eventFilters } from './history-events.js';
import { JOB_COLUMNS, jobFilters } from './history-jobs.js';
import { formatValue } from '../kit/table.js';

const MAX = 2000;
const KINDS = {
  auftraege: { list: '/verlauf/auftraege', path: '/history/jobs', label: 'history.nav.jobs', at: 'createdAt', permission: 'history.viewOwn', columns: JOB_COLUMNS, show: ['createdAt', 'name', 'state', 'printer', 'template', 'labels', 'person'], filters: jobFilters },
  fehler: { list: '/verlauf/fehler', path: '/history/events', label: 'history.nav.errors', at: 'at', permission: 'history.viewAlerts', columns: EVENT_COLUMNS, show: ['at', 'message', 'severity', 'status', 'printer', 'comment'], filters: eventFilters, fixed: { 'filter.severity': 'error,critical' } },
  ereignisse: { list: '/verlauf/ereignisse', path: '/history/events', label: 'history.nav.events', at: 'at', permission: 'history.viewAlerts', columns: EVENT_COLUMNS, show: ['at', 'message', 'severity', 'status', 'printer', 'comment'], filters: eventFilters },
};

/** Gesetzte Filter als Zeilen, damit der Ausdruck sagt, was er zeigt. */
function filterText(filters, query) {
  const rows = filters.filter(f => query[f.name]).map(f => {
    const v = query[f.name];
    const picked = (list) => list.map(x => (typeof f.options === 'object' ? f.options.find(o => String(o.value) === x) : null)).map((o, i) => (o ? o.text ?? t(o.label) : list[i])).join(', ');
    const text = f.type === 'period' ? periodLabel(v) : f.type === 'pick' ? picksText(v, f.text) : f.type === 'person' ? v.slice(v.indexOf('~') + 1) : f.type === 'text' ? v : picked(v.split(',').map(decodeURIComponent));
    return t(f.label) + ': ' + text;
  });
  if (query.q) rows.push(t('history.print.search') + ': ' + query.q);
  return rows;
}

export default {
  id: 'history.print', parent: 'history.jobs', route: '/verlauf/druckliste/:kind', permission: ['history.viewOwn', 'history.viewAlerts'],
  async render(el, ctx) {
    const kind = Object.hasOwn(KINDS, ctx.params.kind) && can(KINDS[ctx.params.kind].permission) ? KINDS[ctx.params.kind] : null;
    if (!kind) { ctx.missing(); return; }
    const filters = kind.filters();
    // immer in zeitlicher Folge: Die Tage gliedern die Liste
    const query = { ...kind.fixed, ...toApiQuery(filters, { ...ctx.query, sort: '-' + kind.at }) };
    const rows = [];
    let cursor;
    let total = null;
    do {
      const page = await api.get(kind.path, { query: { ...query, limit: 500, cursor }, signal: ctx.signal });
      total ??= page.total;
      rows.push(...page.items);
      cursor = page.next;
    } while (cursor && rows.length < MAX);
    const columns = kind.show.map(k => kind.columns.find(c => c.key === k));
    const days = Map.groupBy(rows, r => isoDay(new Date(r[kind.at])));
    const jobs = kind.path === '/history/jobs';
    const sum = (list) => (jobs ? t('history.print.jobs', { count: list.length, labels: list.reduce((a, j) => a + j.labels, 0) }) : t('history.print.events', { count: list.length }));
    const cell = (c, r) => {
      const v = c.key === kind.at ? fmt.time(r[c.key]) : c.plain ? c.plain(r) : c.render ? c.render(r) : formatValue(r[c.key], c.format);
      return h('td', { class: c.align === 'end' && 'num' }, v ?? '–');
    };
    const title = t(kind.label);
    ctx.title(title);
    replace(el, breadcrumb([{ text: title, href: hashFor(kind.list, ctx.query) }, { text: t('history.print.title') }]),
      pageHeader({ title, subtitle: h('span', {}, filterText(filters, ctx.query).join(' · ') || t('ui.view.all')), actions: [button({ label: 'history.print.now', icon: 'print', kind: 'primary', disabled: !rows.length, onClick: () => window.print() })] }),
      cursor ? notice('warning', t('history.print.cut', { count: rows.length })) : null,
      rows.length ? h('div', { class: 'print-scroll', tabindex: '0', role: 'region', 'aria-label': title }, h('table', { class: 'print-list' },
        h('thead', {}, h('tr', {}, columns.map(c => h('th', { scope: 'col', class: c.align === 'end' && 'num' }, t(c.label))))),
        [...days.values()].map(list => h('tbody', {}, h('tr', { class: 'print-day' }, h('th', { scope: 'rowgroup', colspan: String(columns.length) }, h('span', {}, fmt.date(list[0][kind.at])), h('span', { class: 'print-sum' }, sum(list)))),
          list.map(r => h('tr', {}, columns.map(c => cell(c, r))))))))
        : emptyState({ icon: 'print', title: t('ui.table.noMatch') }),
      rows.length ? h('p', { class: 'print-foot' }, h('strong', {}, t('history.print.total') + ': ' + sum(rows)), h('span', { class: 'muted' }, t('history.print.made', { server: store.info.instanceName, date: fmt.dateTimeShort(new Date()) }))) : null);
  },
};
