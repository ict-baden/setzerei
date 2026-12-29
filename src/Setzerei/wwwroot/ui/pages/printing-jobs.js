// SPDX-License-Identifier: MIT
// Offene Aufträge: Arbeitsliste mit Sammelaktionen; ein Auftrag mit Werten, Vorschau, Ablauf und allem, was sich an ihm noch tun lässt.
// Fertige Aufträge zeigt der Verlauf (history-jobs.js).

import { t, h, replace, ago, api, seg, fmt, live, can, breadcrumb, card, chip, dataList, debounce, errorNotice, errorText, has, isAbort, keepFocus, kv, loading, pageHeader, person, preview } from '../kit.js';
import { OPEN_STATES, SOURCES, jobActions, jobHistoryHref, jobHref, jobName, jobNotice, jobState, previewProblem, printHref, printerLink, queueHref, templateName } from './printing-common.js';
import { originLink } from './history-common.js';
import { labelPager } from './printing-print.js';

const VIEW = ['print.submit', 'history.viewOwn', 'history.viewAll'];

/** Etiketten eines Auftrags, z. B. „12“ oder „6 × 2“. */
const labels = (job) => (job.copies > 1 ? t('printing.labelsCopies', { labels: job.labels / job.copies, copies: job.copies }) : fmt.integer(job.labels));

/** Wer gedruckt hat; ohne Namen, wenn die Einstellung ihn verbirgt oder er nicht mehr bekannt ist. */
const creatorOf = (job, detail) => (job.createdBy?.name ? person(job.createdBy, detail) : job.personHidden ? h('span', { class: 'muted' }, t('history.personHidden')) : null);

/**
 * Spalten der Auftragslisten; auch die Seite einer Warteschlange benutzt sie.
 * @param {object} [o] printer: Spalte „Drucker“ zeigen
 */
export const jobColumns = (o = {}) => [
  { key: 'name', label: 'printing.field.job', primary: true, sort: o.sort !== false, minWidth: 170, value: (x) => jobName(x.job) },
  { key: 'state', label: 'printing.field.state', sort: o.sort !== false, width: 190, hideBelow: 480, render: (x) => jobState(x.job), under: (x) => jobState(x.job) },
  o.printer !== false && { key: 'printer', label: 'printing.field.printer', sort: true, width: 160, hideBelow: 640, value: (x) => x.job.printer.name, under: (x) => x.job.printer.name },
  { key: 'labels', label: 'printing.field.labels', sort: o.sort !== false, sortDesc: true, align: 'end', width: 100, hideBelow: 760, value: (x) => labels(x.job) },
  { key: 'createdBy', label: 'printing.field.createdBy', width: 170, hideBelow: 900, render: (x) => creatorOf(x.job, x.job.onBehalfOf || undefined) },
  { key: 'createdAt', label: 'printing.field.createdAt', sort: o.sort !== false, sortDesc: true, width: 140, hideBelow: 700, render: (x) => ago(x.job.createdAt) },
  { key: 'template', label: 'printing.field.template', sort: o.sort !== false, hidden: true, width: 170, value: (x) => x.job.template?.name },
  { key: 'source', label: 'printing.field.source', hidden: true, width: 140, value: (x) => t('printing.source.' + x.job.source) },
  { key: 'computer', label: 'printing.field.computer', hidden: true, width: 150, value: (x) => x.job.computer },
  { key: 'changedAt', label: 'printing.field.changedAt', sort: o.sort !== false, sortDesc: true, hidden: true, width: 140, render: (x) => ago(x.job.changedAt) },
].filter(Boolean);

/** Sammelaktionen; was für einen Auftrag nicht geht, nennt das Ergebnis einzeln. */
export const jobBulk = () => ['release', 'hold', 'retry', 'cancel'].map(action => ({
  id: action, label: 'printing.action.' + action, icon: { release: 'play', hold: 'pause', retry: 'refresh', cancel: 'stop' }[action], danger: action === 'cancel',
  confirm: action === 'cancel' ? (rows) => ({ title: t('printing.cancelTitle'), text: t('printing.cancelMany', { count: rows.length }), confirmLabel: 'printing.action.cancel' }) : undefined,
  run: (ids) => api.post('/print/jobs/bulk', { action, ids }),
}));

