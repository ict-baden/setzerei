// SPDX-License-Identifier: MIT
// Beobachten von Dateien und Ordnern: Seite mit Neuigkeiten, Eintrag im Menü. Dazu „In Plakette öffnen“ und die Adresse am Laufwerk für jedes Programm.

import { t, h, replace, add, api, ago, button, card, chip, copyText, dialog, emptyState, errorNotice, form, isAbort, keepFocus, live, loading, notice, pageHeader, registerFileAction, registerFolderAction, seg, store, table, tabs, toast } from '../kit.js';
import { fileHref, folderHref } from '../library.js';
import { SYSTEMS, fileAddress, systemOf } from '../drive.js';
import { launch, plaketteLink } from '../plakette.js';

const path = (kind, id) => '/me/watches/' + kind + '/' + seg(id);
const hrefOf = (kind, id) => (kind === 'folder' ? folderHref(id) : fileHref(id));

/** Beobachten ein- und ausschalten. item: { id, name } */
async function watchDialog(kind, item) {
  const { items } = await api.get('/me/watches', { background: true });
  const now = items.find(w => w.kind === kind && w.id === item.id);
  const mail = store.me.email ? form({ compact: true, values: { mail: now?.mail ?? false }, fields: [{ name: 'mail', type: 'bool', label: 'clients.watch.mail', help: 'clients.watch.mailHelp' }] }) : null;
  const r = await dialog({
    title: t('clients.watch.dialogTitle', { name: item.name }), icon: 'eye', size: 'small',
    body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t(kind === 'folder' ? 'clients.watch.dialogFolder' : 'clients.watch.dialogFile')), mail),
    actions: [
      now ? { label: 'clients.watch.stop', kind: 'quiet', onClick: async () => { await api.del(path(kind, item.id)); return 'stopped'; } } : null,
      { label: 'ui.common.cancel', value: null },
      { label: now ? 'ui.common.save' : 'clients.watch.start', kind: 'primary', submit: true, onClick: async () => { await api.put(path(kind, item.id), { mail: !!mail?.getValues().values.mail }); return now ? 'saved' : 'started'; } },
    ].filter(Boolean),
  }).closed;
  if (r) toast(r === 'saved' ? t('ui.common.saved') : t('clients.watch.' + r, { name: item.name }), 'success');
}

registerFileAction({ id: 'clients.watch', order: 60, label: 'clients.watch.action', icon: 'eye', run: (f) => watchDialog('file', f) });
registerFolderAction({ id: 'clients.watch', order: 60, label: 'clients.watch.action', icon: 'eye', run: (f) => watchDialog('folder', f) });

// ---------- Öffnen mit einem Programm ----------

/** Öffnet eine Vorlage in Plakette. Kommt das Programm nicht nach vorn, steht hier, was fehlen kann, und der Weg über das Netzlaufwerk. */
let launching = false; // ein zweiter Klick, während das Programm startet, öffnet es nicht noch einmal
async function openPlakette(file) {
  if (launching) return;
  launching = true;
  let link;
  try {
    const page = location.hash;
    link = plaketteLink((await api.get('/me/drive', { background: true })).address || location.origin, file.id);
    if (link && (await launch(link) || location.hash !== page)) return;
  } finally { launching = false; }
  const next = await dialog({
    title: t('clients.plakette.title', { name: file.name }), icon: 'template',
    body: h('div', { class: 'stack' }, link
      ? [h('p', { class: 'dlg-text' }, t('clients.plakette.missing')), h('p', { class: 'dlg-text' }, t('clients.plakette.first'))]
      : notice('warning', t('clients.plakette.insecure')),
    h('p', { class: 'muted small' }, t('clients.plakette.drive'))),
    actions: [{ label: 'ui.common.close', value: null }, { label: 'clients.open.actionDrive', icon: 'network', kind: link ? undefined : 'primary', value: 'drive' }, link ? { label: 'clients.plakette.again', icon: 'template', kind: 'primary', value: 'again' } : null].filter(Boolean),
  }).closed;
  if (next === 'drive') await openDialog(file);
  else if (next === 'again') await openPlakette(file);
}

/** Zeigt die Adresse einer Datei am Laufwerk; geöffnet wird sie im Programm, denn ein Browser darf dort nichts starten. */
async function openDialog(file) {
  const drive = await api.get('/me/drive', { background: true });
  const address = h('code', { class: 'mono', dataset: { secret: 'file-address' } });
  let shown = '';
  const draw = (system) => { shown = fileAddress(system, file.path); address.textContent = shown; };
  const system = systemOf();
  draw(system);
  const busy = file.checkedOut && !file.checkedOut.mine;
  await dialog({
    title: t('clients.open.title', { name: file.name }), icon: 'external',
    body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t(file.kind === 'template' ? 'clients.open.text' : 'clients.open.textOther')),
      drive.status.enabled ? null : notice('warning', t('clients.connect.disabled')),
      busy ? notice('warning', t('clients.open.busy', { name: file.checkedOut.by?.name || '–' })) : null,
      tabs({ label: t('clients.drive.system'), active: system, items: SYSTEMS.map(id => ({ id, text: { windows: 'Windows', mac: 'macOS', linux: 'Linux' }[id] })), onChange: draw }),
      h('div', {}, h('div', { class: 'field-label' }, t('clients.open.address')), h('div', { class: 'secret-box' }, address)),
      h('p', { class: 'muted small' }, t('clients.open.first'), ' ', h('a', { href: '#/verbinden' }, t('clients.open.connect')))),
    actions: [{ label: 'ui.common.close', value: null }, { label: 'clients.open.copy', icon: 'copy', kind: 'primary', submit: true, onClick: async () => { await copyText(shown); toast(t('clients.open.copied'), 'success'); return true; } }],
  }).closed;
}

