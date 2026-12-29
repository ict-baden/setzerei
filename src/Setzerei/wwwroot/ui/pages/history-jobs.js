// SPDX-License-Identifier: MIT
// Druckverlauf: Liste der Druckaufträge und Seite eines Auftrags mit Etiketten, Vorschau, Ablauf und Meldungen.

import { t, h, replace, api, seg, can, fmt, live, store, debounce, clamp, hashFor, dataList, pageHeader, breadcrumb, card, kv, notice, button, preview, chip, isAbort, errorText, errorNotice, emptyState, loading, registerSearch, sharedViews, statusDot, keepFocus } from '../kit.js';
import { getJobActions } from '../registry.js';
import { JOB_STATES, PRINT_SOURCES, choices, errorName, errorOf, eventStatus, eventText, facet, jobName, jobState, material, materialName, named, originLink, personOf, severity, templateName } from './history-common.js';
import { OPEN_STATES, jobHref, printerLink, printHref } from './printing-common.js';

const LIST = '/verlauf/auftraege';
/** Adresse eines Druckauftrags. */
export const jobPath = (id) => '#' + LIST + '/' + seg(id);
const actionsFor = (job) => getJobActions().filter(a => can(a.permission) && (!a.visible || a.visible(job)));

registerSearch({
  id: 'history.jobs', order: 40, label: 'history.nav.jobs', icon: 'history', permission: 'history.viewOwn',
  search: async (q, signal) => (await api.get('/history/jobs', { query: { q, limit: 5 }, signal, background: true })).items.map(j => ({ title: jobName(j), sub: j.printer.name + ' · ' + fmt.dateTimeShort(j.createdAt), href: jobPath(j.id) })),
});

const metadata = (j) => Object.entries(j.metadata || {}).map(([k, v]) => k + ': ' + v).join(', ');

/** Spalten der Druckaufträge, auch für die Liste zum Drucken. */
export const JOB_COLUMNS = [
  { key: 'name', label: 'history.column.name', primary: true, sort: true, minWidth: 190, render: jobName },
  { key: 'state', label: 'history.column.state', width: 190, hideBelow: 480, render: jobState, under: jobState },
  { key: 'createdAt', label: 'history.column.createdAt', width: 150, sort: true, sortDesc: true, format: 'dateTime', hideBelow: 520, under: (j) => fmt.dateTimeShort(j.createdAt) },
  { key: 'printer', label: 'history.column.printer', width: 170, sort: 'printerName', hideBelow: 700, render: (j) => j.printer.name, under: (j) => j.printer.name },
  { key: 'labels', label: 'history.column.labels', width: 90, align: 'end', sort: true, sortDesc: true, format: 'integer', hideBelow: 620 },
  { key: 'template', label: 'history.column.template', width: 180, sort: 'templateName', hideBelow: 1250, render: (j) => j.template && templateName(j.template.name) },
  { key: 'person', label: 'history.column.person', width: 170, hideBelow: 1000, render: (j) => personOf(j), plain: (j) => (j.personHidden ? t('history.personHidden') : j.createdBy?.name) },
  { key: 'source', label: 'history.column.source', width: 150, hideBelow: 1400, render: (j) => named('printing.source.', j.source) },
  { key: 'computer', label: 'history.column.computer', width: 130, sort: true, hidden: true },
  { key: 'origin', label: 'history.column.origin', width: 170, hidden: true, render: (j) => originLink(j.origin), plain: (j) => j.origin?.name },
  { key: 'material', label: 'history.column.material', width: 150, sort: true, hidden: true, render: (j) => material(j.material) },
  { key: 'metadata', label: 'history.column.metadata', width: 220, hidden: true, render: metadata },
  { key: 'revision', label: 'history.column.revision', width: 90, hidden: true },
  { key: 'copies', label: 'history.column.copies', width: 90, align: 'end', format: 'integer', hidden: true },
  { key: 'finishedAt', label: 'history.column.finishedAt', width: 150, sort: true, sortDesc: true, format: 'dateTime', hidden: true },
  { key: 'onBehalfOf', label: 'history.column.onBehalfOf', width: 160, hidden: true },
  { key: 'error', label: 'history.column.error', width: 240, hidden: true, render: errorOf },
];