const list = {
  id: 'printing.jobs', route: '/auftraege', nav: { section: 'print', label: 'printing.nav.jobs', icon: 'list', order: 20, permission: VIEW },
  render(el, ctx) {
    const jobs = dataList({
      id: 'printing.jobs', ctx, path: '/print/jobs', fixedQuery: { 'filter.state': OPEN_STATES.join(',') }, live: 'jobs', sort: '-createdAt', search: 'printing.searchJobs', label: t('printing.nav.jobs'), key: (x) => x.job.id, name: (x) => jobName(x.job), href: (x) => jobHref(x.job.id),
      columns: jobColumns(),
      filters: [
        { name: 'state', type: 'multi', label: 'printing.field.state', pinned: true, options: OPEN_STATES.map(x => ({ value: x, label: 'printing.state.' + x })) },
        { name: 'createdAt', type: 'period', label: 'printing.field.createdAt', pinned: true },
        { name: 'printer', type: 'text', label: 'printing.field.printer' },
        { name: 'template', type: 'text', label: 'printing.field.template' },
        { name: 'createdById', type: 'person', label: 'printing.field.createdBy' },
        { name: 'source', type: 'multi', label: 'printing.field.source', options: SOURCES.map(x => ({ value: x, label: 'printing.source.' + x })) },
      ],
      views: [{ id: 'held', label: 'printing.viewHeld', query: { state: 'held' } }, { id: 'attention', label: 'printing.viewAttention', query: { state: 'unclear' } }],
      bulk: jobBulk(), rowActions: (x) => jobActions(x, { done: () => jobs.reload(), open: (id) => ctx.navigate(jobHref(id)) }),
      empty: { icon: 'check', title: t('printing.noJobs'), text: t('printing.noJobsText'), actions: can('print.submit') ? [{ label: 'printing.command.print', icon: 'print', onClick: () => ctx.navigate('#/druck') }] : [] },
    });
    ctx.onQuery(jobs.applyQuery);
    el.append(pageHeader({ title: t('printing.nav.jobs'), subtitle: t('printing.jobsIntro'), actions: [can('print.submit') && { label: 'printing.command.print', icon: 'print', kind: 'primary', onClick: () => ctx.navigate('#/druck') }, can('history.viewOwn') && { label: 'printing.toHistory', icon: 'history', onClick: () => ctx.navigate('#/verlauf/auftraege') }] }), jobs);
  },
};

// ---------- Ein Auftrag ----------

const EVENT_DOT = { printed: 'good', confirmPrinted: 'good', sent: 'good', unclear: 'critical', failed: 'critical', confirmNotPrinted: 'critical', postponed: 'warning', withheld: 'warning', restored: 'warning' };

function eventRow(e) {
  const args = { ...e.details };
  const target = e.action === 'reprinted' && args.job ? h('a', { href: jobHref(args.job) }, t('printing.showJob')) : null;
  return h('li', {}, h('span', { class: ['dot', 'dot-' + (EVENT_DOT[e.action] || 'unknown')], 'aria-hidden': 'true' }),
    h('div', {}, h('div', { class: 'row' }, h('strong', {}, has('printing.event.' + e.action) ? t('printing.event.' + e.action, args) : e.action), target),
      e.error ? h('p', { class: 'small' }, errorText(e.error)) : null, e.comment ? h('p', { class: 'small quote' }, e.comment) : null),
    h('span', { class: 'muted small timeline-when' }, fmt.dateTime(e.at), e.actor?.name ? ' · ' + e.actor.name : ''));
}

