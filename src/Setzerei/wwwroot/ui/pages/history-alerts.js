// SPDX-License-Identifier: MIT
// Verschickte Alarme mit dem Stand ihrer Zustellung.

import { t, h, api, seg, can, fmt, dataList, pageHeader, split, kv, statusDot, notice, isAbort, errorNotice, errorText, live, table } from '../kit.js';
import { SEVERITIES, choices, named, severity, textOf } from './history-common.js';
import { eventPath } from './history-events.js';

const KIND_TONE = { alert: 'critical', recovery: 'good', test: 'off' };
const DELIVERY_TONE = { pending: 'busy', sent: 'good', partial: 'warning', failed: 'critical', notDelivered: 'critical' };
const kind = (a) => statusDot(KIND_TONE[a.kind], t('alerts.kind.' + a.kind));
const delivery = (a) => statusDot(DELIVERY_TONE[a.status], t('alerts.delivery.' + a.status));
/** Stand einer einzelnen Zustellung (E-Mail oder Webhook). */
export const deliveryStatus = (d) => statusDot(DELIVERY_TONE[d.status], t('mail.status.' + d.status));

function body(d) {
  const a = d.alert;
  return h('div', { class: 'stack' },
    d.error ? notice('error', errorText(d.error)) : null,
    kv([[t('alerts.column.kind'), kind(a)], [t('history.column.at'), fmt.dateTime(a.at)], [t('alerts.column.rule'), can('operations.alertsView') && a.rule.id ? h('a', { href: '#/verwaltung/alarme/' + seg(a.rule.id) }, a.rule.name) : a.rule.name],
      [t('history.column.severity'), severity(a)], [t('history.column.printer'), a.printer?.name], [t('history.column.detail'), d.detail],
      a.suppressed ? [t('alerts.column.suppressed'), fmt.integer(a.suppressed)] : null, a.eventId ? [t('history.column.message'), h('a', { href: eventPath(a.eventId) }, t('alerts.showEvent'))] : null], { skipEmpty: true }),
    h('section', {}, h('h3', { class: 'section-label' }, t('alerts.deliveries')), table({
      rows: d.deliveries.map((x, i) => ({ ...x, id: String(i) })), filter: false, label: t('alerts.deliveries'), empty: { icon: 'mail', title: t('alerts.noDeliveries') },
      columns: [
        { key: 'target', label: 'alerts.column.target', minWidth: 150, wrap: true, render: (x) => h('span', {}, x.target, x.error ? h('span', { class: 'cell-under' }, errorText(x.error)) : null) },
        { key: 'status', label: 'alerts.column.delivery', width: 130, render: (x) => h('span', { title: x.nextAt ? t('mail.nextAt', { date: fmt.dateTimeShort(x.nextAt) }) : x.finishedAt ? fmt.dateTime(x.finishedAt) : '' }, deliveryStatus(x)) },
      ],
    })));
}

export default {
  id: 'history.alerts', route: '/verlauf/alarme/:id?', nav: { section: 'history', label: 'history.nav.alerts', icon: 'mail', order: 40, permission: 'history.viewAlerts' },
  render(el, ctx) {
    const list = dataList({
      id: 'history.alerts', ctx, path: '/alerts', live: 'alerts', sort: '-at', label: t('history.nav.alerts'), name: (a) => textOf(a.message), onOpen: (a) => open(a.id),
      exportPath: can('history.export') ? '/alerts/export' : undefined, exportFormats: ['xlsx', 'csv', 'jsonl'],
      columns: [
        { key: 'message', label: 'history.column.message', primary: true, wrap: true, minWidth: 220, render: (a) => textOf(a.message) },
        { key: 'kind', label: 'alerts.column.kind', width: 150, hideBelow: 560, render: kind, under: kind },
        { key: 'at', label: 'history.column.at', width: 150, sort: true, sortDesc: true, format: 'dateTime', hideBelow: 500, under: (a) => fmt.dateTimeShort(a.at) },
        { key: 'rule', label: 'alerts.column.rule', width: 200, sort: 'ruleName', hideBelow: 900, render: (a) => a.rule.name },
        { key: 'status', label: 'alerts.column.delivery', width: 170, hideBelow: 700, render: delivery, under: delivery },
        { key: 'severity', label: 'history.column.severity', width: 120, hidden: true, render: severity },
        { key: 'printer', label: 'history.column.printer', width: 170, hidden: true, render: (a) => a.printer?.name },
        { key: 'suppressed', label: 'alerts.column.suppressed', width: 170, align: 'end', format: 'integer', hidden: true },
      ],
      filters: [
        { name: 'at', type: 'period', label: 'history.column.at', pinned: true },
        { name: 'kind', type: 'multi', label: 'alerts.column.kind', pinned: true, options: choices(['alert', 'recovery', 'test'], 'alerts.kind.') },
        { name: 'status', type: 'multi', label: 'alerts.column.delivery', pinned: true, options: choices(['pending', 'sent', 'partial', 'failed'], 'alerts.delivery.') },
        { name: 'severity', type: 'multi', label: 'history.column.severity', options: choices(SEVERITIES, 'history.severity.') },
        { name: 'cause', type: 'multi', label: 'alerts.column.cause', options: choices(['event', 'printerDown', 'queue', 'task', 'storage'], 'alerts.cause.') },
        { name: 'ruleName', type: 'text', label: 'alerts.column.rule' },
      ],
      empty: { icon: 'mail', title: t('alerts.empty'), text: t('alerts.emptyText'), actions: can('operations.alertsView') ? [{ label: 'alerts.toRules', onClick: () => ctx.navigate('#/verwaltung/alarme') }] : [] },
      views: [{ id: 'failed', label: 'alerts.view.failed', query: { status: 'partial,failed' } }],
    });
    let shown = null;
    const view = split(list, { onClose: () => { shown = null; list.setActive(null); } });
    async function open(id, quiet = false) {
      shown = id;
      list.setActive(id);
      try {
        const d = await api.get('/alerts/' + seg(id), { signal: ctx.signal, background: quiet });
        if (shown === id) view.show({ title: textOf(d.alert.message), body: body(d), focus: !quiet });
      } catch (e) { if (!isAbort(e) && !quiet) view.show({ title: named('alerts.kind.', 'alert'), body: errorNotice(e) }); }
    }
    ctx.onQuery(list.applyQuery);
    ctx.onDispose(live.on('alerts', (x) => { if (x?.alert && x.alert === shown) open(shown, true); }));
    el.append(pageHeader({ title: t('history.nav.alerts'), subtitle: t('alerts.intro') }), view);
    if (ctx.params.id) open(ctx.params.id);
  },
};
