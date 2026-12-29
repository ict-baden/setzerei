// SPDX-License-Identifier: MIT
// Kacheln der Übersicht zum Druck: Zahlen des Tages, Etiketten der letzten Tage, letzte Aufträge, Warteschlangen, offene Störungen,
// Rechner, Server. Ordnung: 5 Zahlen, 15 frei für offene Freigaben, 20 bis 60 Listen, 65 Server.

import { t, h, replace, api, can, fmt, live, debounce, hashFor, isoDay, isAbort, parseDay, barChart, stat, emptyState, statusDot, ago, registerTile } from '../kit.js';
import { eventText, jobName, jobState, severity } from './history-common.js';
import { eventPath } from './history-events.js';
import { jobPath } from './history-jobs.js';
import { QUEUE_RIGHTS, queueHref } from './printing-common.js';

/** Dieselbe Abfrage mehrerer Kacheln läuft nur einmal. */
const shared = new WeakMap();
function load(ctx, path, query, background = true) {
  if (!shared.has(ctx)) shared.set(ctx, new Map());
  const cache = shared.get(ctx);
  const key = path + JSON.stringify(query || {});
  const hit = cache.get(key);
  if (hit && Date.now() - hit.at < 1000) return hit.promise;
  const promise = api.get(path, { query, signal: ctx.signal, background });
  cache.set(key, { at: Date.now(), promise });
  promise.catch(() => cache.delete(key));
  return promise;
}

/** Zeichnet eine Kachel und hält sie bei Ereignissen frisch, höchstens alle zwei Sekunden. */
async function keepFresh(ctx, topics, draw) {
  await draw();
  const again = debounce(() => draw().catch(e => { if (!isAbort(e)) console.warn(e); }), 2000);
  for (const topic of topics) ctx.onDispose(live.on(topic, again));
  ctx.onDispose(live.onResync(again));
  ctx.onDispose(() => again.cancel());
}

const head = (label, more) => h('div', { class: 'tile-head' }, h('h2', { class: 'card-title' }, t(label)), more);
const all = (href, label = 'ui.common.showAll') => h('p', { class: 'tile-foot' }, h('a', { href }, t(label)));
const none = (icon, title) => emptyState({ icon, title: t(title), compact: true });
/** Zeilen einer Kachel; was nicht passt, zählt die letzte Zeile. */
const feed = (rows) => h('ul', { class: 'feed' }, rows.map(r => h('li', {}, r)));

registerTile({
  id: 'print.today', order: 5, size: 'wide', permission: 'overview.view',
  render: (el, ctx) => keepFresh(ctx, ['history', 'printers'], async () => {
    const [d, printers, queues] = await Promise.all([load(ctx, '/overview/today'), load(ctx, '/overview/printers'), load(ctx, '/overview/queues')]);
    const waiting = queues.items.reduce((n, q) => n + q.waiting, 0);
    const down = printers.stopped.filter(p => p.reason === 'error' || p.reason === 'offline').length;
    // die Zahlen gelten für alle; wer im Verlauf nur eigene Aufträge sieht, fände dort andere
    const list = can('history.viewAll');
    const everyone = (text) => (!list && can('history.viewOwn') ? t('reports.overview.everyone', { text }) : text);
    const queue = can(QUEUE_RIGHTS);
    replace(el, h('div', { class: 'stats' },
      stat({ label: t('reports.overview.printed'), icon: 'print', value: fmt.integer(d.today.labels), sub: everyone(t('reports.overview.printedSub', { jobs: d.today.jobs, yesterday: d.yesterday.labels })), href: list ? '#/verlauf/auftraege?createdAt=today' : undefined }),
      stat({ label: t('reports.overview.errors'), icon: 'error', value: fmt.integer(d.today.errors), tone: d.today.errors ? 'critical' : undefined, sub: everyone(t('reports.overview.yesterday', { value: d.yesterday.errors })), href: list ? hashFor('/verlauf/auftraege', { createdAt: 'today', state: 'unclear,failed' }) : undefined }),
      d.openEvents != null ? stat({ label: t('reports.overview.open'), icon: 'bell', value: fmt.integer(d.openEvents), tone: d.openEvents ? 'warning' : undefined, sub: t(d.openEvents ? 'reports.overview.openSub' : 'reports.overview.openNone'), href: '#/verlauf/ereignisse?status=open' }) : null,
      printers.available ? stat({ label: t('reports.overview.stopped'), icon: 'printer', value: fmt.integer(down), tone: down ? 'critical' : undefined, sub: t('reports.overview.printersTotal', { count: printers.total }), href: down ? '#/drucker?health=error,offline' : '#/drucker' }) : null,
      stat({ label: t('reports.overview.waiting'), icon: 'clock', value: fmt.integer(waiting), sub: t('reports.overview.waitingSub', { count: queues.items.length }), href: queue ? '#/warteschlangen' : undefined })));
  }),
});