/** Tabelle der eingegebenen Werte; mehrere Datensätze stehen untereinander. */
function valuesCard(d) {
  const { values } = d;
  let body;
  if (d.valuesHidden) body = h('p', { class: 'muted' }, t('printing.valuesHidden'));
  else if (!values) body = h('p', { class: 'muted' }, t(d.item.job.template ? 'printing.valuesExpired' : 'printing.valuesRaw'));
  else {
    // Ein einzelner Datensatz liest sich als Liste besser denn als Tabelle mit einer Zeile
    const single = values.recordCount === 1 && values.records.length === 1;
    const entered = Object.entries(single ? { ...values.values, ...values.records[0] } : values.values);
    const keys = [...new Set(values.records.flatMap(Object.keys))];
    const computed = Object.entries(values.first || {}).filter(([k]) => ![...entered.map(([x]) => x), ...keys].some(x => x.toLowerCase() === k.toLowerCase()));
    body = h('div', { class: 'stack' },
      entered.length ? kv(entered.map(([k, v]) => [k, v])) : values.recordCount ? null : h('p', { class: 'muted' }, t('printing.noFields')),
      computed.length ? h('section', {}, h('h3', { class: 'section-label' }, t('printing.firstLabel')), kv(computed.map(([k, v]) => [k, v]))) : null,
      values.recordCount && !single ? h('section', {}, h('h3', { class: 'section-label' }, t('printing.records', { count: values.recordCount, shown: values.records.length })),
        h('div', { class: 'tbl-scroll' }, h('table', { class: 'tbl-table' }, h('thead', {}, h('tr', {}, keys.map(k => h('th', { scope: 'col' }, k)))), h('tbody', {}, values.records.map(r => h('tr', {}, keys.map(k => h('td', {}, r[k] ?? '')))))))) : null);
  }
  return card({ title: t('printing.valuesTitle'), body });
}

