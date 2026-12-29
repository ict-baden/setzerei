// SPDX-License-Identifier: MIT
// Ein Drucker: Zustand mit Gründen, Warteschlange steuern, Gerät, Verlauf der Zustände, Einstellungen. Weitere Reiter melden Module mit registerPrinterPanel an.

import { t, h, replace, api, seg, can, live, fmt, button, menu, card, kv, form, saveBar, tabs, breadcrumb, pageHeader, notice, statusDot, table, chipList, copyButton, ago, dataList, loading, errorNotice, isAbort, keepFocus, setBusy, toast } from '../kit.js';
import { getPrinterPanels } from '../registry.js';
import { usageCard } from '../usage.js';
import { checked, created, throwRest } from './security-users.js';
import {
  CONNECTIONS, HEALTHS, carrierComputers, checkNow, connectionFields, connectionTest, controlText, deletePrinter, deviceFields, deviceText, flat, groupField, groupPath, healthTone, languageName, mediaFields, mediaOf, mediaText, nested, poolFields, printerControls,
  printerGroups, printerOptions, printerPath, printerStatus, printerTone, reasonText, redirectText, settingsRows, sourceFields, tagsField,
} from './printers-common.js';
import { canTest, printTest } from './printers-test.js';

/** Leere Vorlagen: Ein Formular braucht jedes Feld, die API lässt leere weg. */
const NO_SETTINGS = { darkness: null, speedIps: null, printMode: null, topShiftMm: null, leftShiftMm: null, rotate180: null, media: null };
const NO_MEDIA = { name: null, widthMm: null, lengthMm: null, media: null, method: null };