registerTile({
  id: 'print.days', order: 8, size: 'medium', permission: 'overview.view',
  async render(el, ctx) {
    const series = (items) => [{ id: 'labels', label: t('reports.labels'), values: items.map(s => s.numbers.labels), slot: 0 }];
    const names = (items) => items.map(s => fmt.day(parseDay(s.from)));
    let items = [];
    let chart = null;
    await keepFresh(ctx, ['history'], async () => {
      items = (await load(ctx, '/overview/days', { count: 14 })).items;
      if (chart) { chart.update(names(items), series(items)); return; }
      chart = barChart({ label: t('reports.overview.days'), integer: true, height: el.clientWidth > 420 ? 280 : 210, labels: names(items), series: series(items), onPick: can('history.viewAll') ? (i) => ctx.navigate(hashFor('/verlauf/auftraege', { createdAt: items[i].from + '..' + items[i].to })) : undefined });
      replace(el, head('reports.overview.days'), chart, can('reports.view') ? all('#/auswertung', 'reports.overview.toReports') : null);
    });
  },
});

registerTile({
  id: 'print.recent', order: 9, size: 'medium', permission: 'history.viewOwn',
  render: (el, ctx) => keepFresh(ctx, ['history'], async () => {
    const { items } = await load(ctx, '/history/jobs', { limit: 6, sort: '-createdAt' });
    replace(el, head('reports.overview.recent'), items.length ? feed(items.map(j => [h('span', { class: 'feed-text' }, h('a', { href: jobPath(j.id) }, jobName(j)), h('span', { class: 'cell-under' }, j.printer.name, ' · ', t('reports.overview.labelCount', { count: j.labels }), ' · ', fmt.dateTimeShort(j.createdAt))), jobState(j)])) : none('print', 'history.job.empty'),
      items.length ? all('#/verlauf/auftraege') : null);
  }),
});

registerTile({
  id: 'print.queues', order: 25, size: 'medium', permission: 'overview.view',
  render: (el, ctx) => keepFresh(ctx, ['history'], async () => {
    const { items } = await load(ctx, '/overview/queues');
    const shown = items.slice(0, 6);
    replace(el, head('reports.overview.queues'), shown.length ? feed(shown.map(q => [h('span', { class: 'feed-text' }, can(QUEUE_RIGHTS) ? h('a', { href: queueHref(q.printer.id) }, q.printer.name) : h('strong', {}, q.printer.name), q.oldest ? h('span', { class: 'cell-under' }, t('reports.overview.oldest'), ' ', ago(q.oldest)) : null),
      h('span', { class: 'row small' }, q.sending ? statusDot('busy', t('reports.overview.sending', { count: q.sending })) : null, q.waiting - q.held > 0 ? h('span', {}, t('reports.overview.waitingCount', { count: q.waiting - q.held })) : null, q.held ? statusDot('warning', t('reports.overview.held', { count: q.held })) : null)]))
      : none('success', 'reports.overview.noQueues'), items.length > shown.length ? h('p', { class: 'tile-foot muted' }, t('reports.overview.more', { count: items.length - shown.length })) : null);
  }),
});

