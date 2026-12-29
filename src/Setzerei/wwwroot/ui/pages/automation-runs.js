// SPDX-License-Identifier: MIT
// Ausführungen: Liste aller Automatiken oder einer einzelnen, eine Ausführung mit Eingabe, Werten, Druckaufträgen und Rückmeldungen.

import {
  t, h, replace, api, seg, can, fmt, live, debounce, dataList, pageHeader, breadcrumb, card, kv, notice, statusDot, confirm, toast, table, ago, copyButton, isAbort, keepFocus, emptyState,
} from '../kit.js';
import { LIST, RUNS, RUN_STATES, automationHref, duration, errorLines, errorSummary, runHref, runState, trialChip } from './automation-common.js';
import { jobHistoryHref, printerLink, templateName } from './printing-common.js';

const canSteer = () => can('automation.control');

/** Wie viel gedruckt ist: „3 von 5 Etiketten“, solange noch etwas fehlt. */
const labelText = (r) => (r.trial ? t('automation.run.wouldPrint', { count: r.labels }) : r.printed < r.labels && r.labels ? t('automation.run.printedOf', { printed: fmt.integer(r.printed), count: r.labels }) : r.labels ? t('automation.run.labels', { count: r.labels }) : '–');
const inputName = (r) => r.inputName || t('automation.run.number', { number: r.number });

async function repeatRun(run, ctx) {
  const text = run.trial || ['failed', 'empty', 'canceled'].includes(run.state) && !run.printed ? 'automation.run.repeatText' : 'automation.run.repeatAgain';
  if (!await confirm({ title: t('automation.run.repeat'), text: t(text, { name: inputName(run) }), confirmLabel: 'automation.run.repeat' })) return;
  try {
    const next = await api.post('/automation-runs/' + seg(run.id) + '/repeat');
    toast(t('automation.run.repeated'), 'success');
    ctx.navigate(runHref(next.id));
  } catch (e) { toast(e); }
}

/** Namen gewählter Automatiken für den Filter. */
const names = new Map();

/**
 * Liste der Ausführungen.
 * @param {object} ctx
 * @param {{automation?: object, path?: string}} [o] automation: nur ihre Ausführungen
 */
