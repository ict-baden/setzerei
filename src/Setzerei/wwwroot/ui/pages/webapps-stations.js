// SPDX-License-Identifier: MIT
// Arbeitsplätze: gemeinsam benutzte Geräte, an denen sich Bediener mit Kurzcode oder Ausweis anmelden.

import { t, h, replace, ago, api, breadcrumb, card, confirm, copyButton, dataList, dialog, fmt, form, isAbort, keepFocus, kv, live, notice, pageHeader, registerSearch, saveBar, seg, statusDot, toast, button } from '../kit.js';
import { moved } from '../webapps-input.js';
import { checked, throwRest } from './security-users.js';
import { chosenList, pickPrinters, stationHref } from './webapps-common.js';

registerSearch({
  id: 'webapps.stations', order: 26, label: 'webapps.nav.stations', icon: 'monitor', permission: 'webapps.stations',
  search: async (q, signal) => (await api.get('/webapps/stations', { query: { q, limit: 5 }, signal, background: true })).items.map(s => ({ title: s.name, sub: s.description, href: stationHref(s.id) })),
});

const stationState = (s) => (!s.enabled ? statusDot('off', t('webapps.stations.off')) : s.lockedUntil ? statusDot('warning', t('webapps.stations.locked')) : s.paired ? statusDot('good', t('webapps.stations.paired')) : statusDot('warning', t('webapps.stations.unpaired')));

/** Auswahl der Drucker eines Arbeitsplatzes als Feld für form(); der erste ist vorausgewählt. */
const printersControl = (known) => ({ id, value, changed, disabled }) => {
  let ids = [...(value || [])];
  let off = disabled;
  const root = /** @type {any} */ (h('div', { class: 'stack', id, tabindex: '-1' }));
  const set = (next) => { ids = next; draw(); changed(); };
  function draw() {
    keepFocus(root, () => replace(root, chosenList({
      editable: !off, empty: t('webapps.stations.noPrinters'), onRemove: (x) => set(ids.filter(y => y !== x)),
      items: ids.map((x, i) => ({ id: x, name: known.get(x) || t('webapps.hiddenName'), icon: 'printer', sub: i === 0 && ids.length > 1 ? t('webapps.printers.first') : undefined, extra: i > 0 && !off ? button({ label: 'webapps.stations.makeFirst', size: 'small', kind: 'quiet', focus: 'first:' + x, onClick: () => set(moved(ids, i, 0)) }) : null })),
    }), off ? null : h('div', {}, button({ label: 'webapps.printers.add', icon: 'plus', size: 'small', focus: 'add', onClick: async () => { try { const more = await pickPrinters(ids); if (more?.length) { for (const p of more) known.set(p.id, p.name); set([...ids, ...more.map(p => p.id)]); } } catch (e) { toast(e); } } }))));
  }
  root.getValue = () => [...ids];
  root.setValue = (v) => { ids = [...(v || [])]; draw(); };
  root.setDisabled = (b) => { off = b; draw(); };
  draw();
  return root;
};

const values = (s) => ({
  name: s.name, description: s.description, enabled: s.enabled, printerIds: s.printers.map(p => p.id), everyApp: !s.apps, appIds: s.apps?.map(a => a.id) || [], codeSignIn: s.codeSignIn, passwordSignIn: s.passwordSignIn, managementSignIn: s.managementSignIn, idleSeconds: s.idleSeconds, signOutAfterPrint: s.signOutAfterPrint,
});

const fields = (known, apps, all) => [
  { name: 'name', type: 'text', label: 'webapps.field.name', maxLength: 100, help: 'webapps.stations.nameHelp', example: t('webapps.stations.nameExample') },
  { name: 'description', type: 'text', label: 'webapps.stations.description', maxLength: 500, optional: true, hideOptional: true },
  { name: 'printerIds', type: 'custom', wide: true, label: 'webapps.stations.printers', help: 'webapps.stations.printersHelp', default: [], control: printersControl(known) },
  ...(all ? [
    { type: 'heading', label: 'webapps.stations.signInTitle' },
    { name: 'codeSignIn', type: 'bool', label: 'webapps.stations.codeSignIn', help: 'webapps.stations.codeSignInHelp' }, { name: 'passwordSignIn', type: 'bool', label: 'webapps.stations.passwordSignIn', help: 'webapps.stations.passwordSignInHelp' },
    { name: 'managementSignIn', type: 'bool', wide: true, label: 'webapps.stations.managementSignIn', help: 'webapps.stations.managementSignInHelp' },
    { name: 'idleSeconds', type: 'int', label: 'webapps.stations.idleSeconds', help: 'webapps.stations.idleSecondsHelp', min: 30, max: 3600, unit: t('common.unit.seconds') }, { name: 'signOutAfterPrint', type: 'bool', label: 'webapps.stations.signOutAfterPrint', help: 'webapps.stations.signOutAfterPrintHelp' },
    { type: 'heading', label: 'webapps.stations.appsTitle' },
    { name: 'everyApp', type: 'bool', wide: true, label: 'webapps.stations.everyApp', help: 'webapps.stations.everyAppHelp' },
    { name: 'appIds', type: 'multi', scroll: true, wide: true, label: 'webapps.stations.apps', options: apps.map(a => ({ value: a.id, text: a.name })), optional: true, hideOptional: true, visibleIf: (v) => !v.everyApp, textOf: (id) => apps.find(a => a.id === id)?.name || t('webapps.goneName') },
    { type: 'heading', label: 'webapps.stations.stateTitle' },
    { name: 'enabled', type: 'bool', wide: true, label: 'webapps.stations.enabled', help: 'webapps.stations.enabledHelp' },
  ] : []),
];