/** Filter der Druckaufträge. */
export function jobFilters() {
  const path = '/history/jobs';
  return [
    { name: 'createdAt', type: 'period', label: 'history.column.createdAt', pinned: true },
    { name: 'state', type: 'multi', label: 'history.column.state', pinned: true, options: choices(JOB_STATES, 'printing.state.') },
    facet(path, 'printer', 'history.column.printer', { pinned: true }),
    facet(path, 'template', 'history.column.template'),
    can('history.viewAll') ? { name: 'person', type: 'person', label: 'history.column.person', kind: 'user' } : null,
    { name: 'source', type: 'multi', label: 'history.column.source', options: choices(PRINT_SOURCES, 'printing.source.') },
    facet(path, 'computer', 'history.column.computer'),
    facet(path, 'origin', 'history.column.origin'),
    facet(path, 'material', 'history.column.material', { text: (v) => materialName(v) }),
    facet(path, 'error', 'history.column.error', { text: errorName }),
    can('history.viewValues') ? { name: 'value', type: 'text', label: 'history.filter.value' } : null,
    { name: 'metadata', type: 'text', label: 'history.column.metadata' },
    { name: 'inspection', type: 'select', label: 'history.inspection', options: ['passed', 'failed', 'none'].map(x => ({ value: x, label: 'history.inspection.' + x })) },
    { name: 'reported', type: 'select', label: 'history.filter.reported', options: [{ value: 'false', label: 'history.reported.no' }, { value: 'true', label: 'history.reported.yes' }] },
  ].filter(Boolean);
}

const jobs = {
  id: 'history.jobs', route: LIST, nav: { section: 'history', label: 'history.nav.jobs', icon: 'print', order: 10, permission: 'history.viewOwn' },
  render(el, ctx) {
    const list = dataList({
      id: 'history.jobs', ctx, path: '/history/jobs', live: 'history', sort: '-createdAt', label: t('history.nav.jobs'), name: jobName, href: (j) => jobPath(j.id), search: 'history.job.search',
      columns: JOB_COLUMNS, filters: jobFilters(), viewStore: sharedViews('history.jobs', { canShare: can('history.viewAll') }),
      exportPath: can('history.export') ? '/history/jobs/export' : undefined, exportFormats: ['xlsx', 'csv', 'jsonl'],
      toolbar: [button({ icon: 'print', title: 'history.print.open', kind: 'ghost', onClick: () => ctx.navigate(hashFor('/verlauf/druckliste/auftraege', ctx.query)) })],
      rowActions: (j) => actionsFor(j).map(a => ({ label: a.label, icon: a.icon, danger: a.kind === 'danger', onClick: () => a.run(j, ctx) })),
      empty: { icon: 'print', title: t('history.job.empty'), text: t('history.job.emptyText') },
      views: [
        { id: 'today', label: 'history.view.today', query: { createdAt: 'today' } },
        can('history.viewAll') ? { id: 'mine', label: 'history.view.mine', query: { person: store.me.id + '~' + store.me.displayName } } : null,
        { id: 'open', label: 'history.view.open', query: { state: 'queued,waiting,held,sending' } },
        { id: 'bad', label: 'history.view.bad', query: { state: 'unclear,failed' } },
      ].filter(Boolean),
    });
    ctx.onQuery(list.applyQuery);
    el.append(pageHeader({ title: t('history.nav.jobs'), subtitle: t(can('history.viewAll') ? 'history.job.intro' : 'history.job.introOwn') }), list);
  },
};

