// SPDX-License-Identifier: MIT
// Warteschlangen: alle Drucker mit wartenden Aufträgen und Zustand; je Drucker die Aufträge in ihrer Reihenfolge. Beides läuft mit.

import { t, h, replace, ago, api, seg, fmt, live, breadcrumb, button, confirm, dataList, debounce, errorNotice, isAbort, keepFocus, notice, pageHeader, registerPrinterPanel, stat, table, toast } from '../kit.js';
import { controlText, holdDialog, printerPath, redirectText } from './printers-common.js';
import { OPEN_STATES, QUEUE_RIGHTS, jobActions, jobHref, jobName, printerState, queueHref, redirectedText } from './printing-common.js';
import { jobBulk, jobColumns } from './printing-jobs.js';

const load = async (signal) => (await api.get('/print/queues', { signal, background: true })).items;

async function hold(q, held, done) {
  const path = '/print/queues/' + seg(q.printer.id);
  try {
    if (!held) await api.post(path + '/continue');
    else if (!await holdDialog(q.printer, (values) => api.post(path + '/hold', values))) return;
    toast(t(held ? 'printing.queueHeld' : 'printing.queueContinued', { printer: q.printer.name }), 'success');
  } catch (e) { toast(e); }
  done();
}

async function clear(q, done) {
  if (!await confirm({ title: t('printing.clearTitle'), text: t('printing.clearText', { printer: q.printer.name, count: q.waiting + q.heldJobs }), confirmLabel: 'printing.queueClear', danger: true })) return;
  try { toast(t('printing.queueCleared', { count: (await api.post('/print/queues/' + seg(q.printer.id) + '/clear')).canceled }), 'success'); } catch (e) { toast(e); }
  done();
}

/** Wer die Warteschlange wann und warum angehalten hat. */
const holdText = (q) => controlText({ by: q.controlledBy, at: q.controlledAt, comment: q.controlReason });

/** Was der Benutzer mit einer Warteschlange tun darf. */
const queueActions = (q, done) => [
  q.canControl && (q.held ? { id: 'continue', label: 'printing.queueContinue', icon: 'play', onClick: () => hold(q, false, done) } : { id: 'hold', label: 'printing.queueHold', icon: 'pause', onClick: () => hold(q, true, done) }),
  q.canJobs && q.waiting + q.heldJobs > 0 && { id: 'clear', label: 'printing.queueClear', icon: 'stop', danger: true, onClick: () => clear(q, done) },
].filter(Boolean);

/** Lädt neu, wenn sich Aufträge oder Drucker ändern. */
function follow(ctx, fn) {
  const soon = debounce(fn, 250);
  for (const off of [live.on('jobs', soon), live.on('printers', soon), live.onResync(soon), () => soon.cancel()]) ctx.onDispose(off);
}

const waitingText = (q) => (q.failing ? t('printing.waitingFailing', { count: q.waiting, failing: q.failing }) : fmt.integer(q.waiting));

/** Auswahl des Computers oder Standorts über der Liste; unsichtbar, solange alle Drucker am Server hängen. */
function whereFilter(ctx, changed) {
  const select = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', id: 'queue-where', onchange: () => { ctx.setQuery({ ...ctx.query, wo: select.value || null }); changed(); } }));
  const root = /** @type {any} */ (h('div', { class: 'field queue-where' }, h('label', { class: 'field-label', for: 'queue-where' }, t('printing.queue.where')), select));
  const refs = (list) => [...new Map(list.filter(Boolean).map(x => [x.id, x])).values()].sort((a, b) => a.name.localeCompare(b.name));
  root.draw = (queues) => {
    const [computers, sites] = [refs(queues.map(q => q.computer)), refs(queues.map(q => q.site))];
    root.hidden = !computers.length;
    const options = (kind, list) => list.map(x => h('option', { value: kind + ':' + x.id }, x.name));
    replace(select, h('option', { value: '' }, t('printing.queue.everywhere')), h('option', { value: 'server' }, t('printers.via.serverShort')), sites.length ? h('optgroup', { label: t('computers.sites') }, options('site', sites)) : null, h('optgroup', { label: t('computers.nav') }, options('computer', computers)));
    select.value = ctx.query.wo || '';
    if (select.selectedIndex < 0) select.value = '';
  };
  root.apply = (queues) => {
    const [kind, id] = (ctx.query.wo || '').split(':');
    const found = kind === 'server' ? queues.filter(q => !q.viaComputer) : kind === 'site' ? queues.filter(q => q.site?.id === id) : kind === 'computer' ? queues.filter(q => q.computer?.id === id) : queues;
    return found.length || kind === 'server' ? found : queues;
  };
  return root;
}