/** Eingaben, wie sie der Server erwartet. */
function toInput({ everyApp, appIds, ...rest }, all) {
  if (everyApp === undefined && appIds === undefined) return rest;
  return { ...rest, appIds: all.everyApp ? null : all.appIds || [] };
}

async function createStation(open) {
  const f = form({ fields: fields(new Map(), [], false) });
  const made = await dialog({
    title: t('webapps.stations.create'), icon: 'monitor', body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('webapps.stations.createText')), f),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await api.post('/webapps/stations', v.values); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
  if (made) open(made.id);
}

const list = {
  id: 'webapps.stations', route: '/arbeitsplaetze', nav: { section: 'print', label: 'webapps.nav.stations', icon: 'monitor', order: 50, permission: 'webapps.stations' },
  render(el, ctx) {
    const create = () => createStation((id) => ctx.navigate(stationHref(id)));
    const stations = dataList({
      id: 'webapps.stations', ctx, path: '/webapps/stations', live: 'webapps.stations', sort: 'name', href: (s) => stationHref(s.id), label: t('webapps.nav.stations'),
      columns: [
        { key: 'name', label: 'webapps.field.name', primary: true, sort: true, minWidth: 180, render: (s) => h('span', { class: 'person-text' }, h('span', { class: 'person-name' }, s.name), s.description ? h('span', { class: 'person-detail' }, s.description) : null) },
        { key: 'state', label: 'webapps.field.state', width: 190, hideBelow: 520, render: stationState, under: stationState },
        { key: 'printers', label: 'ui.nav.printers', width: 240, hideBelow: 760, render: (s) => s.printers.map(p => p.name || t('webapps.hiddenName')).join(', ') },
        { key: 'lastSeenAt', label: 'webapps.stations.lastSeen', width: 160, sort: true, sortDesc: true, hideBelow: 900, render: (s) => ago(s.lastSeenAt) },
      ],
      filters: [{ name: 'paired', type: 'select', label: 'webapps.stations.device', pinned: true, options: [{ value: 'yes', label: 'webapps.stations.paired' }, { value: 'no', label: 'webapps.stations.unpaired' }] }],
      empty: { icon: 'monitor', title: t('webapps.stations.empty'), text: t('webapps.stations.intro'), actions: [{ label: 'webapps.stations.create', icon: 'plus', kind: 'primary', onClick: create }] },
    });
    ctx.onQuery(stations.applyQuery);
    el.append(pageHeader({ title: t('webapps.nav.stations'), subtitle: t('webapps.stations.intro'), actions: [{ label: 'webapps.stations.create', icon: 'plus', kind: 'primary', onClick: create }] }), stations);
  },
};

