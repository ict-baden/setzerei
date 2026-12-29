// SPDX-License-Identifier: MIT
// Ein Lauf des Abgleichs: Vorschau mit Entscheidungen, Fortschritt, Protokoll.

import { t, h, add, replace, api, seg, ago, announce, breadcrumb, button, chip, confirm, dataList, debounce, dialog, errorNotice, errorText, fmt, isAbort, keepFocus, kv, live, loading, notice, pageHeader, progress, setBusy, stat, statusDot, toast } from '../kit.js';
import { fileHref, folderHref } from '../library.js';
import { automationHref } from './automation-common.js';
import { SYNC, errorNote, mappingEditor, pathText, runState, sourceHref } from './exchange-common.js';
import { compare } from './exchange-sync.js';

const ACTION_TONE = { add: 'good', update: 'accent', gone: 'warning', retire: 'warning', withdrawn: 'critical' };
const STATES = ['pending', 'waiting', 'done', 'kept', 'failed', 'info'];
const STATE_DOT = { pending: 'unknown', waiting: 'warning', done: 'good', kept: 'off', failed: 'critical', info: 'unknown' };
const OPEN = ['planning', 'ready', 'running'];

const HREFS = { file: fileHref, folder: folderHref, automation: automationHref, webApp: (id) => '#/anwendungen/' + seg(id), connection: (id) => '#/daten/verbindungen/' + seg(id) };
const localHref = (i) => (i.localId && HREFS[i.kind] ? HREFS[i.kind](i.localId) : null);
const versions = (i) => (i.action === 'withdrawn' ? i.localNumber : i.remoteNumber ? (i.localNumber && i.localNumber !== i.remoteNumber ? t('exchange.item.versions', { from: i.localNumber, to: i.remoteNumber }) : i.remoteNumber) : null);

/** Alles zu einem Eintrag; die Liste zeigt nur das Wichtigste. */
function showItem(i) {
  dialog({
    title: i.name, icon: i.kind === 'file' ? 'file' : i.kind === 'folder' ? 'folder' : 'layers', size: 'wide', actions: [{ label: 'ui.common.close', value: null }],
    body: h('div', { class: 'stack' },
      i.conflict ? notice('warning', [h('p', {}, t('exchange.conflict.' + i.conflict + '.text')), i.missing.length ? h('p', { class: 'small' }, i.missing.map(m => t('exchange.reference.' + m.kind) + ' „' + m.name + '“').join(', ')) : null].filter(Boolean)) : null,
      i.error ? errorNote(i.error) : null, i.action === 'gone' ? notice('info', t('exchange.item.goneText')) : null,
      kv([
        [t('exchange.item.kind'), t('exchange.kind.' + i.kind)], [t('exchange.item.path'), localHref(i) ? h('a', { href: localHref(i) }, i.path) : i.path], [t('exchange.item.action'), (i.changes.length ? i.changes : [i.action]).map(a => t('exchange.action.' + a)).join(', ')],
        [t('exchange.item.version'), versions(i)], [t('library.field.size'), i.size ? fmt.bytes(i.size) : null], [t(i.action === 'withdrawn' ? 'exchange.item.reason' : 'library.field.comment'), i.comment], [t('exchange.action.withdrawn'), i.withdrawnAt ? [i.withdrawnBy, fmt.dateTime(i.withdrawnAt)].filter(Boolean).join(', ') : null], [t('exchange.item.released'), i.publishedAt ? [i.publisher, fmt.dateTime(i.publishedAt)].filter(Boolean).join(', ') : null],
        [t('exchange.item.decision'), i.decision ? t('exchange.decision.' + i.decision) : null], [t('exchange.item.finished'), i.finishedAt ? fmt.dateTime(i.finishedAt) : null],
      ], { skipEmpty: true })),
  });
}