const overview = {
  id: 'printing.queues', route: '/warteschlangen', nav: { section: 'printers', label: 'printing.nav.queues', icon: 'list', order: 15, permission: QUEUE_RIGHTS },
  async render(el, ctx) {
    let queues = await load(ctx.signal);
    const numbers = h('div', { class: 'stats' });
    const where = whereFilter(ctx, () => { list.update(where.apply(queues)); draw(); });
    const list = table({
      rows: where.apply(queues), key: (q) => q.printer.id, label: t('printing.nav.queues'), sort: { key: 'printer' }, onRowClick: (q) => ctx.navigate(queueHref(q.printer.id)),
      empty: { icon: 'printer', title: t('printing.noQueues'), text: t('printing.noQueuesText') },
      columns: [
        { key: 'printer', label: 'printing.field.printer', minWidth: 150, value: (q) => q.printer.name, render: (q) => h('a', { href: queueHref(q.printer.id), class: 'row-link' }, q.printer.name) },
        { key: 'state', label: 'printing.field.state', minWidth: 190, value: (q) => (q.held ? 'held' : q.status?.health || 'unknown'), render: (q) => [printerState(q), q.held && q.controlReason ? h('span', { class: 'cell-under' }, t('printers.controlReason', { reason: q.controlReason })) : null], hideBelow: 460, under: printerState, wrap: true },
        { key: 'waiting', label: 'printing.queue.waiting', width: 130, align: 'end', value: (q) => q.waiting, render: waitingText, hideBelow: 540, under: (q) => (q.waiting ? t('printing.waitingBefore', { count: q.waiting }) : null) },
        { key: 'heldJobs', label: 'printing.queue.held', width: 110, align: 'end', format: 'integer', hideBelow: 800 },
        { key: 'unclear', label: 'printing.queue.unclear', width: 100, align: 'end', value: (q) => q.unclear, render: (q) => (q.unclear ? h('strong', { class: 'text-critical' }, fmt.integer(q.unclear)) : '0'), hideBelow: 700 },
        { key: 'oldestAt', label: 'printing.queue.oldest', width: 140, render: (q) => ago(q.oldestAt), hideBelow: 900 },
        { key: 'computer', label: 'computers.field.computer', width: 150, value: (q) => q.computer?.name || '', render: (q) => q.computer?.name || (q.viaComputer ? null : h('span', { class: 'muted' }, t('printers.via.serverShort'))), hideBelow: 1000 },
        { key: 'redirect', label: 'printing.queue.redirect', width: 170, value: (q) => (q.redirected ? q.redirectTo?.name || t('printing.queue.elsewhere') : ''), hideBelow: 1100, under: (q) => (q.redirected ? redirectText(q) : null) },
      ].filter(c => (c.key !== 'redirect' || queues.some(q => q.redirected)) && (c.key !== 'computer' || queues.some(q => q.viaComputer))),
      rowActions: (q) => queueActions(q, reload),
    });
    function draw() {
      const shown = where.apply(queues);
      const sum = (f) => shown.reduce((n, q) => n + f(q), 0);
      const broken = shown.filter(q => ['error', 'offline'].includes(q.status?.health)).length;
      numbers.hidden = !queues.length;
      keepFocus(numbers, () => replace(numbers,
        stat({ label: t('printing.stat.open'), value: fmt.integer(sum(q => q.waiting + (q.sending ? 1 : 0))), icon: 'clock', sub: t('printing.stat.openSub') }),
        stat({ label: t('printing.stat.held'), value: fmt.integer(sum(q => q.heldJobs)), icon: 'pause', sub: t('printing.stat.heldSub') }),
        stat({ label: t('printing.stat.unclear'), value: fmt.integer(sum(q => q.unclear)), icon: 'alert', tone: sum(q => q.unclear) ? 'critical' : undefined, href: '#/auftraege?state=unclear', sub: t(sum(q => q.unclear) ? 'printing.stat.unclearSub' : 'printing.stat.unclearNone') }),
        stat({ label: t('printing.stat.broken'), value: fmt.integer(broken), icon: 'printer', tone: broken ? 'warning' : undefined, sub: t('printing.stat.brokenSub', { count: shown.length }) })));
    }
    async function reload() { try { queues = await load(ctx.signal); where.draw(queues); list.update(where.apply(queues)); draw(); } catch (e) { if (!isAbort(e)) toast(e); } }
    where.draw(queues);
    draw();
    follow(ctx, reload);
    ctx.onQuery(() => { where.draw(queues); list.update(where.apply(queues)); draw(); });
    el.append(pageHeader({ title: t('printing.nav.queues'), subtitle: t('printing.queuesIntro') }), where, numbers, list);
  },
};