export function runList(ctx, o = {}) {
  const own = !!o.automation;
  // Neben anderen Reitern schreibt die Liste ihre Filter nicht in die Adresse.
  const list = dataList({
    id: own ? 'automationRunsOne' : 'automationRuns', ctx: own ? Object.create(ctx, { query: { value: {} }, setQuery: { value: () => {} } }) : ctx, path: '/automation-runs', live: 'automation', sort: '-receivedAt',
    fixedQuery: own ? { 'filter.automation': o.automation.id } : undefined, href: (r) => runHref(r.id), label: t('automation.nav.runs'),
    columns: [
      { key: 'receivedAt', label: 'automation.run.received', primary: true, sort: true, sortDesc: true, width: 175, format: 'dateTimeSeconds' },
      { key: 'number', label: 'automation.run.numberShort', width: 80, align: 'end', hideBelow: 620, render: (r) => fmt.integer(r.number), under: (r) => t('automation.run.number', { number: r.number }) },
      own ? null : { key: 'automation', label: 'automation.one', width: 220, hideBelow: 700, render: (r) => r.automation.name, under: (r) => r.automation.name },
      { key: 'state', label: 'automation.field.state', width: 190, hideBelow: 480, render: (r) => h('span', { class: 'row' }, runState(r), r.trial ? trialChip(r) : null), under: runState },
      { key: 'input', label: 'automation.run.input', minWidth: 160, hideBelow: 700, render: inputName, under: inputName },
      { key: 'labels', label: 'printing.field.labels', width: 170, hideBelow: 560, render: labelText },
      { key: 'error', label: 'automation.run.error', minWidth: 200, hideBelow: 1000, render: (r) => (r.error ? h('span', { class: 'text-critical' }, errorSummary(r.error)) : '') },
      { key: 'sender', label: 'automation.run.sender', width: 170, hidden: true },
      { key: 'finishedAt', label: 'automation.run.finished', width: 175, hidden: true, format: 'dateTimeSeconds' },
    ].filter(Boolean),
    filters: [
      { name: 'state', type: 'multi', label: 'automation.field.state', pinned: true, options: RUN_STATES.map(value => ({ value, label: 'automation.run.state.' + value })) },
      { name: 'receivedAt', type: 'period', label: 'automation.run.received', pinned: true },
      own ? null : { name: 'automation', type: 'pick', label: 'automation.one', load: async (q, _, signal) => (await api.get('/automations', { query: { q, limit: 50, sort: 'name' }, signal, background: true })).items.map(a => { names.set(a.id, a.name); return { value: a.id, label: a.name }; }), text: (value, label) => label || names.get(value) || t('automation.one') },
      { name: 'input', type: 'text', label: 'automation.run.input' }, { name: 'sender', type: 'text', label: 'automation.run.sender' },
      { name: 'trial', type: 'select', label: 'automation.trial', options: [{ value: 'true', label: 'ui.common.yes' }, { value: 'false', label: 'ui.common.no' }] },
    ].filter(Boolean),
    views: [{ id: 'failed', label: 'automation.view.failed', query: { state: 'failed,unclear' } }, { id: 'today', label: 'history.view.today', query: { receivedAt: 'today' } }],
    empty: { icon: 'history', title: t('automation.run.none'), text: t(own ? 'automation.run.noneYet' : 'automation.run.noneText') },
    rowActions: (r) => (canSteer() && !['queued', 'running', 'printing'].includes(r.state) ? [{ label: 'automation.run.repeat', icon: 'refresh', onClick: () => repeatRun(r, ctx) }] : []),
    bulk: [
      { id: 'repeat', label: 'automation.run.repeat', icon: 'refresh', permission: 'automation.control', run: (ids) => api.post('/automation-runs/bulk', { action: 'repeat', ids }), confirm: (rows) => ({ title: t('automation.run.repeat'), text: t('automation.run.repeatMany', { count: rows.length }), confirmLabel: 'automation.run.repeat' }) },
      { id: 'cancel', label: 'automation.run.cancel', icon: 'stop', permission: 'automation.control', run: (ids) => api.post('/automation-runs/bulk', { action: 'cancel', ids }) },
    ],
  });
  return list;
}

/** Zustand eines Druckauftrags in einer Ausführung; eigene Zustände, bevor es ihn gibt. */
function runJobState(j) {
  if (['planned', 'submitting', 'skipped', 'checked'].includes(j.state)) return statusDot({ planned: 'unknown', submitting: 'busy', skipped: 'off', checked: 'good' }[j.state], t('automation.job.state.' + j.state));
  const tone = { queued: 'unknown', held: 'off', waiting: 'warning', sending: 'busy', sent: 'good', printed: 'good', unclear: 'critical', failed: 'critical', canceled: 'off' }[j.state] || 'unknown';
  return statusDot(tone, t('printing.state.' + j.state));
}

const list = {
  id: 'automation.runs', route: RUNS, nav: { section: 'automation', label: 'automation.nav.runs', icon: 'history', order: 20, permission: 'automation.view' },
  render(el, ctx) {
    const rows = runList(ctx);
    ctx.onQuery(rows.applyQuery);
    el.append(pageHeader({ title: t('automation.nav.runs'), subtitle: t('automation.run.intro') }), rows);
  },
};