export default {
  id: 'exchange.run', parent: 'exchange.sync', route: SYNC + '/lauf/:id', permission: 'operations.sync',
  async render(el, ctx) {
    const url = '/sync/runs/' + seg(ctx.params.id);
    let run = await api.get(url, { signal: ctx.signal });
    let counts = {};
    const title = () => t(run.state === 'ready' || run.state === 'planning' ? 'exchange.run.previewOf' : 'exchange.run.of', { name: run.source.name });
    ctx.title(title());
    const head = h('div');
    const summary = h('div', { class: 'stack stack-even' });
    const bar = progress({ value: 0, max: 1, label: title() });
    const listHost = h('div', { class: 'list-after' });
    let list = null;
    const deciding = () => run.state === 'ready';

    async function decide(items, decision) {
      run = await api.put(url + '/decisions', { items: items.map(i => ({ id: i.id, decision })) });
      draw();
      await list.reload();
    }
    /** Auswahl je Zeile, solange die Vorschau wartet. */
    function decisionCell(i) {
      if (!deciding() || !i.choices.length) return i.conflict === 'unmapped' && deciding() ? button({ label: 'exchange.map.assign', size: 'small', onClick: openMaps }) : i.decision ? t('exchange.decision.' + i.decision) : null;
      const select = /** @type {HTMLSelectElement} */ (h('select', { class: ['input', 'input-small'], 'aria-label': t('exchange.item.decide', { name: i.name }) }, h('option', { value: '' }, t('exchange.decision.open')), i.choices.map(c => h('option', { value: c }, t('exchange.decision.' + c)))));
      select.value = i.decision ?? '';
      select.addEventListener('change', () => decide([i], select.value || null).catch((e) => { toast(e); select.value = i.decision ?? ''; }));
      return select;
    }
    function stateCell(i) {
      if (i.state === 'waiting') return statusDot('warning', t('exchange.conflict.' + (i.conflict ?? 'unmapped')));
      if (i.action === 'gone') return null;
      return statusDot(STATE_DOT[i.state], t('exchange.itemState.' + i.state), { title: i.error ? errorText(i.error) : undefined });
    }
    const bulk = (decision) => async (ids, rows) => {
      const fit = rows.filter(r => r.choices.includes(decision));
      if (fit.length) await decide(fit, decision);
      return { results: rows.map(r => (fit.includes(r) ? { id: r.id, ok: true } : { id: r.id, ok: false, error: { key: 'exchange.choiceNotPossible' } })) };
    };
    function openMaps() {
      const d = dialog({ title: t('exchange.tab.maps'), icon: 'chain', size: 'wide', actions: [{ label: 'ui.common.close', value: null }], body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('exchange.map.intro')), mappingEditor(run.source.id, { signal: ctx.signal })) });
      d.closed.then(() => refresh());
    }

    /** Der Lauf endete, bevor der Vergleich etwas ergab. */
    const unread = () => ['failed', 'canceled'].includes(run.state) && !run.total && !run.gone && !run.unchanged;
    /** Woran Spalten, Sammelaktionen und der Text einer leeren Liste hängen. */
    const shapeOf = () => (run.state === 'ready' ? 'ready' + !!run.waiting : run.state === 'planning' ? 'planning' : unread() ? 'unread' : 'log');

    function buildList() {
      list = dataList({
        id: deciding() ? 'syncPreview' : 'syncItems', ctx, path: url + '/items', sort: 'position', label: title(), onOpen: showItem, name: (i) => i.path,
        columns: [
          { key: 'path', label: 'exchange.item.path', primary: true, sort: true, minWidth: 200, wrap: true, render: (i) => (i.withdrawnAt && i.comment ? h('span', { class: 'cell-lines' }, pathText(i.path), h('span', { class: 'muted small' }, t('exchange.item.reason') + ': ' + i.comment)) : pathText(i.path)) },
          { key: 'action', label: 'exchange.item.action', sort: true, width: 200, render: (i) => chip(t('exchange.action.' + i.action), { tone: ACTION_TONE[i.action] }), hideBelow: 480, under: (i) => t('exchange.action.' + i.action) },
          { key: 'state', label: 'security.field.status', sort: true, width: 205, render: stateCell, hideBelow: 650, under: stateCell },
          { key: 'decision', label: 'exchange.item.decision', width: 235, hidden: !deciding(), render: decisionCell, hideBelow: 760, under: (i) => (deciding() && i.conflict ? decisionCell(i) : null) },
          { key: 'version', label: 'exchange.item.version', width: 130, render: versions, hideBelow: 1000 },
          { key: 'kind', label: 'exchange.item.kind', sort: true, width: 140, render: (i) => t('exchange.kind.' + i.kind), hideBelow: 1200 },
          { key: 'publisher', label: 'exchange.item.released', width: 170, hidden: true, render: (i) => i.publisher },
          { key: 'size', label: 'library.field.size', sort: true, width: 100, align: 'end', hidden: true, render: (i) => (i.size ? fmt.bytes(i.size) : null) },
        ],
        filters: [
          { name: 'state', type: 'multi', label: 'security.field.status', pinned: true, options: STATES.map(x => ({ value: x, label: 'exchange.itemState.' + x })) },
          { name: 'action', type: 'multi', label: 'exchange.item.action', options: ['add', 'update', 'move', 'properties', 'retire', 'restore', 'link', 'withdrawn', 'gone'].map(x => ({ value: x, label: 'exchange.action.' + x })) },
          { name: 'kind', type: 'multi', label: 'exchange.item.kind', options: ['folder', 'file', 'connection', 'variable', 'webApp', 'automation'].map(x => ({ value: x, label: 'exchange.kind.' + x })) },
        ],
        rowActions: (i) => [{ label: 'exchange.item.details', icon: 'info', onClick: () => showItem(i) }, localHref(i) ? { label: 'library.action.open', icon: 'arrowRight', onClick: () => ctx.navigate(localHref(i)) } : null],
        bulk: deciding() && counts.waiting ? ['take', 'keep', 'rename', 'retire'].map(d => ({ id: d, label: 'exchange.decision.' + d, icon: { take: 'download', keep: 'block', rename: 'copy', retire: 'pause' }[d], run: bulk(d) })) : [],
        empty: run.state === 'planning' ? { icon: 'swap', title: t('exchange.run.comparing'), text: t('exchange.run.comparingText') }
          : unread() ? { icon: 'block', title: t('exchange.run.unread'), text: t('exchange.run.unreadText') } : { icon: 'check', title: t('exchange.run.nothing'), text: t('exchange.run.nothingText') },
      });
      ctx.onQuery(list.applyQuery);
      replace(listHost, list);
    }

    function drawSummary() {
      const left = Math.max(0, run.total - run.done - run.failed - run.waiting);
      bar.hidden = run.state !== 'running';
      bar.set(run.done + run.failed, Math.max(1, run.total), title());
      const only = (query) => () => { ctx.setQuery(query); list.applyQuery(query); };
      const number = (label, value, query, tone) => {
        const s = stat({ label: t(label), value: fmt.integer(value), tone: value ? tone : undefined, href: value && query ? '#' : undefined });
        if (value && query) s.addEventListener('click', (e) => { e.preventDefault(); only(query)(); });
        return s;
      };
      replace(summary,
        run.error ? errorNote(run.error) : null,
        run.state === 'planning' ? h('div', { class: 'row', role: 'status' }, loading(), h('span', {}, t('exchange.run.comparingText'))) : null,
        run.state === 'outdated' ? notice('info', t('exchange.run.outdatedText'), { label: 'exchange.source.compare', icon: 'refresh', onClick: () => compare(ctx, run.source.id) }) : null,
        run.state === 'ready' ? notice(run.waiting ? 'warning' : 'info', t(run.waiting ? 'exchange.run.decideText' : run.total ? 'exchange.run.readyText' : 'exchange.run.nothingText', { count: run.waiting, total: run.total })) : null,
        run.state === 'partial' ? notice('warning', t('exchange.run.partialText', { failed: run.failed, waiting: run.waiting })) : null,
        run.state === 'canceled' ? notice('info', t('exchange.run.canceledText', { count: left })) : null,
        run.state === 'planning' || unread() ? null : h('div', { class: 'stats' },
          number(deciding() ? 'exchange.run.planned' : 'exchange.run.done', deciding() ? run.total - run.waiting : run.done, { state: deciding() ? 'pending' : 'done' }, deciding() ? undefined : 'good'),
          number('exchange.run.waiting', run.waiting, { state: 'waiting' }, 'warning'), run.failed || !deciding() ? number('exchange.run.failed', run.failed, { state: 'failed' }, 'critical') : null,
          number('exchange.run.gone', run.gone, { action: 'gone' }), number('exchange.run.unchanged', run.unchanged), stat({ label: t(deciding() ? 'exchange.run.bytes' : 'exchange.run.bytesAll'), value: fmt.bytes(run.bytes) })), bar);
    }
    const act = (name) => async (e) => {
      const b = e?.currentTarget;
      if (b) setBusy(b, true);
      try { run = await api.post(url + '/' + name); draw(); } catch (x) { toast(x); } finally { if (b) setBusy(b, false); }
    };
    async function start(e) {
      if (run.waiting && !await confirm({ title: t('exchange.run.start'), text: t('exchange.run.startWaiting', { count: run.waiting }), confirmLabel: 'exchange.run.start' })) return;
      act('start')(e);
    }
    function draw() {
      ctx.title(title());
      keepFocus(head, () => replace(head, breadcrumb([{ text: t('ui.nav.sync'), href: '#' + SYNC }, { text: run.source.name, href: sourceHref(run.source.id) }, { text: fmt.dateTimeShort(run.createdAt) }]),
        pageHeader({ title: title(), icon: 'swap', subtitle: h('span', { class: 'row' }, runState(run), run.occasion === 'schedule' ? t('exchange.run.occasion.schedule') : run.startedBy?.name, ago(run.createdAt)), actions: [
          deciding() && run.total ? { label: 'exchange.run.start', icon: 'check', kind: 'primary', focus: 'start', disabled: run.total === run.waiting, onClick: start } : null,
          ['failed', 'canceled', 'partial'].includes(run.state) ? { label: 'exchange.run.resume', icon: 'play', kind: 'primary', focus: 'resume', onClick: act('resume') } : null,
          ['ready', 'done', 'partial', 'outdated'].includes(run.state) ? { label: 'exchange.run.again', icon: 'refresh', focus: 'again', onClick: () => compare(ctx, run.source.id) } : null,
          ['planning', 'running', 'ready'].includes(run.state) ? { label: run.state === 'ready' ? 'exchange.run.discard' : 'exchange.run.cancel', icon: run.state === 'ready' ? 'close' : 'stop', focus: 'cancel', disabled: run.canceling, onClick: act('cancel') } : null].filter(Boolean) })), document.getElementById('main'));
      drawSummary();
    }

    let shape = '';
    const refresh = debounce(async () => {
      try {
        const before = run.state;
        run = await api.get(url, { signal: ctx.signal, background: true });
        counts = { waiting: run.waiting };
        if (before !== run.state) announce(t('exchange.run.state.' + run.state));
        draw();
        const now = shapeOf();
        if (now !== shape) { shape = now; buildList(); } else list.reload();
      } catch (e) { if (!isAbort(e)) replace(summary, errorNotice(e, refresh)); }
    }, 250);
    ctx.onDispose(live.on('sync', (x) => { if (x.id === run.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    // Fortschritt auch dann, wenn ein Ereignis ausbleibt
    const timer = setInterval(() => { if (OPEN.includes(run.state) && run.state !== 'ready') refresh(); }, 4000);
    ctx.onDispose(() => { clearInterval(timer); refresh.cancel(); });
    counts = { waiting: run.waiting };
    shape = shapeOf();
    add(el, head, summary, listHost);
    draw();
    buildList();
    drawSummary();
  },
};
