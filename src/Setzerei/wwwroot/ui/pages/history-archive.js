// SPDX-License-Identifier: MIT
// Archiv: ausgelagerter Verlauf in Dateien – prüfen, zurückholen, herunterladen, löschen. Dazu die Wirkung der Fristen in den Einstellungen.

import { t, h, replace, api, seg, can, fmt, dataList, pageHeader, confirm, confirmDangerous, download, toast, statusDot, card, table, debounce, loading, isAbort, errorNotice, registerSettings } from '../kit.js';
import { errorName } from './history-common.js';
import { reprintRetentionLink } from './operations-settings.js';

const STATUS_TONE = { running: 'busy', done: 'good', failed: 'critical' };
const LOAD_TONE = { loading: 'busy', loaded: 'good', removing: 'busy' };
const status = (a) => (a.status === 'done' && !a.available ? statusDot('warning', t('history.archive.away')) : statusDot(STATUS_TONE[a.status], t('history.archive.status.' + a.status)));
const loaded = (a) => (a.loaded === 'none' ? null : statusDot(LOAD_TONE[a.loaded], t('history.archive.loaded.' + a.loaded), { title: a.loadedAt ? fmt.dateTime(a.loadedAt) : undefined }));
const period = (a) => (a.from ? t('ui.period.range', { from: fmt.date(a.from), to: fmt.date(a.to) }) : null);

registerSettings({
  id: 'history.retention',
  extra(el, ctx, setting, f) {
    reprintRetentionLink(el);
    const box = h('div', {}, loading());
    let shown = null;
    const show = debounce(async () => {
      try {
        const p = await api.post('/history/retention/preview', { value: { ...setting.value, ...f.getValues({ quiet: true }).values } }, { signal: ctx.signal, background: true });
        const rows = ['jobs', 'values', 'events', 'alerts', 'numbers'].map(id => ({ id, ...p[id] }));
        if (shown) { shown.update(rows); return; }
        shown = table({
          rows, filter: false, label: t('history.retention.preview'), columns: [
            { key: 'id', label: 'history.retention.kind', minWidth: 160, sortable: false, render: (x) => t('settings.history.retention.' + x.id + 'Days') },
            { key: 'total', label: 'history.retention.total', width: 120, align: 'end', format: 'integer', sortable: false }, { key: 'oldest', label: 'history.retention.oldest', width: 130, format: 'date', hideBelow: 600, sortable: false },
            { key: 'affected', label: 'history.retention.affected', width: 170, align: 'end', format: 'integer', sortable: false },
          ],
        });
        replace(box, shown);
      } catch (e) { if (!isAbort(e)) { shown = null; replace(box, errorNotice(e, show)); } }
    }, 400);
    f.addEventListener('input', show);
    f.addEventListener('change', show);
    ctx.onDispose(() => show.cancel());
    el.append(card({ title: t('history.retention.preview'), actions: [{ label: 'history.nav.archive', icon: 'package', kind: 'ghost', onClick: () => ctx.navigate('#/verwaltung/archiv') }], body: [h('p', { class: 'muted' }, t('history.retention.previewText')), box] }));
    show();
  },
});

