// SPDX-License-Identifier: MIT
// Speicher und Sicherung: was wie viel Platz braucht, wie lange etwas bleibt, alte Entwürfe aufräumen, Datenbank sichern. Jeder Teil hat sein Recht.

import { t, h, replace, add, api, button, can, card, confirm, live, errorNotice, fmt, form, has, isAbort, kv, loading, notice, pageHeader, rankChart, stat, table, toast } from '../kit.js';
import { fileHref, folderHref } from '../library.js';
import { pathText } from './exchange-common.js';
import { throwRest } from './security-users.js';

const areaName = (a) => (has('operations.storage.area.' + a) ? t('operations.storage.area.' + a) : t('operations.storage.area.other'));
/** Knapp wird es unter einem Zehntel des Belegten oder unter 2 GB. */
const scarce = (o) => o.freeBytes != null && o.freeBytes < Math.max(2 * 1024 ** 3, (o.databaseBytes ?? 0) / 10);

/** Eine Aufbewahrungsfrist mit dem Weg zu ihrer Einstellung. */
function keepRow(r) {
  const label = t('settings.' + r.section + '.' + r.field);
  return { label, value: h('span', { class: 'row' }, r.days ? t('operations.storage.dayCount', { count: r.days }) : t('operations.storage.forever'),
    r.editable ? h('a', { class: 'small', href: '#/verwaltung/einstellungen/' + r.section, 'aria-label': t('operations.storage.change', { name: label }) }, t('ui.common.edit')) : null) };
}

function cleanupCard(ctx, overview, onDone) {
  const f = form({ columns: 2, values: { keep: Math.max(1, overview.drafts.keep || 20), days: overview.drafts.days }, fields: [
    { name: 'keep', type: 'int', label: 'operations.storage.keep', min: 1, max: 10000, width: 'short', help: 'operations.storage.keepHelp' },
    { name: 'days', type: 'int', label: 'operations.storage.days', min: 1, max: 3650, width: 'short', unit: t('common.unit.days'), help: 'operations.storage.daysHelp' }] });
  const result = h('div', { class: 'stack' });
  let shown = 0;
  async function look() {
    const v = f.getValues();
    if (!v.ok) return;
    const mine = ++shown;
    replace(result, loading());
    try {
      const r = await api.get('/operations/storage/drafts', { query: v.values, signal: ctx.signal });
      if (mine !== shown) return;
      replace(result,
        notice(r.revisions ? 'info' : 'success', r.revisions ? t('operations.storage.found', { revisions: r.revisions, files: r.files, size: fmt.bytes(r.bytes) }) : t('operations.storage.foundNone')),
        r.inUse ? h('p', { class: 'muted small' }, t('operations.storage.inUse', { count: r.inUse })) : null,
        r.revisions ? table({
          label: t('operations.storage.cleanup'), rows: r.items, key: (x) => x.file.id, filter: r.items.length > 10, maxHeight: '360px', sort: { key: 'bytes', dir: 'desc' },
          columns: [
            { key: 'path', label: 'exchange.item.path', minWidth: 150, wrap: true, value: (x) => x.path, render: (x) => h('a', { href: fileHref(x.file.id) }, pathText(x.path)) },
            { key: 'revisions', label: 'operations.storage.revisions', width: 220, value: (x) => x.revisions.length, render: (x) => x.revisions.slice(0, 6).join(', ') + (x.revisions.length > 6 ? ' …' : ''), hideBelow: 600, under: (x) => t('operations.storage.revisionCount', { count: x.revisions.length }) },
            { key: 'bytes', label: 'library.field.size', width: 110, align: 'end', value: (x) => x.bytes, render: (x) => fmt.bytes(x.bytes) }],
        }) : null,
        r.items.length < r.files ? h('p', { class: 'muted small' }, t('operations.storage.more', { count: r.files - r.items.length })) : null,
        r.revisions ? h('div', {}, button({ label: 'operations.storage.run', icon: 'trash', kind: 'danger', onClick: async () => {
          if (!await confirm({ title: t('operations.storage.run'), text: t('operations.storage.runText', { revisions: r.revisions, size: fmt.bytes(r.bytes) }), confirmLabel: 'operations.storage.run', danger: true })) return;
          try {
            const done = await api.post('/operations/storage/drafts/cleanup', v.values);
            toast(t('operations.storage.done', { count: done.revisions, size: fmt.bytes(done.bytes) }), 'success');
            replace(result);
            onDone();
          } catch (e) { toast(e); }
        } })) : null);
    } catch (e) {
      if (isAbort(e) || mine !== shown) return;
      replace(result);
      try { throwRest(f, e); } catch (x) { replace(result, errorNotice(x, look)); }
    }
  }
  return card({ title: t('operations.storage.cleanup'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('operations.storage.cleanupText')), f, h('div', {}, button({ label: 'operations.storage.preview', icon: 'search', onClick: look })), result,
    h('p', { class: 'muted small' }, t(overview.drafts.keep ? 'operations.storage.automatic' : 'operations.storage.automaticOff', { keep: overview.drafts.keep, days: overview.drafts.days }), ' ', h('a', { href: '#/verwaltung/einstellungen/library.general' }, t('operations.storage.toSettings')))) });
}

