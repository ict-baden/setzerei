// SPDX-License-Identifier: MIT
// Nutzung der Drucker: wann zuletzt gedruckt wurde, von wem und wie viel im Zeitraum; so fallen ungenutzte Geräte auf.

import { t, h, api, ago, button, chip, debounce, download, fmt, isAbort, live, menu, pageHeader, parseDay, stat, statusDot, table, toast } from '../kit.js';
import { jobHistoryHref } from './printing-common.js';

const DAYS = [30, 90, 180, 365];

export default {
  id: 'reports.printers', route: '/auswertung/drucker', nav: { section: 'reports', label: 'ui.nav.printerUse', icon: 'printer', order: 20, permission: 'reports.view' },
  async render(el, ctx) {
    let days = DAYS.includes(Number(ctx.query.tage)) ? Number(ctx.query.tage) : 90;
    let only = ctx.query.ungenutzt === '1';
    let rows = [];
    const numbers = h('div', { class: 'stats' });
    const choose = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', 'aria-label': t('reports.printers.period') }, DAYS.map(d => h('option', { value: String(d) }, t('reports.printers.lastDays', { count: d })))));
    choose.value = String(days);
    const idle = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', checked: only }));
    const list = table({
      label: t('ui.nav.printerUse'), rows: [], key: (r) => r.id ?? r.name, sort: { key: 'last', dir: 'desc' }, toolbar: [choose, h('label', { class: 'pop-check' }, idle, h('span', {}, t('reports.printers.onlyUnused')))],
      empty: { icon: 'printer', title: t('reports.printers.empty') },
      columns: [
        { key: 'name', label: 'reports.printers.name', minWidth: 170, value: (r) => r.name, render: (r) => h('span', { class: 'row' }, r.id && r.enabled != null ? h('a', { href: '#/drucker/' + encodeURIComponent(r.id) }, r.name) : r.name, r.enabled == null ? chip(t('reports.printers.deleted')) : r.enabled ? null : chip(t('printers.health.disabled'))) },
        { key: 'group', label: 'reports.printers.group', width: 180, value: (r) => r.group ?? '', hideBelow: 950 },
        { key: 'place', label: 'reports.printers.atComputer', width: 180, value: (r) => [r.site?.name, r.atComputer?.name].filter(Boolean).join(' · '), render: (r) => (r.atComputer ? h('span', { class: 'person-text' }, h('a', { href: '#/computer/' + encodeURIComponent(r.atComputer.id) }, r.atComputer.name), r.site ? h('span', { class: 'muted small' }, r.site.name) : null) : null), hideBelow: 1250 },
        { key: 'last', label: 'reports.printers.last', width: 160, value: (r) => r.last?.at ?? r.lastDay ?? '', render: last, hideBelow: 420, under: last },
        { key: 'person', label: 'reports.printers.person', width: 220, value: (r) => r.last?.person?.name ?? '', render: (r) => (r.last ? h('span', { class: 'person-text' }, h('span', {}, r.last.person?.name ?? r.last.origin ?? '–'), r.last.computer ? h('span', { class: 'muted small' }, r.last.computer) : null) : null), hideBelow: 700 },
        { key: 'template', label: 'reports.printers.template', width: 200, value: (r) => r.last?.template ?? '', hideBelow: 1150 },
        { key: 'jobs', label: 'reports.jobs', width: 110, align: 'end', value: (r) => r.jobs, render: (r) => fmt.integer(r.jobs), hideBelow: 800 },
        { key: 'labels', label: 'reports.labels', width: 110, align: 'end', value: (r) => r.labels, render: (r) => fmt.integer(r.labels), hideBelow: 560 },
      ],
      rowActions: (r) => (r.last && ctx.can(['history.viewOwn', 'history.viewAll']) ? [{ label: 'reports.printers.openJob', icon: 'history', onClick: () => ctx.navigate(jobHistoryHref(r.last.id)) }] : []),
    });
    function last(r) {
      if (!r.lastDay && !r.last) return statusDot('off', t('reports.printers.never'));
      const when = r.last ? ago(r.last.at) : fmt.date(parseDay(r.lastDay));
      return h('span', { class: 'row' }, when, r.unused ? chip(t('reports.printers.unused'), { tone: 'warning' }) : null);
    }
    async function load() {
      rows = (await api.get('/reports/printers', { query: { days }, signal: ctx.signal, background: true })).items;
      draw();
    }
    function draw() {
      const unused = rows.filter(r => r.unused);
      numbers.replaceChildren(stat({ label: t('reports.printers.count'), value: fmt.integer(rows.length) }), stat({ label: t('reports.printers.used'), value: fmt.integer(rows.length - unused.length) }), stat({ label: t('reports.printers.unused'), value: fmt.integer(unused.length), tone: unused.length ? 'warning' : undefined, sub: t('reports.printers.unusedHelp', { count: days }) }));
      list.update(only ? unused : rows);
    }
    const address = () => ctx.setQuery({ ...(days === 90 ? {} : { tage: String(days) }), ...(only ? { ungenutzt: '1' } : {}) });
    choose.addEventListener('change', () => { days = Number(choose.value); address(); load().catch(e => { if (!isAbort(e)) toast(e); }); });
    idle.addEventListener('change', () => { only = idle.checked; address(); draw(); });
    const save = button({ label: 'ui.list.export', icon: 'download', attrs: { 'aria-haspopup': 'menu' } });
    save.addEventListener('click', () => menu(save, ['xlsx', 'csv', 'jsonl'].map(format => ({ text: t('ui.list.exportAs', { format: format.toUpperCase() }), icon: 'download', onClick: () => download('/reports/printers/export', { query: { days, format, language: ctx.lang() } }).catch(toast) }))));
    const again = debounce(() => load().catch(e => { if (!isAbort(e)) toast(e); }), 1500);
    ctx.onDispose(live.on('jobs', again));
    ctx.onDispose(() => again.cancel());
    await load();
    el.append(pageHeader({ title: t('ui.nav.printerUse'), subtitle: t('reports.printers.intro'), actions: ctx.can(['history.export']) ? [save] : [] }), numbers, list);
  },
};