export default {
  id: 'printers.detail', parent: 'printers.list', route: '/drucker/:id',
  async render(el, ctx) {
    const url = '/printers/' + seg(ctx.params.id);
    let [printer, options] = await Promise.all([api.get(url, { signal: ctx.signal }), printerOptions()]);
    const manage = printer.rights.includes('manage');
    ctx.title(printer.name);
    /** Kommt gerade vom Hinzufügen: Dann bietet die Seite das Testetikett an, bis eines gedruckt ist. */
    let fresh = !!ctx.query.neu;

    const head = h('div');
    const banner = h('div', { class: 'stack printer-notices' });
    const state = h('div', { class: 'stack' });
    const redraw = () => keepFocus(head, drawHead, document.getElementById('main'));
    const settings = manage ? settingsPanel() : null;

    /** Übernimmt einen Stand vom Server. */
    function apply(next, keep = false) {
      printer = next;
      redraw();
      drawState();
      settings?.apply(next, keep);
    }

    function drawHead() {
      const p = printer;
      const control = printerControls(p, (x) => apply(x, true));
      const main = control.filter(c => c.id === 'hold' || c.id === 'resume');
      const more = control.filter(c => !main.includes(c));
      if (can('printers.manage') && manage) more.push(null, { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: remove });
      const moreButton = more.length ? button({ icon: 'more', title: 'ui.table.moreActions', focus: 'more', attrs: { 'aria-haspopup': 'menu' }, onClick: () => menu(moreButton, more) }) : null;
      replace(head, breadcrumb([{ text: t('ui.nav.printers'), href: ctx.listHref('/drucker') }, { text: p.name }]),
        pageHeader({
          title: p.name, icon: p.connection === 'group' ? 'layers' : 'printer',
          subtitle: h('span', { class: 'row' }, printerStatus(p), [p.location, p.group?.name].filter(Boolean).map(x => h('span', { class: 'muted' }, x)), p.tags.length ? chipList(p.tags, { max: 6 }) : null),
          actions: [canTest(p) && { label: 'printing.test.print', icon: 'print', focus: 'test', onClick: () => test() }, p.enabled && { label: 'printers.check', icon: 'refresh', focus: 'check', onClick: check }, ...main.map(c => ({ ...c, focus: 'hold' })), moreButton].filter(Boolean),
        }));
      const why = (key) => [t(key), controlText({ by: p.controlledBy, at: p.controlledAt, comment: p.controlReason })].filter(Boolean).join(' ');
      const action = (id) => { const c = control.find(x => x.id === id); return c && { label: c.label, onClick: c.onClick }; };
      replace(banner,
        fresh && canTest(p) ? notice('success', t('printing.test.added'), { label: 'printing.test.print', icon: 'print', onClick: () => test() }) : null,
        !p.enabled ? notice('info', t('printers.notice.disabled')) : null,
        p.redirected ? notice('info', h('span', {}, p.redirectTo ? h('a', { href: printerPath(p.redirectTo.id) }, redirectText(p)) : redirectText(p), '. ', why('printers.notice.redirected')), action('endRedirect')) : null,
        p.held ? notice('warning', why('printers.notice.held'), action('resume')) : null);
    }

    const used = usageCard(ctx, '/printers', [printer.id]);
    function drawState() {
      const p = printer;
      const s = p.status;
      const reasons = p.enabled ? s.reasons : [];
      const pool = p.connection === 'group';
      const technical = (x) => h('span', { class: 'mono' }, x);
      replace(state, h('div', { class: 'grid-2' }, h('div', {},
        card({ title: t('printers.field.status'), className: 'printer-state tone-' + printerTone(p), body: [
          h('div', { class: 'printer-state-main' }, statusDot(printerTone(p), t(p.enabled ? 'printers.health.' + s.health : 'printers.health.disabled')), s.since && p.enabled ? h('span', { class: 'muted small' }, t('printers.since', { at: fmt.dateTime(s.since) })) : null),
          reasons.length ? h('ul', { class: 'reasons' }, reasons.map(r => h('li', {}, reasonText(r)))) : null,
          kv([
            p.enabled && [t('printers.field.checkedAt'), s.checkedAt ? h('span', { class: 'row' }, ago(s.checkedAt), s.origin ? h('span', { class: 'muted small' }, t('printers.origin.' + s.origin)) : null) : t('printers.never')],
            s.detail && p.enabled ? [t('printers.field.detail'), h('span', { class: 'mono' }, s.detail)] : null,
            !p.reportsStatus && p.enabled ? [t('printers.field.reports'), t('printers.reportsNot')] : null,
          ].filter(Boolean), { skipEmpty: true }),
        ] }),
        pool ? card({ title: t('printers.field.members'), body: [table({
          filter: false, label: t('printers.field.members'), rows: p.members, key: 'id', onRowClick: (m) => ctx.navigate(printerPath(m.id)),
          columns: [
            { key: 'name', label: 'printers.field.name', sortable: false, render: (m) => h('span', { class: 'row' }, m.name, m.held ? h('span', { class: 'chip chip-warning' }, t('printers.held')) : null) },
            { key: 'health', label: 'printers.field.status', sortable: false, render: (m) => statusDot(m.enabled ? healthTone(m.health) : 'off', t('printers.health.' + (m.enabled ? m.health : 'disabled'))) },
          ],
        }), p.hidden.members ? h('p', { class: 'muted small' }, hiddenText(p.hidden.members)) : null] }) : null,
        card({ title: t('printers.settings.title'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, p.settingsSource === 'profile' && p.printProfile ? [t('printers.source.profile') + ': ', h('a', { href: '#/drucker/profile/' + seg(p.printProfile.id) }, p.printProfile.name)] : t('printers.source.' + p.settingsSource)),
          p.settingsSource === 'label' ? h('p', { class: 'muted small' }, t('printers.source.labelHelp')) : settingsRows(p.effectiveSettings).length ? kv(settingsRows(p.effectiveSettings)) : h('p', { class: 'muted small' }, t('printers.settings.none'))) }), used),
        card({ title: t('printers.device'), body: kv([
          [t('printers.field.connection'), t('printers.connection.' + p.connection)],
          p.viaComputer ? [t('printers.field.via'), p.computer ? h('span', {}, h('a', { href: '#/computer/' + seg(p.computer.id) }, p.computer.name), p.site ? h('span', { class: 'muted' }, ' · ', p.site.name) : null) : t('printers.via.hidden')] : null,
          pool ? [t('printers.field.groupMode'), t('printers.groupMode.' + p.groupMode)] : [t('printers.field.address'), h('span', { class: 'row' }, technical(p.address), copyButton(p.address))],
          [t('printers.field.device'), deviceText(p)],
          [t('printers.field.language'), [languageName(options, p.language), options.deviceProfiles.find(d => d.id === p.deviceProfile)?.name].filter(Boolean).join(' · ')],
          [t('printers.field.dpi'), t('printers.dpi', { dpi: p.dpi })],
          p.heads > 1 ? [t('printers.field.heads'), t('printers.headsOf', { count: p.heads, width: fmt.number(p.headWidthMm) })] : null,
          [t('printers.loaded.title'), mediaText(p.loadedMedia)],
          [t('printers.field.fonts'), p.fonts.join(', ')],
          [t('printers.field.group'), p.group?.name || t('printers.noGroup')], [t('printers.field.location'), p.location], [t('printers.field.description'), p.description],
          p.memberOf.length + p.hidden.memberOf ? [t('printers.field.memberOf'), links(p.memberOf, p.hidden.memberOf)] : null,
          p.redirectedFrom.length + p.hidden.redirectedFrom ? [t('printers.field.redirectedFrom'), links(p.redirectedFrom, p.hidden.redirectedFrom)] : null,
        ].filter(Boolean), { skipEmpty: true }) }),
      ), h('p', { class: 'muted small' }, t('printers.createdLine', { created: created(printer.createdAt, printer.createdBy), updated: created(printer.updatedAt, printer.updatedBy) })));
    }

    async function test() {
      try { if (await printTest(printer) && fresh) { fresh = false; drawHead(); } } catch (e) { toast(e); }
    }

    async function check() {
      const b = /** @type {HTMLButtonElement|null} */ (head.querySelector('[data-focus=check]'));
      setBusy(b, true);
      try { apply(await checkNow(printer), true); } catch (e) { if (!isAbort(e)) toast(e); } finally { setBusy(b, false); }
    }

    async function remove() {
      try { if (!await deletePrinter(printer)) return; ctx.guard(() => false); ctx.navigate(ctx.listHref('/drucker')); } catch (e) { toast(e); }
    }

    /** Verlauf der Zustände. */
    function historyPanel(panel) {
      const list = dataList({
        id: 'printers.history', ctx: Object.create(ctx, { query: { value: {} }, setQuery: { value: () => {} } }), path: url + '/history', sort: '-at', search: false, label: t('printers.history'),
        columns: [
          { key: 'at', label: 'printers.field.at', primary: true, sort: true, sortDesc: true, width: 175, format: 'dateTimeSeconds' },
          { key: 'to', label: 'printers.field.status', width: 150, render: (c) => statusDot(healthTone(c.to), t('printers.health.' + c.to)) },
          { key: 'reasons', label: 'printers.field.reasons', minWidth: 200, render: (c) => c.reasons.map(reasonText).join(' · '), hideBelow: 560, under: (c) => c.reasons.map(reasonText).join(' · ') },
          { key: 'from', label: 'printers.field.before', width: 150, hideBelow: 800, render: (c) => t('printers.health.' + c.from) },
          { key: 'detail', label: 'printers.field.detail', width: 200, mono: true, hideBelow: 1000 },
          { key: 'origin', label: 'printers.field.origin', width: 170, hidden: true, render: (c) => (c.origin ? t('printers.origin.' + c.origin) : null) },
        ],
        filters: [
          { name: 'at', type: 'period', label: 'printers.field.at', pinned: true },
          { name: 'to', type: 'multi', label: 'printers.field.status', pinned: true, options: HEALTHS.map(x => ({ value: x, label: 'printers.health.' + x })) },
        ],
        empty: { icon: 'history', title: t('printers.historyEmpty'), text: t('printers.historyHelp') },
      });
      panel.append(list);
      return list;
    }

    function settingsPanel() {
      const box = h('div', { class: 'stack' });
      let f = null;
      let sync = null;
      let bar = null;
      const values = (p) => ({
        ...p, computerId: p.computer?.id ?? null, groupId: p.group?.id ?? null, printProfileId: p.printProfile?.id ?? null, memberIds: p.members.map(m => m.id),
        ...flat('settings', { ...NO_SETTINGS, ...p.settings }), ...flat('loadedMedia', { ...NO_MEDIA, ...p.loadedMedia }),
      });
      async function build() {
        replace(box, loading());
        const pool = printer.connection === 'group';
        const [groups, profiles, others, computers] = await Promise.all([printerGroups(ctx.signal), api.all('/printer-profiles', { query: { sort: 'name' }, signal: ctx.signal }), pool ? api.all('/printers', { query: { sort: 'name' }, signal: ctx.signal }) : [], pool ? [] : carrierComputers(ctx.signal, printer.computer)]);
        // Die Verbindung und das Gerät ändert nur, wer Drucker verwaltet; die Gruppe nur, wer Gruppen verwaltet.
        const locked = !can('printers.manage');
        const lock = { locked, lockedHint: 'printers.lockedHint' };
        const known = groups.some(g => g.id === printer.group?.id);
        const connection = connectionFields({ options, locked, computers, connections: pool ? ['group'] : CONNECTIONS.filter(c => c !== 'group' && (c !== 'file' || printer.connection === 'file')) });
        const place = groupField(groups, 'manage', { locked: !can('printers.manageGroups') });
        if (printer.group && !place.options.some(x => x.value === printer.group.id)) place.options.unshift({ value: printer.group.id, text: known ? groupPath(groups.find(g => g.id === printer.group.id)) : printer.group.name });
        f = form({
          columns: 2, values: values(printer), onChange: () => { sync?.(); bar.update(); },
          fields: [
            { type: 'heading', label: 'printers.section.general' },
            { name: 'name', type: 'text', label: 'printers.field.name', maxLength: 100, ...lock }, place,
            { name: 'location', type: 'text', label: 'printers.field.location', maxLength: 200, optional: true }, { name: 'description', type: 'textarea', rows: 2, label: 'printers.field.description', maxLength: 1000, optional: true, wide: true }, tagsField(),
            { name: 'enabled', type: 'bool', label: 'printers.field.enabled', help: 'printers.enabledHelp', wide: true },
            { type: 'heading', label: pool ? 'printers.connection.group' : 'printers.section.connection' },
            ...(pool ? [] : connection.fields), ...(pool ? poolFields(others, { id: printer.id, locked }) : deviceFields(locked)),
            { type: 'heading', label: 'printers.settings.title', help: 'printers.settings.intro' },
            ...sourceFields(profiles),
            ...(pool ? [] : [{ type: 'heading', label: 'printers.loaded.title', help: 'printers.loaded.help' }, ...mediaFields()]),
          ].map(x => (pool && x.visibleIf && (x.name === 'groupMode' || x.name === 'memberIds') ? { ...x, visibleIf: undefined } : x)),
        });
        bar = saveBar({
          ctx, isDirty: f.isDirty, onReset: () => { f.reset(); sync?.(true); }, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
          onSave: async () => {
            if (!checked(f, reveal)) return;
            const all = f.getValues().values;
            const changes = Object.keys(f.changes());
            const body = {};
            for (const name of changes) if (!name.includes('.')) body[name] = all[name];
            // Einstellungen und Material nimmt die API nur als Ganzes
            const groups_ = nested(all);
            if (changes.some(n => n.startsWith('settings.'))) body.settings = groups_.settings;
            if (changes.some(n => n.startsWith('loadedMedia.'))) body.loadedMedia = mediaOf(groups_.loadedMedia);
            // die Familie gehört zur Sprache: Ohne sie setzte der Server sie zurück
            if (body.language) body.deviceProfile = all.deviceProfile;
            const sent = f.raw();
            try { const next = await api.patch(url, body, { version: printer.version }); f.settle(sent); apply(next, true); toast(t('ui.common.saved'), 'success'); } catch (e) { throwRest(f, e, reveal); }
          },
        });
        if (!pool) sync = connection.attach(f);
        const test = pool || locked ? null : connectionTest(f);
        if (test) f.input('dpi').closest('.field').after(test);
        f.markSaved();
        bar.update();
        replace(box, card({ body: f }), bar);
      }
      const reveal = () => { if (panels.get('settings').hidden) { tabBar.select('settings'); show('settings'); } };
      return {
        box, open: build,
        apply(next, keep) {
          if (!f) return;
          if (keep) f.rebase(values(next)); else f.markSaved(values(next));
          sync?.(true);
          bar.update();
        },
        busy: () => !!f?.isDirty(), outdated: () => bar.outdated(),
      };
    }

    // ----- Reiter -----
    const panels = new Map();
    const own = getPrinterPanels().filter(x => can(x.permission) && (!x.right || printer.rights.includes(x.right)) && (!x.visible || x.visible(printer)));
    const items = [
      { id: 'status', label: 'printers.field.status', icon: 'printer', order: 10, box: state }, { id: 'history', label: 'printers.history', icon: 'history', order: 80, box: h('div'), open: (box) => { historyPanel(box); } },
      ...(settings ? [{ id: 'settings', label: 'printers.section.settings', icon: 'settings', order: 90, box: settings.box, open: settings.open }] : []),
      ...own.map(x => ({ id: x.id, label: x.label, icon: x.icon, order: x.order ?? 50, box: h('div'), open: (box) => x.render(box, ctx, printer) })),
    ].sort((a, b) => a.order - b.order);
    for (const item of items) panels.set(item.id, Object.assign(item.box, { open: async () => {
      if (item.opened) return;
      item.opened = true;
      try { await item.open?.(item.box); } catch (e) { item.opened = false; if (!isAbort(e)) replace(item.box, errorNotice(e, () => panels.get(item.id).open())); }
    } }));
    const show = (id) => { for (const [k, p] of panels) p.hidden = k !== id; ctx.setQuery({ tab: id === 'status' ? null : id }); panels.get(id).open(); };
    const start = panels.has(ctx.query.tab) ? ctx.query.tab : 'status';
    const tabBar = tabs({ items: items.map(({ id, label, icon: i }) => ({ id, label, icon: i })), active: start, label: printer.name, onChange: show });
    ctx.onQuery((q) => { const id = panels.has(q.tab) ? q.tab : 'status'; tabBar.select(id); show(id); });

    const refresh = async () => {
      try {
        const next = await api.get(url, { signal: ctx.signal, background: true });
        const changed = next.version !== printer.version;
        if (changed && !settings?.busy()) { apply(next); return; }
        // Eingaben bleiben stehen: Der Zustand ändert sich auch, ohne dass jemand den Drucker bearbeitet hat
        if (changed) settings.outdated();
        printer = changed ? { ...next, version: printer.version } : next;
        redraw();
        drawState();
      } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    };
    ctx.onDispose(live.on('printers', (d) => { if (!d || d.id === printer.id || printer.members.some(m => m.id === d.id)) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    drawHead();
    drawState();
    el.append(head, banner, tabBar, ...panels.values());
    show(start);
  },
};

const hiddenText = (count) => t('printers.hidden', { count });
const links = (list, hidden) => h('span', { class: 'chips' }, list.map(x => h('a', { href: printerPath(x.id) }, x.name)), hidden ? h('span', { class: 'muted' }, hiddenText(hidden)) : null);