const detail = {
  id: 'webapps.station', parent: 'webapps.stations', route: '/arbeitsplaetze/:id', permission: 'webapps.stations', narrow: true,
  async render(el, ctx) {
    const url = '/webapps/stations/' + seg(ctx.params.id);
    let [station, apps] = await Promise.all([api.get(url, { signal: ctx.signal }), api.all('/webapps', { query: { sort: 'name' }, signal: ctx.signal })]);
    const known = new Map(station.printers.filter(p => p.name).map(p => [p.id, p.name]));
    ctx.title(station.name);
    const f = form({ columns: 2, values: values(station), fields: fields(known, apps, true), onChange: () => bar.update() });
    let saving = null;
    const bar = saveBar({
      ctx, isDirty: f.isDirty, onReset: f.reset, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
      onSave: async () => {
        if (!checked(f, () => {})) return;
        const sent = f.raw();
        try {
          saving = api.patch(url, toInput(f.changes(), sent), { version: station.version });
          const next = await saving;
          f.settle(sent);
          apply(next, true);
          toast(t('ui.common.saved'), 'success');
        } catch (e) { throwRest(f, e); }
      },
    });
    const head = h('div');
    const device = h('div');
    function apply(next, keep = false) {
      station = next;
      if (keep) f.rebase(values(next)); else f.markSaved(values(next));
      ctx.title(station.name);
      bar.update();
      draw();
    }
    function draw() {
      keepFocus(head, () => replace(head, breadcrumb([{ text: t('webapps.nav.stations'), href: ctx.listHref('/arbeitsplaetze') }, { text: station.name }]),
        pageHeader({ title: station.name, icon: 'monitor', subtitle: h('span', { class: 'row' }, stationState(station), station.description), actions: [{ label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: remove }] })), document.getElementById('main'));
      keepFocus(device, () => replace(device, card({ title: t('webapps.stations.device'), body: h('div', { class: 'stack' },
        station.lockedUntil ? notice('warning', t('webapps.stations.lockedText', { time: fmt.dateTimeShort(station.lockedUntil) }), { label: 'webapps.stations.unlock', icon: 'unlock', focus: 'unlock', onClick: unlock }) : null, h('p', { class: 'muted' }, t(station.paired ? 'webapps.stations.deviceText' : 'webapps.stations.deviceNone')),
        station.paired ? kv([[t('webapps.stations.client'), station.pairedClient], [t('webapps.stations.pairedAt'), station.pairedAt ? fmt.dateTime(station.pairedAt) : null], [t('webapps.stations.lastSeen'), station.lastSeenAt ? ago(station.lastSeenAt) : null], [t('webapps.stations.address'), station.lastAddress]], { skipEmpty: true }) : null,
        h('div', { class: 'row' }, button({ label: station.paired ? 'webapps.stations.pairAgain' : 'webapps.stations.pair', icon: 'monitor', kind: station.paired ? undefined : 'primary', focus: 'pair', disabled: !station.enabled, onClick: pair }), station.paired ? button({ label: 'webapps.stations.unpair', icon: 'chain', focus: 'unpair', onClick: unpair }) : null)) })));
    }
    let pairing = null;
    async function pair() {
      if (station.paired && !await confirm({ title: t('webapps.stations.pairAgain'), text: t('webapps.stations.pairAgainText', { name: station.name }), confirmLabel: 'webapps.stations.pairAgain' })) return;
      try {
        const { code, expiresAt } = await api.post(url + '/pairing');
        const address = location.origin + location.pathname + '#/arbeitsplatz';
        pairing = dialog({
          title: t('webapps.stations.pairTitle', { name: station.name }), icon: 'monitor', isDirty: () => false,
          body: h('div', { class: 'stack' }, h('ol', { class: 'pair-steps' }, h('li', {}, t('webapps.stations.pairStep1'), h('div', { class: 'secret-box' }, h('code', { class: 'mono' }, address), copyButton(address))), h('li', {}, t('webapps.stations.pairStep2'), h('div', { class: 'device-code mono' }, code))),
            h('p', { class: 'muted small', role: 'status' }, t('webapps.stations.pairWait', { time: fmt.time(expiresAt) })), /^https?:\/\/(localhost|127\.)/.test(address) ? notice('info', t('webapps.stations.pairLocal')) : null),
          actions: [{ label: 'ui.common.close', submit: true, value: null }],
        });
        await pairing.closed;
        pairing = null;
      } catch (e) { toast(e); }
    }
    async function unlock() {
      try { station = await api.post(url + '/unlock'); draw(); toast(t('webapps.stations.unlockedDone'), 'success'); } catch (e) { toast(e); }
    }
    async function unpair() {
      if (!await confirm({ title: t('webapps.stations.unpair'), text: t('webapps.stations.unpairText', { name: station.name }), confirmLabel: 'webapps.stations.unpair', danger: true })) return;
      try { apply(await api.del(url + '/pairing'), true); toast(t('webapps.stations.unpairedDone'), 'success'); } catch (e) { toast(e); }
    }
    async function remove() {
      if (!await confirm({ title: t('webapps.stations.delete'), text: t('webapps.stations.deleteText', { name: station.name }), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await api.del(url, { version: station.version }); ctx.guard(() => false); toast(t('webapps.stations.deleted', { name: station.name }), 'success'); ctx.navigate(ctx.listHref('/arbeitsplaetze')); } catch (e) { toast(e); }
    }
    const refresh = async () => {
      await saving?.catch(() => null); // Fehler zeigt das Speichern selbst
      try {
        const next = await api.get(url, { signal: ctx.signal, background: true });
        if (pairing && next.paired && next.pairedAt !== station.pairedAt) { pairing.close(null); toast(t('webapps.stations.pairedDone', { name: next.name }), 'success'); }
        if (next.version === station.version) { station = next; draw(); return; }
        if (f.isDirty()) bar.outdated(); else apply(next);
      } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    };
    ctx.onDispose(live.on('webapps.stations', (d) => { if (d?.id === station.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    draw();
    el.append(head, h('div', { class: 'aside-cards' }, device, card({ title: t('webapps.stations.settings'), body: f })), bar);
  },
};

export default [list, detail];