/** Sicherungen: Zeitplan, Dateien auf dem Server, sofort sichern. */
async function backupCard(ctx) {
  const body = h('div', { class: 'stack' });
  const now = button({ label: 'operations.backup.now', icon: 'download', onClick: async () => {
    try { await api.post('/operations/backups', {}); await load(); } catch (e) { toast(e); }
  } });
  async function load(background = false) {
    const o = await api.get('/operations/backups', { signal: ctx.signal, background });
    now.hidden = !o.supported;
    if (!o.supported) { replace(body, notice('info', t('operations.backup.postgres'))); return; }
    now.disabled = o.pending;
    replace(body,
      h('p', { class: 'muted' }, t('operations.backup.intro')),
      o.error ? notice('error', t('operations.backup.failed', { message: o.error })) : null,
      o.pending ? notice('info', t('operations.backup.pending')) : null,
      kv([
        { label: t('operations.backup.schedule'), value: h('span', { class: 'row' }, o.enabled ? t('operations.backup.daily', { time: String(o.hour).padStart(2, '0') + ':00', keep: o.keep }) : t('operations.backup.off'),
          h('a', { class: 'small', href: '#/verwaltung/einstellungen/operations.backup', 'aria-label': t('operations.storage.change', { name: t('settings.operations.backup') }) }, t('ui.common.edit'))) },
        { label: t('operations.backup.folder'), value: h('code', {}, o.folder) }]),
      table({
        label: t('operations.backup.title'), rows: o.items, key: (x) => x.name, filter: o.items.length > 10, maxHeight: '360px', sort: { key: 'createdAt', dir: 'desc' }, empty: { title: t('operations.backup.none') },
        columns: [
          { key: 'name', label: 'operations.backup.name', minWidth: 150, wrap: true, value: (x) => x.name },
          { key: 'kind', label: 'operations.backup.kind', width: 200, value: (x) => t('operations.backup.kind.' + x.kind), hideBelow: 700 },
          { key: 'createdAt', label: 'operations.backup.at', width: 170, value: (x) => x.createdAt, render: (x) => fmt.dateTime(x.createdAt), hideBelow: 520 },
          { key: 'bytes', label: 'library.field.size', width: 110, align: 'end', value: (x) => x.bytes, render: (x) => fmt.bytes(x.bytes) }],
      }),
      h('p', { class: 'muted small' }, t('operations.backup.elsewhere')));
  }
  await load();
  const again = () => load(true).catch(e => { if (!isAbort(e)) console.warn(e); });
  ctx.onDispose(live.on('backups', again));
  ctx.onDispose(live.onResync(again));
  return card({ title: t('operations.backup.title'), actions: [now], body });
}