export default {
  id: 'history.archive', route: '/verwaltung/archiv', nav: { section: 'operations', label: 'history.nav.archive', icon: 'package', order: 43, permission: 'operations.archive' },
  render(el, ctx) {
    const url = (a, what = '') => '/history/archives/' + seg(a.id) + what;
    const act = (fn, done) => async () => { try { if (await fn() === false) return; if (done) toast(t(done), 'success'); list.reload(); } catch (e) { toast(e); } };
    const file = can('history.export') && can('history.viewAll') && can('history.viewValues');
    const list = dataList({
      id: 'history.archive', ctx, path: '/history/archives', live: 'history', sort: '-startedAt', label: t('history.nav.archive'),
      columns: [
        { key: 'name', label: 'history.archive.file', primary: true, sort: true, minWidth: 220, render: (a) => h('span', {}, a.name, a.error ? h('span', { class: 'cell-under field-error' }, errorName(a.error)) : null) },
        { key: 'status', label: 'history.column.state', width: 170, hideBelow: 520, render: status, under: status },
        { key: 'period', label: 'history.archive.period', width: 210, hideBelow: 760, render: period, under: period },
        { key: 'jobs', label: 'history.archive.jobs', width: 110, align: 'end', format: 'integer', hideBelow: 950 }, { key: 'events', label: 'history.archive.events', width: 110, align: 'end', format: 'integer', hideBelow: 1200 },
        { key: 'size', label: 'history.archive.size', width: 100, align: 'end', format: 'bytes', sort: true, sortDesc: true, hideBelow: 1050 },
        { key: 'loaded', label: 'history.archive.loaded', width: 170, hideBelow: 640, render: loaded, under: loaded },
        { key: 'startedAt', label: 'history.archive.made', width: 150, sort: true, sortDesc: true, format: 'dateTime', hideBelow: 1350 }, { key: 'node', label: 'audit.column.node', width: 150, hidden: true },
        { key: 'sha256', label: 'history.archive.checksum', width: 260, mono: true, hidden: true },
      ],
      filters: [
        { name: 'status', type: 'multi', label: 'history.column.state', pinned: true, options: ['running', 'done', 'failed'].map(x => ({ value: x, label: 'history.archive.status.' + x })) },
        { name: 'loaded', type: 'multi', label: 'history.archive.loaded', pinned: true, options: ['none', 'loading', 'loaded', 'removing'].map(x => ({ value: x, label: 'history.archive.loaded.' + x })) },
      ],
      rowActions: (a) => {
        if (a.status === 'running') return [];
        const ready = a.available; // auch nach einem unterbrochenen Lauf: Was in der Datei steht, ist aus dem Verlauf gelöscht
        return [
          ready && a.loaded === 'none' ? { label: 'history.archive.load', icon: 'undo', onClick: act(async () => (await confirm({ title: t('history.archive.load'), text: t('history.archive.loadText', { count: a.jobs }), confirmLabel: 'history.archive.load' }) ? api.post(url(a, '/load')) : false), 'history.archive.loadStarted') } : null,
          a.loaded === 'loaded' ? { label: 'history.archive.unload', icon: 'package', onClick: act(() => api.post(url(a, '/unload')), 'history.archive.unloadStarted') } : null,
          ready ? { label: 'history.archive.verify', icon: 'shield', onClick: act(() => api.post(url(a, '/verify')), 'history.archive.verified') } : null,
          ready && file ? { label: 'history.archive.download', icon: 'download', onClick: act(() => download(url(a, '/file'))) } : null,
          a.loaded === 'none' ? { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: act(async () => (await confirmDangerous({ title: t('history.archive.delete'), text: t('history.archive.deleteText', { count: a.jobs }), typeToConfirm: a.name, confirmLabel: 'ui.common.delete' }) ? api.del(url(a)) : false), 'history.archive.deleted') } : null,
        ].filter(Boolean);
      },
      empty: { icon: 'package', title: t('history.archive.empty'), text: t('history.archive.emptyText') },
    });
    ctx.onQuery(list.applyQuery);
    el.append(pageHeader({
      title: t('history.nav.archive'), subtitle: t('history.archive.intro'), actions: [
        { label: 'history.archive.run', icon: 'play', onClick: act(async () => (await confirm({ title: t('history.archive.run'), text: t('history.archive.runText'), confirmLabel: 'history.archive.run' }) ? api.post('/history/archives/run') : false), 'history.archive.runStarted') },
        { label: 'history.archive.periods', icon: 'settings', onClick: () => ctx.navigate('#/verwaltung/einstellungen/history.retention') }],
    }), list);
  },
};