/** Etiketten eines Auftrags zum Durchblättern: Vorschau, Werte, Prüfergebnis. */
function labelBrowser(d, ctx) {
  const url = '/history/jobs/' + seg(d.job.id) + '/labels';
  const BLOCK = 50;
  const blocks = new Map();
  let at = 1;
  let run = null;
  const total = d.labelRows;
  const position = /** @type {HTMLInputElement} */ (h('input', { type: 'number', class: 'input input-num pager-n', min: '1', max: String(total), value: '1', 'aria-label': t('history.label.number') }));
  const prev = button({ icon: 'arrowLeft', title: 'history.label.previous', kind: 'ghost', focus: 'prev', onClick: () => go(at - 1) });
  const next = button({ icon: 'arrowRight', title: 'history.label.next', kind: 'ghost', focus: 'next', onClick: () => go(at + 1) });
  const image = d.canPreview ? preview({ alt: t('history.label.preview'), height: '300px' }) : null;
  const facts = h('div', { class: 'stack' }, loading());
  position.addEventListener('change', () => go(Number(position.value) || 1));
  ctx.onDispose(() => { run?.abort(); image?.dispose(); });

  async function block(n) {
    if (!blocks.has(n)) blocks.set(n, (await api.get(url, { query: { first: n * BLOCK + 1, count: BLOCK }, signal: ctx.signal })).items);
    return blocks.get(n);
  }
  const showImage = debounce(async (n) => {
    run?.abort();
    run = new AbortController();
    const { signal } = run;
    try {
      const png = await api.blob(url + '/' + n + '/preview', { query: { size: 1000 }, signal });
      if (!signal.aborted) image.setSource(png);
    } catch (e) { if (!isAbort(e)) image.setMessage(h('span', { class: 'muted' }, errorText(e))); }
  }, 120);
  async function go(n) {
    at = clamp(Math.round(n), 1, total);
    position.value = String(at);
    prev.disabled = at === 1;
    next.disabled = at === total;
    if (image) { image.setMessage(loading()); showImage(at); }
    const wanted = at;
    try {
      const label = (await block(Math.floor((at - 1) / BLOCK))).find(x => x.number === at);
      if (wanted === at) replace(facts, label ? draw(label) : null);
    } catch (e) { if (!isAbort(e)) replace(facts, errorNotice(e, () => go(at))); }
  }
  function draw(label) {
    const values = Object.entries(label.values || {});
    const check = label.inspection;
    return [
      h('div', { class: 'row' }, chip(t('history.label.quantity', { count: label.quantity })), label.kind !== 'content' ? chip(t('history.label.kind.' + label.kind), { tone: 'accent' }) : null,
        label.record ? chip(t('history.label.record', { number: label.record })) : null, check ? statusDot(check.passed ? 'good' : 'critical', t(check.passed ? 'history.inspection.passed' : 'history.inspection.failed')) : null),
      check?.grade || check?.note ? kv([[t('history.inspection.grade'), check.grade], [t('history.inspection.note'), check.note]], { skipEmpty: true }) : null,
      values.length ? kv(values.map(([k, v]) => [k, v == null ? h('span', { class: 'muted' }, t('history.label.hidden')) : v === '' ? h('span', { class: 'muted' }, t('history.label.blank')) : v]), { className: 'label-values' })
        : d.values === 'stored' ? h('p', { class: 'muted' }, t('history.label.noValues')) : null,
    ];
  }
  if (!total) return emptyState({ icon: 'print', title: t('history.label.none'), compact: true });
  go(1);
  return h('div', { class: 'stack' },
    total > 1 ? h('div', { class: 'pager' }, prev, position, h('span', { class: 'muted' }, t('history.label.of', { total })), next) : null, image,
    d.values !== 'stored' && d.values !== 'none' ? h('p', { class: 'muted small' }, t('history.values.' + d.values)) : null, facts);
}