const detail = {
  id: 'automation.run', parent: 'automation.runs', route: RUNS + '/:id', permission: 'automation.view',
  async render(el, ctx) {
    const url = '/automation-runs/' + seg(ctx.params.id);
    let run = await api.get(url, { signal: ctx.signal });
    const head = h('div');
    const body = h('div', { class: 'stack' });
    ctx.title(t('automation.run.number', { number: run.number }));

    function draw() {
      const r = run;
      const title = t('automation.run.title', { number: fmt.integer(r.number), name: r.automation.name });
      replace(head, breadcrumb([{ text: t('automation.nav.list'), href: ctx.listHref(LIST) }, { text: r.automation.name, href: automationHref(r.automation.id) }, { text: t('automation.run.number', { number: r.number }) }]),
        pageHeader({ title, icon: 'automation', subtitle: h('span', { class: 'row' }, runState(r), trialChip(r), h('span', { class: 'muted' }, inputName(r))), actions: [
          r.canCancel && canSteer() ? { label: 'automation.run.cancel', icon: 'stop', focus: 'cancel', onClick: cancel } : null,
          r.canRepeat && canSteer() ? { label: 'automation.run.repeat', icon: 'refresh', kind: 'primary', focus: 'repeat', onClick: () => repeatRun(r, ctx) } : null,
        ].filter(Boolean) }));
      const input = [
        [t('automation.run.input'), r.inputName], [t('automation.run.sender'), r.sender], [t('automation.run.subject'), r.subject], [t('automation.run.size'), r.inputSize ? fmt.bytes(r.inputSize) : null],
        [t('automation.run.received'), fmt.dateTime(r.receivedAt)], [t('automation.run.duration'), duration(r.startedAt, r.finishedAt)],
        [t('automation.run.records'), r.records ? t('automation.run.recordsText', { count: r.records, skipped: r.skipped }) : null], [t('printing.field.labels'), labelText(r)],
        [t('automation.run.attempts'), r.attempts > 1 ? fmt.integer(r.attempts) : null], [t('automation.runAs'), r.runAs?.name],
        [t('automation.run.version'), r.definition ? t('automation.version.number', { number: r.definition }) : null],
        [t('automation.run.requestedBy'), r.requestedBy?.name], [t('automation.run.repeatOf'), r.repeatOf ? h('a', { href: runHref(r.repeatOf) }, t('automation.run.show')) : null],
      ];
      replace(body,
        r.error ? notice(r.state === 'queued' ? 'warning' : 'error', h('div', {}, errorLines(r.error), r.nextAttemptAt ? h('p', { class: 'small' }, t('automation.run.nextAttempt', { at: fmt.time(r.nextAttemptAt) })) : null,
          r.error.error.args?.job ? h('p', { class: 'small' }, h('a', { href: jobHistoryHref(r.error.error.args.job) }, t('automation.run.failedJob'))) : null)) : null,
        r.state === 'duplicate' ? notice('info', t('automation.run.duplicateText'), r.originalId ? { label: 'automation.run.original', onClick: () => ctx.navigate(runHref(r.originalId)) } : undefined) : null,
        r.state === 'unclear' ? notice('warning', t('automation.run.unclearText')) : null,
        r.trial ? notice('info', t('automation.run.trialText')) : null,
        h('div', { class: 'with-aside aside-wide' }, h('div', { class: 'stack' }, jobs(r), text(r)), h('div', { class: 'aside-cards' }, card({ title: t('automation.run.facts'), body: kv(input, { skipEmpty: true }) }), replies(r))));
    }

    function jobs(r) {
      if (!r.jobList.length) return card({ title: t('automation.run.jobs'), body: emptyState({ icon: 'print', compact: true, title: t(r.state === 'queued' || r.state === 'running' ? 'automation.run.jobsSoon' : 'automation.run.noJobs') }) });
      return card({ title: t('automation.run.jobsCount', { count: r.jobs }), body: h('div', { class: 'stack' }, r.jobList.map((j) => {
        const names = j.values?.length ? Object.keys(j.values[0]) : [];
        return h('div', { class: 'part' }, h('div', { class: 'part-head' }, h('h3', {}, templateName(j.template.name)), runJobState(j), h('span', { class: 'muted small' }, t('automation.run.labels', { count: j.labels }))),
          kv([[t('printing.field.printer'), j.printer ? printerLink(j.printer) : null], [t('automation.run.record'), j.firstRecord ? fmt.integer(j.firstRecord) : null], [t('automation.run.job'), j.jobId ? h('a', { href: jobHistoryHref(j.jobId) }, t('automation.run.show')) : null]], { skipEmpty: true }),
          j.error ? notice('error', errorLines(j.error)) : null,
          names.length ? h('details', { class: 'more-fields', open: r.jobList.length === 1 }, h('summary', {}, t('automation.run.values')), j.values.length === 1 ? kv(Object.entries(j.values[0]), { className: 'kv-values' })
            : [table({ label: t('automation.run.values'), filter: false, maxHeight: '320px', className: 'tbl-data', virtual: false, rows: j.values.map((v, id) => ({ id, v })), columns: names.map((name, i) => ({ key: 'c' + i, text: name, width: 150, sortable: false, value: (x) => x.v[name], render: (x) => x.v[name] })) }), j.labels > j.values.length ? h('p', { class: 'muted small' }, t('automation.run.firstValues', { count: j.values.length })) : null]) : null);
      }), r.jobs > r.jobList.length ? h('p', { class: 'muted small' }, t('automation.run.moreJobs', { count: r.jobs - r.jobList.length })) : null) });
    }

    function text(r) {
      if (!r.inputAvailable) return r.inputSize && can('automation.manage') ? card({ title: t('automation.run.inputText'), body: h('p', { class: 'muted' }, t('automation.run.inputGone')) }) : null;
      return card({ title: t('automation.run.inputText'), actions: [
        can('automation.manage') ? { label: 'automation.run.asSample', icon: 'edit', onClick: () => ctx.navigate(automationHref(r.automation.id) + '?beispiel=' + seg(r.id)) } : null,
        { label: 'automation.run.download', icon: 'download', onClick: () => api.download(url + '/input', r.inputName || 'input').catch(e => toast(e)) },
        r.inputText ? copyButton(r.inputText) : null].filter(Boolean),
      body: r.inputText ? h('pre', { class: 'code-block', tabindex: '0' }, r.inputText) : h('p', { class: 'muted' }, t('automation.run.binary')) });
    }

    const replies = (r) => (r.replies.length ? card({ title: t('automation.section.reply'), body: h('ul', { class: 'feed' }, r.replies.map(x => h('li', {}, h('span', { class: 'feed-text' }, t('automation.replyKind.' + x.kind), x.error ? h('span', { class: 'cell-under text-critical' }, errorSummary(x.error)) : null, x.finishedAt ? h('span', { class: 'cell-under' }, ago(x.finishedAt)) : null), statusDot({ pending: 'busy', done: 'good', failed: 'critical' }[x.state] || 'unknown', t('automation.replyState.' + x.state))))) }) : null);

    async function cancel() {
      if (!await confirm({ title: t('automation.run.cancel'), text: t('automation.run.cancelText'), confirmLabel: 'automation.run.cancel', danger: true })) return;
      try { await api.post(url + '/cancel'); toast(t('automation.run.canceled'), 'success'); await reload(); } catch (e) { toast(e); }
    }
    async function reload() { run = await api.get(url, { signal: ctx.signal, background: true }); keepFocus(el, draw, document.getElementById('main')); }
    const again = debounce(() => reload().catch(e => { if (!isAbort(e)) console.warn(e); }), 400);
    ctx.onDispose(live.on('automation', (e) => { if (!e?.run || e.run === run.id) again(); }));
    ctx.onDispose(live.on('jobs', () => { if (['printing', 'unclear'].includes(run.state)) again(); }));
    ctx.onDispose(live.onResync(again));
    ctx.onDispose(() => again.cancel());
    el.append(head, body);
    draw();
  },
};

export default [list, detail];