const detail = {
  id: 'printing.job', parent: 'printing.jobs', route: '/auftraege/:id', permission: VIEW,
  async render(el, ctx) {
    const path = '/print/jobs/' + seg(ctx.params.id);
    let d;
    try { d = await api.get(path, { signal: ctx.signal }); } catch (e) { if (e.status === 404) { ctx.missing(); return; } throw e; }
    const head = h('div');
    const main = h('div', { class: 'aside-cards' });
    const history = h('div');
    const drawing = pictureCard();
    el.append(head, h('div', { class: 'with-aside aside-half' }, main, h('div', { class: 'aside-sticky' }, drawing.el)), history);

    function pictureCard() {
      if (!d.item.job.template || !d.values) return { el: null, draw() {} };
      const view = preview({ alt: t('printing.previewOf', { name: jobName(d.item.job) }), height: 'min(46vh, 420px, 90vw)' });
      ctx.onDispose(view.dispose);
      const draw = debounce(async () => {
        view.setMessage(loading());
        try { view.setSource(await api.blob(path + '/preview', { query: { index: pager.index(), maxSize: 1400 }, signal: ctx.signal })); } catch (e) { if (!isAbort(e)) view.setMessage(previewProblem(e)); }
      }, 60);
      ctx.onDispose(() => draw.cancel());
      const pager = labelPager(draw);
      pager.setMax(d.quantity); // verschiedene Etiketten über alle Datensätze
      return { el: card({ title: t('printing.preview'), actions: [pager.el], body: h('div', { class: 'stack' }, view, h('p', { class: 'muted small' }, t('printing.previewAgain'))) }), draw };
    }

    function draw() {
      const { item } = d;
      const { job } = item;
      const name = jobName(job);
      ctx.title(name);
      const o = { done: load, open: (id) => ctx.navigate(jobHref(id)) };
      const actions = jobActions(item, o).filter(a => job.state !== 'unclear' || !a.id.startsWith('confirm'));
      keepFocus(el, () => {
        replace(head, breadcrumb([{ href: ctx.listHref('/auftraege'), text: t('printing.nav.jobs') }, { text: name }]),
          pageHeader({ title: name, icon: 'print', subtitle: h('span', { class: 'row' }, jobState(job), h('span', {}, t('printing.labelCount', { count: job.labels })), h('span', {}, '·'), ago(job.createdAt)),
            actions: [...actions.map((a, i) => ({ label: a.label, icon: a.icon, onClick: a.onClick, focus: 'job:' + a.id, kind: a.danger ? 'danger' : i === 0 && ['release', 'retry'].includes(a.id) ? 'primary' : undefined })),
              can('history.viewOwn') && { label: 'printing.showHistory', icon: 'history', kind: 'ghost', focus: 'job:history', onClick: () => ctx.navigate(jobHistoryHref(job.id)) }].filter(Boolean) }),
          jobNotice(item, { ...o, buttons: false }) || h('div'));
        replace(main,
          card({ title: t('printing.jobTitle'), body: kv([
            [t('printing.field.printer'), h('span', { class: 'row' }, printerLink(job.printer), h('a', { class: 'small', href: queueHref(job.printer.id) }, t('printing.queue')))],
            d.requestedPrinter.id !== job.printer.id ? [t('printing.field.requestedPrinter'), d.requestedPrinter.name] : null,
            [t('printing.field.template'), job.template ? h('span', { class: 'row' }, can('print.submit') ? h('a', { href: printHref(job.template.id) }, templateName(job.template.name)) : templateName(job.template.name), job.revision ? h('span', { class: 'muted' }, t('printing.revision', { revision: job.revision })) : null, d.published ? null : chip(t('printing.notPublished'), { tone: 'warning' })) : t('printing.rawJob')],
            [t('printing.field.labels'), job.copies > 1 ? t('printing.labelsWithCopies', { count: job.labels, labels: job.labels / job.copies, copies: job.copies }) : fmt.integer(job.labels)],
            [t('printing.field.createdBy'), creatorOf(job, job.onBehalfOf ? t('printing.onBehalfOf', { name: job.onBehalfOf }) : undefined)],
            [t('printing.field.createdAt'), fmt.dateTime(job.createdAt)],
            d.sentAt ? [t('printing.field.sentAt'), fmt.dateTime(d.sentAt)] : null,
            item.holdUntil && job.state === 'held' ? [t('printing.field.holdUntil'), fmt.dateTime(item.holdUntil)] : null,
            [t('printing.field.source'), h('span', {}, t('printing.source.' + job.source), job.origin?.name ? [' – ', originLink(job.origin)] : null)],
            job.computer ? [t('printing.field.computer'), job.computer] : null,
            item.priority ? [t('printing.field.priority'), fmt.integer(item.priority)] : null,
            job.reprintOf ? [t('printing.field.reprintOf'), h('a', { href: jobHref(job.reprintOf) }, t('printing.showJob'))] : null,
            d.reason ? [t('printing.field.reason'), d.reason] : null,
            job.confirmedBy?.name ? [t('printing.field.confirmedBy'), job.confirmedBy.name] : null,
            [t('printing.field.data'), t('printing.dataFacts', { size: fmt.bytes(d.dataSize), language: d.language.toUpperCase(), dpi: d.dpi })],
            [t('printing.field.id'), job.id, { mono: true, copy: true }],
          ]) }),
          valuesCard(d),
          d.warnings.length ? card({ title: t('printing.warnings'), body: h('ul', { class: 'plain-list' }, d.warnings.map(x => h('li', {}, x))) }) : null,
          d.reprints.length ? card({ title: t('printing.reprints'), body: h('ul', { class: 'feed' }, d.reprints.map(j => h('li', {}, h('a', { href: jobHref(j.id) }, fmt.dateTime(j.createdAt)), jobState(j), h('span', { class: 'muted' }, j.printer.name + ' · ' + t('printing.labelCount', { count: j.labels })))))}) : null);
        replace(history, card({ title: t('printing.historyTitle'), className: 'job-history', body: h('ol', { class: 'timeline' }, [...d.events].reverse().map(eventRow)) }));
      });
    }
    async function load() {
      try { d = await api.get(path, { signal: ctx.signal, background: true }); draw(); } catch (e) { if (isAbort(e)) return; if (e.status === 404) ctx.missing(); else replace(head, errorNotice(e, load)); }
    }
    const soon = debounce(load, 80);
    ctx.onDispose(live.on('jobs', (x) => { if (!x?.id || x.id === ctx.params.id) soon(); }));
    ctx.onDispose(live.onResync(soon));
    ctx.onDispose(() => soon.cancel());
    draw();
    drawing.draw();
  },
};

export default [list, detail];