const detail = {
  id: 'history.job', parent: 'history.jobs', route: LIST + '/:id', permission: 'history.viewOwn',
  async render(el, ctx) {
    const url = '/history/jobs/' + seg(ctx.params.id);
    let d = await api.get(url, { signal: ctx.signal });
    ctx.title(jobName(d.job));
    const head = h('div');
    const side = h('div', { class: 'aside-cards' });
    const more = h('div');
    const jobLink = (j) => h('a', { href: jobPath(j.id) }, t('history.job.linked', { date: fmt.dateTimeShort(j.createdAt), count: j.labels }));

    function draw() {
      const { job } = d;
      // Solange noch etwas zu tun ist, lässt sich der Auftrag auf seiner eigenen Seite steuern
      const here = !job.reported && !job.archiveId && OPEN_STATES.includes(job.state);
      replace(head, breadcrumb([{ text: t('history.nav.jobs'), href: ctx.listHref(LIST) }, { text: jobName(job) }]),
        pageHeader({ title: jobName(job), icon: 'print', subtitle: h('span', { class: 'row' }, jobState(job), h('span', {}, t('history.job.summary', { count: job.labels, printer: job.printer.name, date: fmt.dateTimeShort(job.createdAt) }))),
          actions: [...actionsFor(job).map(a => ({ label: a.label, icon: a.icon, kind: a.kind, focus: a.id, onClick: () => a.run(job, ctx) })), here && { label: 'history.job.toJob', icon: 'arrowRight', kind: 'ghost', focus: 'job', onClick: () => ctx.navigate(jobHref(job.id)) }].filter(Boolean) }),
        job.error ? notice(job.state === 'failed' ? 'error' : 'warning', errorText(job.error)) : job.state === 'unclear' ? notice('warning', t('history.job.unclearText'), here && [button({ label: 'history.job.toJob', size: 'small', onClick: () => ctx.navigate(jobHref(job.id)) })]) : null,
        job.archiveId ? notice('info', t('history.fromArchive')) : null);
      const extra = Object.entries(job.metadata || {});
      replace(side,
        card({ title: t('history.job.facts'), body: kv([
          [t('history.column.printer'), job.reported ? job.printer.name : printerLink(job.printer)], [t('history.column.template'), job.template ? h('span', { class: 'row' }, job.template.id && can('print.submit') && !job.reported ? h('a', { href: printHref(job.template.id) }, templateName(job.template.name)) : templateName(job.template.name), job.revision ? h('span', { class: 'muted' }, t('printing.revision', { revision: job.revision })) : null) : null],
          [t('history.column.labels'), fmt.integer(job.labels)], job.copies > 1 ? [t('history.column.copies'), fmt.integer(job.copies)] : null, [t('history.column.material'), material(job.material)],
          [t('history.column.person'), personOf(job)], [t('history.column.onBehalfOf'), job.onBehalfOf], [t('history.column.computer'), job.computer],
          [t('history.column.source'), named('printing.source.', job.source)], [t('history.column.origin'), originLink(job.origin)],
          job.inspection ? [t('history.inspection'), t('history.inspection.counts', { passed: job.inspection.passed, failed: job.inspection.failed })] : null,
          d.confirmedBy ? [t('history.job.confirmedBy'), d.confirmedBy.name] : null, d.original ? [t('history.job.reprintOf'), jobLink(d.original)] : null,
        ], { skipEmpty: true }) }),
        extra.length ? card({ title: t('history.column.metadata'), body: kv(extra) }) : null,
        card({ title: t('history.job.steps'), body: h('ol', { class: 'steps' }, d.steps.map(s => h('li', {}, h('span', { class: 'steps-state' }, jobState(s)), h('span', { class: 'muted small' }, fmt.dateTime(s.at)), s.error ? h('span', { class: 'steps-note small' }, errorText(s.error)) : null))) }));
      replace(more,
        d.events.length ? card({ title: t('history.job.events'), body: h('ul', { class: 'feed' }, d.events.map(e => h('li', {}, h('a', { class: 'feed-text', href: '#/verlauf/ereignisse/' + seg(e.id) }, eventText(e)), h('span', { class: 'row small' }, severity(e), e.status === 'closed' ? null : eventStatus(e), h('span', { class: 'muted' }, fmt.dateTimeShort(e.at)))))) }) : null,
        d.reprints.length ? card({ title: t('history.job.reprints'), body: h('ul', { class: 'feed' }, d.reprints.map(j => h('li', {}, jobLink(j), jobState(j)))) }) : null,
        h('details', { class: 'help job-technical' }, h('summary', {}, t('history.job.technical')), kv([
          [t('history.column.id'), job.id, { mono: true, copy: true }], [t('history.job.printerId'), job.printer.id, { mono: true, copy: true }], job.template?.id ? [t('history.job.templateId'), job.template.id, { mono: true, copy: true }] : null,
          [t('history.job.sentAt'), job.sentAt ? fmt.dateTime(job.sentAt) : null], [t('history.column.finishedAt'), job.finishedAt ? fmt.dateTime(job.finishedAt) : null], [t('history.job.receivedAt'), fmt.dateTime(d.receivedAt)],
          job.error ? [t('history.job.errorKey'), job.error.code + ' · ' + job.error.key, { mono: true }] : null, [t('history.filter.reported'), t(job.reported ? 'history.reported.yes' : 'history.reported.no')],
        ], { skipEmpty: true })));
    }
    draw();
    el.append(head, h('div', { class: 'with-aside aside-wide' }, card({ title: t('history.job.labels'), body: labelBrowser(d, ctx) }), side), more);
    const refresh = debounce(async () => {
      try { d = await api.get(url, { signal: ctx.signal, background: true }); keepFocus(el, draw, document.getElementById('main')); } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    }, 300);
    ctx.onDispose(live.on('history', (x) => { if (!x || x.job === d.job.id || x.event) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    ctx.onDispose(() => refresh.cancel());
  },
};

export default [jobs, detail];