const readable = (f) => !f.retired && (!f.actions || !f.actions.read);
registerFileAction({ id: 'clients.open', order: 30, label: 'clients.open.action', icon: 'template', primary: true, quiet: true, permission: 'client.connect', visible: (f) => f.kind === 'template' && readable(f), run: openPlakette });
registerFileAction({ id: 'clients.openDrive', order: 31, label: 'clients.open.actionDrive', icon: 'network', permission: 'client.connect', visible: (f) => f.kind === 'template' && readable(f), run: openDialog });
registerFileAction({ id: 'clients.openOther', order: 30, label: 'clients.open.actionOther', icon: 'external', permission: 'client.connect', visible: (f) => f.kind !== 'template' && readable(f), run: openDialog });

// ---------- Seite ----------

export default {
  id: 'clients.watch', route: '/beobachtet', nav: { section: 'templates', label: 'clients.watch.title', icon: 'eye', order: 30 },
  async render(el, ctx) {
    ctx.title(t('clients.watch.title'));
    const news = h('div', {}, loading());
    const seen = button({ label: 'clients.watch.seen', icon: 'check', focus: 'seen', onClick: async () => { try { await api.post('/me/watches/seen', { position }); await load(); } catch (e) { toast(e); } } });
    let position = 0;
    const watched = table({
      label: t('clients.watch.items'), filter: false, rows: [], key: (w) => w.kind + ':' + w.id,
      empty: { icon: 'eye', title: t('clients.watch.none'), text: t('clients.watch.noneText'), actions: [{ label: 'clients.watch.toLibrary', icon: 'template', onClick: () => ctx.navigate('#/vorlagen') }] },
      columns: [
        { key: 'name', label: 'library.field.name', primary: true, minWidth: 180, render: (w) => (w.name ? h('a', { href: hrefOf(w.kind, w.id) }, w.name) : h('span', { class: 'muted' }, t('clients.watch.gone'))) },
        { key: 'path', label: 'clients.watch.place', minWidth: 160, hideBelow: 640, render: (w) => (w.path ? w.path.slice(0, Math.max(0, w.path.length - w.name.length - 1)) || t('library.root') : null) },
        { key: 'kind', label: 'library.field.kind', width: 110, hideBelow: 520, render: (w) => t(w.kind === 'folder' ? 'library.field.folder' : 'library.file') },
        { key: 'mail', label: 'clients.watch.mail', width: 150, hideBelow: 420, render: (w) => (w.mail ? t('ui.common.yes') : t('ui.common.no')) },
      ],
      rowActions: (w) => [
        w.name && { id: 'edit', label: 'ui.common.edit', icon: 'edit', onClick: async () => { await watchDialog(w.kind, w); load(); } },
        { id: 'stop', label: 'clients.watch.stop', icon: 'close', onClick: async () => { try { await api.del(path(w.kind, w.id)); await load(); } catch (e) { toast(e); } } },
      ].filter(Boolean),
    });
    function drawNews(r) {
      position = r.position;
      seen.hidden = !r.unseen;
      replace(news, r.items.length ? h('ul', { class: 'feed' }, r.items.map(({ change: c, path: place, unseen }) => h('li', { class: unseen ? 'is-new' : undefined },
        h('span', { class: 'feed-text' }, unseen ? [chip(t('clients.watch.new'), { tone: 'accent' }), ' '] : null, c.available ? h('a', { href: hrefOf(c.kind, c.id) }, c.name) : h('strong', {}, c.name), ' ', h('span', {}, t('clients.change.' + c.kind + '.' + c.change)), place ? h('span', { class: 'muted small feed-place' }, place) : null),
        h('span', { class: 'muted small' }, [c.by?.name, c.by ? ' · ' : null], ago(c.at)))))
        : emptyState({ icon: 'bell', title: t('clients.watch.newsEmpty'), text: t('clients.watch.newsEmptyText'), compact: true }));
    }
    async function load() {
      try {
        const [r, list] = await Promise.all([api.get('/me/watches/news', { signal: ctx.signal, background: true }), api.get('/me/watches', { signal: ctx.signal, background: true })]);
        keepFocus(el, () => drawNews(r));
        watched.update(list.items);
        section.hidden = !list.items.length;
      } catch (e) { if (!isAbort(e)) replace(news, errorNotice(e, load)); }
    }
    const section = card({ title: t('clients.watch.news'), actions: [seen], body: news });
    add(el, pageHeader({ title: t('clients.watch.title'), subtitle: t('clients.watch.intro') }), section, card({ title: t('clients.watch.items'), body: watched }));
    await load();
    ctx.onDispose(live.on('library', load));
    ctx.onDispose(live.onResync(load));
  },
};
