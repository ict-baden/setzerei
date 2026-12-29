// SPDX-License-Identifier: MIT
// Drucker: Liste und Kacheln mit Zustand, Zahlen und Gruppen zum Filtern, Sammelaktionen; dazu Kacheln der Übersicht, Suche und Befehl.

import { t, h, replace, api, can, live, icon, button, dataList, pageHeader, form, dialog, ago, chipList, emptyState, isAbort, sameValue, registerTile, registerSearch, registerCommand, toast } from '../kit.js';
import { throwRest } from './security-users.js';
import { HEALTHS, checkNow, connectionText, deletePrinter, deviceText, groupField, groupOptions, languageName, mayAdd, printerControls, printerGroups, printerOptions, printerPath, printerStatus, printerTone, queueChips, tagsField } from './printers-common.js';

const FAULTS = { health: 'error,offline' };

registerSearch({
  id: 'printers', order: 30, label: 'ui.nav.printers', icon: 'printer',
  search: async (q, signal) => (await api.get('/printers', { query: { q, limit: 8 }, signal, background: true })).items.map(p => ({ title: p.name, sub: [p.enabled ? t('printers.health.' + p.status.health) : t('printers.health.disabled'), p.location, p.group?.name].filter(Boolean).join(' · '), href: printerPath(p.id) })),
});
registerCommand({ id: 'printers.add', order: 30, label: 'printers.add', icon: 'plus', permission: 'printers.manage', href: '#/drucker/hinzufuegen' });
registerCommand({ id: 'printers.faults', order: 31, label: 'printers.showFaults', icon: 'alert', href: '#/drucker?health=error,offline' });

registerTile({
  id: 'printers.faults', order: 30, size: 'medium',
  async render(el, ctx) {
    const draw = async () => {
      const [{ items, total }, all] = await Promise.all([api.get('/printers', { query: { 'filter.health': 'error,offline,warning', 'filter.enabled': 'true', sort: 'attention', limit: 5 }, signal: ctx.signal, background: true }), api.get('/printers/summary', { signal: ctx.signal, background: true })]);
      replace(el, h('h2', { class: 'card-title' }, t('printers.tile.attention')),
        items.length ? h('ul', { class: 'feed' }, items.map(p => h('li', {}, h('span', { class: 'feed-text' }, h('a', { href: printerPath(p.id) }, p.name), ' ', p.location ? h('span', { class: 'muted small' }, p.location) : null), printerStatus(p))))
          : all.total ? emptyState({ icon: 'check', title: t('printers.tile.noFaults'), compact: true }) : emptyState({ icon: 'printer', title: t('printers.tile.none'), compact: true }),
        h('div', { class: 'tile-foot' }, h('a', { href: total ? '#/drucker?health=error,offline,warning' : all.total || !can('printers.manage') ? '#/drucker' : '#/drucker/hinzufuegen' }, all.total || !can('printers.manage') ? t('ui.common.showAll') : t('printers.add'))));
    };
    follow(ctx, draw);
    await draw();
  },
});

/** Zeichnet neu, wenn sich an Druckern etwas ändert, höchstens einmal je Sekunde. */
function follow(ctx, draw) {
  let timer = null;
  const soon = () => { timer ??= setTimeout(() => { timer = null; draw().catch(e => { if (!isAbort(e)) console.warn(e); }); }, 1000); };
  ctx.onDispose(live.on('printers', soon));
  ctx.onDispose(live.onResync(soon));
  ctx.onDispose(() => clearTimeout(timer));
}