registerTile({
  id: 'print.open', order: 30, size: 'medium', permission: 'history.viewAlerts',
  render: (el, ctx) => keepFresh(ctx, ['history'], async () => {
    const { items } = await load(ctx, '/history/events', { limit: 6, sort: '-at', 'filter.status': 'open' });
    replace(el, head('reports.overview.open'), items.length ? feed(items.map(e => [h('span', { class: 'feed-text' }, h('a', { href: eventPath(e.id) }, eventText(e))), h('span', { class: 'row small' }, severity(e), h('span', { class: 'muted' }, ago(e.at)))])) : none('success', 'reports.overview.openNone'),
      items.length ? all('#/verlauf/ereignisse?status=open') : null);
  }),
});

registerTile({
  id: 'print.computers', order: 60, size: 'medium', permission: 'overview.view',
  render: (el, ctx) => keepFresh(ctx, ['history'], async () => {
    const { items } = await load(ctx, '/overview/computers');
    const max = Math.max(1, ...items.map(c => c.labels));
    replace(el, head('reports.overview.computers'), items.length ? h('ul', { class: 'feed' }, [...items].sort((a, b) => b.labels - a.labels || b.jobs - a.jobs).slice(0, 6).map(c => h('li', { class: 'activity-row' },
      h('span', { class: 'feed-text' }, c.computer || t('reports.overview.noComputer')), h('span', { class: 'share-track', 'aria-hidden': 'true' }, h('span', { class: 'share-bar', style: { width: (100 * c.labels / max).toFixed(1) + '%' } })),
      h('span', { class: 'small' }, t('reports.overview.labelCount', { count: c.labels }), c.errors ? h('span', { class: 'field-error' }, ' · ', t('reports.overview.errorCount', { count: c.errors })) : null))))
      : none('monitor', 'reports.overview.noComputers'), can('reports.view') && items.length ? all(hashFor('/auswertung', { by: 'computer', period: isoDay(new Date(Date.now() - 864e5)) + '..' + isoDay(new Date()) }), 'reports.overview.toReports') : null);
  }),
});

/** Letzte Sicherung; ohne eine, wo man sie einrichtet. Eine PostgreSQL-Datenbank sichert Setzerei nicht selbst. */
function backup(s) {
  if (s.database.kind === 'postgresql') return h('span', { title: t('operations.backup.postgres') }, t('operations.system.backupOutside'));
  if (s.lastBackupAt) return ago(s.lastBackupAt);
  return can('operations.backup') ? h('a', { href: '#/verwaltung/speicher' }, t('operations.system.noBackup')) : t('operations.system.noBackup');
}

registerTile({
  id: 'server.info', order: 65, size: 'medium', permission: 'operations.system',
  async render(el, ctx) {
    const s = await load(ctx, '/system');
    const db = { sqlite: 'SQLite', postgresql: 'PostgreSQL' }[s.database.kind] || s.database.kind;
    const row = (label, value) => h('li', {}, h('span', { class: 'muted' }, t(label)), h('span', {}, value));
    replace(el, head('reports.overview.server'), h('ul', { class: 'feed' }, row('operations.system.name', s.node), row('operations.system.time', fmt.dateTime(s.now)), row('operations.system.version', s.version), row('operations.system.database', s.database.sizeBytes == null ? db : db + ' · ' + fmt.bytes(s.database.sizeBytes)),
      s.dataFolderFreeBytes != null ? row('operations.system.free', s.dataFolderFreeBytes < 1e9 ? statusDot('warning', fmt.bytes(s.dataFolderFreeBytes)) : fmt.bytes(s.dataFolderFreeBytes)) : null, row('operations.system.running', ago(s.startedAt)),
      s.computers.total ? row('computers.nav', h('a', { href: '#/computer' }, t('computers.connectedOf', { count: s.computers.connected, total: s.computers.total }))) : null,
      row('operations.system.lastArchive', s.lastArchiveAt ? ago(s.lastArchiveAt) : t('operations.system.never')), row('operations.system.lastBackup', backup(s))), all('#/verwaltung/system', 'reports.overview.details'));
  },
});