/** Aufträge einer Warteschlange in ihrer Reihenfolge, mit allem, was sich an ihnen tun lässt. printer: { id, name } */
function queueJobs(ctx, printer) {
  const order = (item, move) => async () => {
    try { await api.post('/print/jobs/' + seg(item.job.id) + '/order', { move }); jobs.reload(); } catch (e) { toast(e); }
  };
  const jobs = dataList({
    id: 'printing.queue', ctx, path: '/print/jobs', fixedQuery: { 'filter.printerId': printer.id, 'filter.state': OPEN_STATES.join(',') }, live: 'jobs', sort: 'order', search: 'printing.searchJobs', label: t('printing.queueOf', { printer: printer.name }),
    key: (x) => x.job.id, name: (x) => jobName(x.job), href: (x) => jobHref(x.job.id), columns: jobColumns({ printer: false, sort: false }), bulk: jobBulk(),
    rowActions: (x) => [
      ...(x.actions.includes('order') ? [['first', 'chevronUp'], ['up', 'chevronUp'], ['down', 'chevronDown'], ['last', 'chevronDown']].map(([move, icon]) => ({ id: move, label: 'printing.order.' + move, icon, onClick: order(x, move) })) : []),
      ...jobActions(x, { done: () => jobs.reload(), open: (job) => ctx.navigate(jobHref(job)) }),
    ],
    empty: { icon: 'check', title: t('printing.queueEmpty'), text: t('printing.queueEmptyText') },
  });
  return jobs;
}

// Dieselbe Liste als Reiter auf der Seite des Druckers. Filter und Suche stehen dort nicht in der Adresse, sie gehört den Reitern.
registerPrinterPanel({
  id: 'queue', order: 20, label: 'printing.queue', icon: 'list', permission: QUEUE_RIGHTS, visible: (printer) => printer.connection !== 'group',
  render: (el, ctx, printer) => { el.append(queueJobs(Object.create(ctx, { query: { value: {} }, setQuery: { value: () => {} } }), printer)); },
});

const one = {
  id: 'printing.queue', parent: 'printing.queues', route: '/warteschlangen/:id', permission: QUEUE_RIGHTS,
  async render(el, ctx) {
    const { id } = ctx.params;
    const find = async () => (await load(ctx.signal)).find(q => q.printer.id === id);
    let q = await find();
    if (!q) { ctx.missing(); return; }
    ctx.title(q.printer.name);
    const head = h('div');
    const reload = async () => { try { const now = await find(); if (now) { q = now; draw(); } } catch (e) { if (!isAbort(e)) replace(head, errorNotice(e, reload)); } };
    const jobs = queueJobs(ctx, q.printer);
    function draw() {
      const actions = queueActions(q, reload);
      const facts = [q.language.toUpperCase(), t('printers.dpi', { dpi: q.dpi }), t('printers.connection.' + q.connection)].join(' · ');
      keepFocus(head, () => replace(head, breadcrumb([{ href: ctx.listHref('/warteschlangen'), text: t('printing.nav.queues') }, { text: q.printer.name }]),
        pageHeader({ title: q.printer.name, icon: 'list', subtitle: h('span', { class: 'row' }, printerState(q), h('span', { class: 'muted' }, facts)), actions: [...actions.map(a => button({ label: a.label, icon: a.icon, onClick: a.onClick, focus: 'queue:' + a.id, kind: a.danger ? 'danger' : a.id === 'continue' ? 'primary' : undefined })),
          { label: 'printing.toPrinter', icon: 'printer', kind: 'ghost', focus: 'queue:printer', onClick: () => ctx.navigate(printerPath(id)) }] }),
        q.held ? notice('warning', [h('p', {}, t('printing.heldText')), holdText(q) ? h('p', { class: 'small' }, holdText(q)) : null].filter(Boolean)) : null,
        q.redirected ? notice('info', redirectedText(q)) : null,
        q.failing && !q.held ? notice('warning', t('printing.failingText', { count: q.failing })) : null));
    }
    ctx.onQuery(jobs.applyQuery);
    draw();
    follow(ctx, reload);
    el.append(head, jobs);
  },
};

export default [overview, one];