/** Zahlen je Zustand und die obersten Gruppen mit ihrer Ampel; ein Klick filtert die Liste. */
function filterBar(getQuery, setQuery) {
  const root = h('section', { class: 'card printer-bar', 'aria-label': t('printers.summary') });
  let data = null;
  const pill = (content, query, tone, opts = {}) => {
    const now = getQuery();
    const on = Object.entries(query).every(([k, v]) => now[k] === v);
    return h('button', { type: 'button', class: ['pill', on && 'is-on', opts.className], 'aria-pressed': String(on), title: opts.title, 'data-focus': 'pill:' + JSON.stringify(query), onclick: () => {
      const cleared = Object.fromEntries((opts.owns || Object.keys(query)).map(k => [k, null]));
      setQuery({ ...now, ...cleared, ...(on ? {} : query) });
    } }, tone ? h('span', { class: ['dot', 'dot-' + tone], 'aria-hidden': 'true' }) : null, content);
  };
  const number = (text, n) => [h('strong', {}, String(n)), ' ', text];
  root.draw = () => {
    if (!data) return;
    const { counts: n, groups } = data;
    const states = [
      ['error', n.error, { health: 'error' }, 'critical'], ['offline', n.offline, { health: 'offline' }, 'critical'], ['warning', n.warning, { health: 'warning' }, 'warning'],
      ['ready', n.ready, { health: 'ready' }, 'good'], ['unknown', n.unknown, { health: 'unknown', enabled: 'true' }, 'unknown'], ['disabled', n.disabled, { enabled: 'false' }, 'off'],
    ];
    const owns = ['health', 'enabled', 'held'];
    const top = groups.filter(g => !g.parentId && g.counts.total);
    const focus = root.contains(document.activeElement) ? /** @type {HTMLElement} */ (document.activeElement).dataset.focus : null;
    replace(root,
      h('div', { class: 'pills' }, states.filter(([, count, query]) => count || Object.entries(query).every(([k, v]) => getQuery()[k] === v)).map(([key, count, query, tone]) => pill(number(t('printers.health.' + key), count), query, tone, { owns })),
        n.held ? pill([icon('pause', { size: 13 }), ...number(t('printers.held'), n.held)], { held: 'true' }, null, { owns }) : null),
      top.length > 1 ? h('div', { class: 'pills pills-groups' }, top.map(g => {
        const bad = g.counts.error + g.counts.offline;
        const tone = bad ? 'critical' : g.counts.warning ? 'warning' : g.counts.ready ? 'good' : 'unknown';
        return pill([g.name, bad ? h('span', { class: 'pill-note critical-text' }, t('printers.faultCount', { count: bad })) : g.counts.warning ? h('span', { class: 'pill-note' }, t('printers.warningCount', { count: g.counts.warning })) : h('span', { class: 'pill-note muted' }, String(g.counts.total))], { group: g.id }, tone);
      })) : null);
    if (focus) /** @type {HTMLElement} */ (root.querySelector('[data-focus="' + CSS.escape(focus) + '"]'))?.focus({ preventScroll: true });
  };
  root.update = (next) => { data = next; root.hidden = !next.counts.total; root.draw(); };
  return root;
}

/** Inhalt der Kachel eines Druckers. */
function printerTile(p) {
  return [
    h('div', { class: 'printer-tile-head' }, icon(p.connection === 'group' ? 'layers' : 'printer', { size: 17 }), h('a', { class: 'row-link printer-tile-name', href: printerPath(p.id), tabindex: '-1' }, p.name)),
    h('div', { class: 'printer-tile-state' }, printerStatus(p)),
    h('div', { class: 'muted small printer-tile-line' }, [p.group?.name, p.location].filter(Boolean).join(' · ') || t('printers.noGroup')),
    queueChips(p),
    h('div', { class: 'printer-tile-foot muted small' }, h('span', { class: 'printer-tile-line' }, p.connection === 'group' ? connectionText(p) : deviceText(p) || p.address), p.status.checkedAt ? ago(p.status.checkedAt) : null)];
}