export default {
  id: 'operations.storage', route: '/verwaltung/speicher', nav: { section: 'operations', label: 'ui.nav.storage', icon: 'layers', order: 47, permission: ['operations.storage', 'operations.backup'] },
  async render(el, ctx) {
    const backups = can('operations.backup') ? await backupCard(ctx) : null;
    if (!can('operations.storage')) { el.append(pageHeader({ title: t('ui.nav.storage') }), backups); return; }
    const top = h('div', { class: 'stack stack-even' });
    const cleanup = h('div', { class: 'list-after' });
    const load = async () => {
      const o = await api.get('/operations/storage', { signal: ctx.signal });
      draw(o);
      return o;
    };
    function draw(o) {
      const areas = o.areas.filter(a => a.bytes || a.objects);
      const sections = [...new Set(o.retention.map(r => r.section))];
      replace(top,
        scarce(o) ? notice('warning', t('operations.storage.scarce', { size: fmt.bytes(o.freeBytes) })) : null,
        h('div', { class: 'stats' }, stat({ label: t('operations.storage.contents'), value: fmt.bytes(o.library.storedBytes), sub: t('operations.storage.contentsHelp') }),
          o.databaseBytes == null ? null : stat({ label: t('operations.storage.database'), value: fmt.bytes(o.databaseBytes), sub: { sqlite: 'SQLite', postgresql: 'PostgreSQL' }[o.database] ?? o.database }),
          stat({ label: t('operations.storage.backups'), value: fmt.bytes(o.backupBytes), sub: t('operations.storage.backupCount', { count: o.backups }) }), stat({ label: t('operations.storage.logs'), value: fmt.bytes(o.logBytes) }),
          stat({ label: t('operations.storage.added'), value: fmt.bytes(o.addedBytes), sub: t('operations.storage.addedHelp') }), o.freeBytes == null ? null : stat({ label: t('operations.storage.free'), value: fmt.bytes(o.freeBytes), tone: scarce(o) ? 'warning' : undefined })),
        h('div', { class: 'card-grid' },
          card({ title: t('operations.storage.areas'), body: [h('p', { class: 'muted small' }, t('operations.storage.areasHelp', { size: fmt.bytes(o.library.storedBytes) })), rankChart({ label: t('operations.storage.areas'), format: (v) => fmt.bytes(v), rows: areas.map(a => ({ label: areaName(a.area), value: a.bytes, title: t('operations.storage.objects', { count: a.objects }) })) })] }),
          card({ title: t('operations.storage.folders'), body: [h('p', { class: 'muted small' }, t('operations.storage.libraryItems', { files: o.library.files, revisions: o.library.revisions })), rankChart({ label: t('operations.storage.folders'), format: (v) => fmt.bytes(v), rows: o.folders.slice(0, 12).map(f => ({ label: f.name ?? t('operations.storage.rootFiles'), value: f.bytes, title: t('operations.storage.libraryItems', { files: f.files, revisions: f.revisions }), onClick: () => ctx.navigate(folderHref(f.id)) })) })] })),
        card({ title: t('operations.storage.files'), body: table({
          label: t('operations.storage.files'), filter: false, rows: o.files, key: (x) => x.file.id, sort: { key: 'bytes', dir: 'desc' },
          columns: [{ key: 'path', label: 'exchange.item.path', minWidth: 150, wrap: true, value: (x) => x.path, render: (x) => h('a', { href: fileHref(x.file.id) }, pathText(x.path)) }, { key: 'revisions', label: 'operations.storage.revisions', width: 120, align: 'end', value: (x) => x.revisions, render: (x) => fmt.integer(x.revisions), hideBelow: 520 },
            { key: 'bytes', label: 'library.field.size', width: 110, align: 'end', value: (x) => x.bytes, render: (x) => fmt.bytes(x.bytes) }] }) }),
        card({ title: t('operations.storage.retention'), body: [h('p', { class: 'muted' }, t('operations.storage.retentionText')), h('div', { class: 'keep-grid' }, sections.map(section => h('section', {},
          h('h3', { class: 'section-label' }, t('settings.' + section)), kv(o.retention.filter(r => r.section === section).map(keepRow)))))] }));
    }
    const overview = await load();
    add(cleanup, cleanupCard(ctx, overview, () => load().catch(toast)));
    el.append(pageHeader({ title: t('ui.nav.storage'), subtitle: t('operations.storage.intro') }), top, cleanup, backups ? h('div', { class: 'list-after' }, backups) : '');
  },
};