/** Sammeländerung: Gruppe, Druckprofil, Schlagwörter, Automatik, Betrieb. */
async function changeDialog(ids, groups) {
  const profiles = await api.all('/printer-profiles', { query: { sort: 'name' } });
  const tags = (await api.get('/printers/tags')).items;
  const actions = [can('printers.manageGroups') && 'move', 'assignProfile', 'addTags', tags.length && 'removeTags', 'enable', 'disable', 'blockAutomation', 'allowAutomation'].filter(Boolean);
  const f = form({ fields: [
    { name: 'action', type: 'select', label: 'printers.bulk.what', options: actions.map(a => ({ value: a, label: 'printers.bulk.' + a })) },
    groupField(groups, 'manage', { visibleIf: (v) => v.action === 'move' }),
    { name: 'printProfileId', type: 'select', label: 'printers.field.printProfile', optional: true, hideOptional: true, emptyLabel: 'printers.source.label', options: profiles.map(p => ({ value: p.id, text: p.name })), visibleIf: (v) => v.action === 'assignProfile' },
    { ...tagsField({ name: 'tags', optional: false }), visibleIf: (v) => v.action === 'addTags' },
    { name: 'removed', field: 'tags', type: 'multi', scroll: true, label: 'printers.field.tags', options: tags.map(x => ({ value: x.tag, text: x.tag })), visibleIf: (v) => v.action === 'removeTags' },
  ] });
  return dialog({
    title: t('printers.bulk.title', { count: ids.length }), icon: 'edit', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.apply', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      const { removed, ...rest } = v.values;
      try { return await api.post('/printers/bulk', { ids, ...rest, ...(removed ? { tags: removed } : {}) }); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
}

export default {
  id: 'printers.list', route: '/drucker', nav: { section: 'printers', label: 'printers.nav.list', icon: 'printer', order: 10 },
  async render(el, ctx) {
    let [options, groups, tags] = await Promise.all([printerOptions(), printerGroups(ctx.signal), api.get('/printers/tags', { signal: ctx.signal }).then(r => r.items)]);
    // Computer und Standorte erscheinen erst, wenn es welche gibt
    const [computers, sites] = await Promise.all([api.all('/computers', { query: { sort: 'name' }, signal: ctx.signal }), api.get('/sites', { signal: ctx.signal }).then(r => r.items)]);
    const anywhere = (right) => groups.some(g => g.rights.includes(right)) || can('printers.manage');
    const bulk = (action) => (ids) => api.post('/printers/bulk', { action, ids });
    const ask = (kind, danger) => (rows) => ({ title: t('printers.bulk.' + kind), text: t('printers.bulk.' + kind + 'Text', { count: rows.length }), confirmLabel: danger ? 'ui.common.delete' : 'printers.bulk.' + kind });
    // die Zahlen über der Liste zeigen, welcher Filter gerade gilt
    const listCtx = Object.create(ctx, { setQuery: { value: (q) => { ctx.setQuery(q); bar.draw(); } } });
    const bar = filterBar(() => ctx.query, (q) => { ctx.setQuery(q); list.applyQuery(ctx.query); bar.draw(); });
    const list = dataList({
      id: 'printers', ctx: listCtx, path: '/printers', live: 'printers', sort: 'attention', href: (p) => printerPath(p.id), label: t('ui.nav.printers'), search: 'printers.search', exportPath: can('printers.manage') ? '/printers/export' : undefined,
      tile: printerTile, tileClass: (p) => 'printer-tile tone-' + printerTone(p), rowClass: (p) => (p.enabled ? '' : 'row-muted'),
      columns: [
        { key: 'name', label: 'printers.field.name', primary: true, sort: true, minWidth: 190 },
        { key: 'health', label: 'printers.field.status', width: 250, sort: 'attention', render: printerStatus, hideBelow: 560, under: printerStatus },
        { key: 'queue', label: 'printers.field.queue', width: 215, render: queueChips, hideBelow: 700, under: queueChips },
        { key: 'groupName', label: 'printers.field.group', width: 150, sort: true, render: (p) => p.group?.name, hideBelow: 900 },
        { key: 'location', label: 'printers.field.location', width: 170, sort: true, hideBelow: 1000 },
        { key: 'model', label: 'printers.field.model', width: 170, sort: true, render: deviceText, hideBelow: 1200 },
        { key: 'address', label: 'printers.field.address', width: 160, sort: true, render: connectionText, hideBelow: 1100, mono: true },
        ...(computers.length ? [{ key: 'computer', label: 'computers.field.computer', width: 160, hideBelow: 1350, render: (p) => p.computer?.name }, { key: 'site', label: 'computers.field.site', width: 150, hidden: true, render: (p) => p.site?.name }] : []),
        { key: 'language', label: 'printers.field.language', width: 130, sort: true, hidden: true, render: (p) => languageName(options, p.language) },
        { key: 'connection', label: 'printers.field.connection', width: 150, sort: true, hidden: true, render: (p) => t('printers.connection.' + p.connection) },
        { key: 'dpi', label: 'printers.field.dpi', width: 110, align: 'end', sort: true, hidden: true, render: (p) => t('printers.dpi', { dpi: p.dpi }) },
        { key: 'tags', label: 'printers.field.tags', width: 180, hidden: true, render: (p) => (p.tags.length ? chipList(p.tags, { max: 3 }) : null) },
        { key: 'settingsSource', label: 'printers.field.settingsSource', width: 170, hidden: true, render: (p) => t('printers.source.' + p.settingsSource) },
        { key: 'checkedAt', label: 'printers.field.checkedAt', width: 140, sort: true, sortDesc: true, hidden: true, render: (p) => ago(p.status.checkedAt, null) },
        { key: 'createdAt', label: 'printers.field.createdAt', width: 150, sort: true, sortDesc: true, hidden: true, format: 'dateTime' },
      ],
      filters: [
        { name: 'group', type: 'select', label: 'printers.field.group', pinned: true, options: () => [...groupOptions(groups), { value: 'none', label: 'printers.noGroup' }], toApi: (v) => ({ group: v }) },
        { name: 'health', type: 'multi', label: 'printers.field.status', options: HEALTHS.map(x => ({ value: x, label: 'printers.health.' + x })) },
        { name: 'tag', type: 'multi', label: 'printers.field.tag', pinned: tags.length > 0, options: () => tags.map(x => ({ value: x.tag, text: x.tag })) },
        ...(sites.length ? [{ name: 'siteId', type: 'select', label: 'computers.field.site', pinned: true, options: sites.map(s => ({ value: s.id, text: s.name })) }] : []),
        ...(computers.length ? [{ name: 'computerId', type: 'select', label: 'computers.field.computer', options: computers.map(c => ({ value: c.id, text: c.name })) }] : []),
        { name: 'connection', type: 'multi', label: 'printers.field.connection', options: ['network', 'tls', 'lpr', 'system', 'file', 'group'].map(x => ({ value: x, label: 'printers.connection.' + x })) },
        { name: 'language', type: 'multi', label: 'printers.field.language', options: options.languages.map(l => ({ value: l.id, text: l.name })) },
        { name: 'held', type: 'select', label: 'printers.held', options: yesNo() },
        { name: 'redirected', type: 'select', label: 'printers.redirected', options: yesNo() },
        { name: 'blockedForAutomation', type: 'select', label: 'printers.blocked', options: yesNo() },
        { name: 'enabled', type: 'select', label: 'printers.field.enabled', options: yesNo() },
        { name: 'settingsSource', type: 'select', label: 'printers.field.settingsSource', options: ['label', 'profile', 'own'].map(x => ({ value: x, label: 'printers.source.' + x })) },
        { name: 'location', type: 'text', label: 'printers.field.location' },
        { name: 'model', type: 'text', label: 'printers.field.model' },
      ],
      views: [{ id: 'faults', label: 'printers.view.faults', query: FAULTS }, { id: 'held', label: 'printers.view.held', query: { held: 'true' } }, { id: 'redirected', label: 'printers.view.redirected', query: { redirected: 'true' } }],
      rowActions: (p) => [
        ...printerControls(p, () => list.reload()),
        p.rights.includes('see') && p.enabled && { label: 'printers.check', icon: 'refresh', onClick: () => checkNow(p).catch(e => toast(e)) },
        mayAdd() && p.rights.includes('manage') && { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: async () => { try { if (await deletePrinter(p)) list.reload(); } catch (e) { toast(e); } } },
      ].filter(Boolean),
      bulk: anywhere('control') || anywhere('manage') ? [
        { id: 'hold', label: 'printers.control.hold', icon: 'pause', confirm: ask('hold'), run: bulk('hold') },
        { id: 'resume', label: 'printers.control.resume', icon: 'play', run: bulk('resume') },
        { id: 'check', label: 'printers.check', icon: 'refresh', done: 'printers.bulk.checked', run: bulk('check') },
        { id: 'change', label: 'printers.bulk.change', icon: 'edit', run: (ids) => changeDialog(ids, groups) },
        ...(mayAdd() ? [{ id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, done: 'ui.list.bulkDeleted', confirm: ask('delete', true), run: bulk('delete') }] : []),
      ] : [],
      empty: { icon: 'printer', title: t('printers.empty'), text: t(mayAdd() ? 'printers.emptyText' : 'printers.emptyNoRight'), actions: mayAdd() ? [{ label: 'printers.add', icon: 'plus', kind: 'primary', onClick: () => ctx.navigate('#/drucker/hinzufuegen') }] : [] },
    });
    ctx.onQuery((q) => { list.applyQuery(q); bar.draw(); });
    const refresh = async () => {
      const [counts, all, used] = await Promise.all([api.get('/printers/summary', { signal: ctx.signal, background: true }), printerGroups(ctx.signal), api.get('/printers/tags', { signal: ctx.signal, background: true })]);
      groups = all;
      if (!sameValue(tags, used.items)) tags = used.items;
      bar.update({ counts, groups });
    };
    follow(ctx, refresh);
    bar.hidden = true;
    el.append(pageHeader({ title: t('ui.nav.printers'), subtitle: t('printers.intro'), actions: [mayAdd() && button({ label: 'printers.add', icon: 'plus', kind: 'primary', onClick: () => ctx.navigate('#/drucker/hinzufuegen') })] }), bar, list);
    await refresh();
  },
};

const yesNo = () => [{ value: 'true', label: 'ui.common.yes' }, { value: 'false', label: 'ui.common.no' }];
