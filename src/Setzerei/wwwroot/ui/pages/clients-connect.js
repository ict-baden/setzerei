// SPDX-License-Identifier: MIT
// „Mit Programmen verbinden“: Zugang für ein Gerät anlegen, die Ablage als Laufwerk einbinden, und was der Server dabei abgelehnt hat.

import { t, h, replace, add, api, ago, button, can, card, confirm, copyButton, dataList, errorText, fmt, form, isAbort, keepFocus, live, notice, pageHeader, person, registerCommand, seg, table, tabs, toast } from '../kit.js';
import { fileHref } from '../library.js';
import { SYSTEMS, driveAddress, kdeAddress, systemOf } from '../drive.js';
import { checkIn } from './library-actions.js';

const SYSTEM_NAMES = { windows: 'Windows', mac: 'macOS', linux: 'Linux' };
const STEPS = { windows: 4, mac: 3, linux: 2 };

const secret = (value, name) => h('div', { class: 'secret-box' }, h('code', { class: 'mono', dataset: { secret: name } }, value), copyButton(value));
const labelled = (label, value, name) => h('div', {}, h('div', { class: 'field-label' }, t(label)), secret(value, name));
const revokeQuestion = (rows) => ({ title: t('security.device.revoke'), text: t('security.device.revokeText', { count: rows.length }), confirmLabel: 'security.device.revoke', danger: true });

const deviceColumns = () => [
  { key: 'name', label: 'clients.device.name', primary: true, minWidth: 150 },
  { key: 'lastUsedAt', label: 'clients.device.lastUsed', width: 170, render: (d) => (d.lastUsedAt ? ago(d.lastUsedAt) : h('span', { class: 'muted' }, t('security.device.neverUsed'))) },
  { key: 'address', label: 'security.session.address', mono: true, width: 150, hideBelow: 760 },
  { key: 'expiresAt', label: 'security.session.expires', width: 130, hideBelow: 560, render: (d) => fmt.date(d.expiresAt) },
];

/**
 * Liste der Geräte einer Person mit „Zugang entziehen“.
 * @param {object} ctx
 * @param {{path: string, remove: (d: object) => string, topic: string}} o
 */
export function deviceTable(ctx, o) {
  const view = table({
    label: t('clients.device.own'), filter: false, rows: [], empty: { icon: 'monitor', title: t('clients.device.none') }, columns: deviceColumns(),
    rowActions: [{ id: 'revoke', label: 'security.device.revoke', icon: 'logout', danger: true, onClick: async (d) => {
      if (!await confirm(revokeQuestion([d]))) return;
      try { await api.del(o.remove(d)); toast(t('security.device.revoked', { count: 1 }), 'success'); load(); } catch (e) { toast(e); }
    } }],
  });
  const load = async () => { try { view.update((await api.get(o.path, { signal: ctx.signal, background: true })).items); } catch (e) { if (!isAbort(e)) toast(e); } };
  view.load = load;
  load();
  ctx.onDispose(live.on(o.topic, load));
  return view;
}

/** Karte mit Nummer: ein Schritt der Anleitung. */
const step = (number, title, body) => card({ title: h('span', { class: 'row step-title' }, h('span', { class: 'wiz-n', 'aria-hidden': 'true' }, String(number)), h('span', {}, h('span', { class: 'sr-only' }, t('clients.connect.step', { number }) + ': '), t(title))), body: h('div', { class: 'stack' }, body) });

const connect = {
  id: 'clients.connect', route: '/verbinden', nav: { section: 'templates', label: 'clients.connect.title', icon: 'network', order: 50, permission: 'client.connect' }, narrow: true,
  async render(el, ctx) {
    ctx.title(t('clients.connect.title'));
    let drive = await api.get('/me/drive', { signal: ctx.signal });

    // ----- Was Aufmerksamkeit braucht -----
    const waiting = h('div');
    const refused = h('div');
    function drawTrouble() {
      const { waiting: files, refusals } = drive.status;
      replace(waiting, files.length ? card({ title: t('clients.waiting.title'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('clients.waiting.text')), h('ul', { class: 'feed' }, files.map(f => h('li', {},
        h('span', { class: 'feed-text' }, h('a', { href: fileHref(f.id) }, f.path), ' ', h('span', { class: 'muted small' }, ago(f.savedAt), f.open ? [' · ', t('clients.waiting.open')] : null)),
        button({ label: 'library.action.checkIn', icon: 'upload', size: 'small', focus: 'in:' + f.id, onClick: async () => { try { if (await checkIn(await api.get('/library/files/' + seg(f.id)))) await reload(); } catch (e) { toast(e); } } }))))) }) : null);
      replace(refused, refusals.length ? card({
        title: t('clients.refused.title'), actions: [{ label: 'clients.refused.clear', icon: 'check', onClick: async () => { try { await api.del('/me/drive/refusals'); await reload(); } catch (e) { toast(e); } } }],
        body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('clients.refused.text')), h('ul', { class: 'feed' }, refusals.map(r => h('li', { class: 'refusal' },
          h('span', { class: 'feed-text' }, h('strong', {}, t('clients.refused.action.' + r.action)), ' ', h('span', { class: 'path' }, r.path), h('span', { class: 'refusal-why' }, errorText(r.error))),
          h('span', { class: 'muted small' }, r.device, ' · ', ago(r.at)))))),
      }) : null);
    }
    const reload = async () => { try { drive = await api.get('/me/drive', { signal: ctx.signal, background: true }); keepFocus(el, drawTrouble); } catch (e) { if (!isAbort(e)) toast(e); } };
    ctx.onDispose(live.on('drive', reload));
    ctx.onDispose(live.on('library', reload));
    ctx.onDispose(live.onResync(reload));
    drawTrouble();

    // ----- Schritt 1: Zugang -----
    const usable = drive.status.enabled && drive.status.allowed;
    const devices = deviceTable(ctx, { path: '/me/devices', remove: (d) => '/me/devices/' + seg(d.id), topic: 'me' });
    const access = h('div', { 'aria-live': 'polite' });
    function askName() {
      const f = form({ fields: [{ name: 'name', type: 'text', label: 'clients.device.name', example: t('clients.device.nameExample'), help: 'clients.device.nameHelp', maxLength: 100, width: 'medium' }] });
      const submit = button({ label: 'clients.device.create', icon: 'key', kind: 'primary', type: 'submit', disabled: !usable });
      const box = h('form', { class: 'stack', novalidate: true }, f, h('div', {}, submit));
      box.addEventListener('submit', async (e) => {
        e.preventDefault();
        const v = f.getValues();
        if (!v.ok) return;
        try {
          const made = await api.post('/me/devices', v.values);
          replace(access, h('div', { class: 'stack' }, notice('success', [h('strong', {}, t('clients.device.created', { name: made.device.name })), h('div', {}, t('clients.device.once'))]),
            labelled('clients.device.userName', made.userName, 'device-user'), labelled('clients.device.password', made.key, 'device'), h('div', {}, button({ label: 'clients.device.another', icon: 'plus', size: 'small', kind: 'quiet', onClick: () => askName().focusFirst() }))));
          devices.load();
        } catch (err) { const rest = f.setErrors(err); if (rest.length || !Object.keys(err.fields || {}).length) toast(err); }
      });
      replace(access, box);
      return f;
    }
    askName();

    // ----- Schritt 2: Laufwerk -----
    const how = h('div', { class: 'stack' });
    function drawSystem(system) {
      replace(how, system === 'windows' && location.protocol === 'http:' ? notice('warning', t('clients.drive.windowsHttps')) : null,
        h('div', {}, h('div', { class: 'field-label' }, t('clients.drive.address')), secret(driveAddress(system), 'drive-address')),
        h('ol', { class: 'howto' }, Array.from({ length: STEPS[system] }, (_, i) => h('li', {}, t(`clients.drive.${system}.${i + 1}`)))),
        system === 'linux' ? h('div', {}, h('div', { class: 'field-label' }, t('clients.drive.linux.kde')), secret(kdeAddress(), 'drive-kde')) : null,
        h('details', { class: 'howto-more' }, h('summary', {}, t('clients.trouble.title')), h('ul', { class: 'howto' }, h('li', {}, t('clients.trouble.password')), h('li', {}, t('clients.trouble.certificate')), system === 'windows' ? [h('li', {}, t('clients.trouble.windowsService')), h('li', {}, t('clients.trouble.windowsSize'))] : null)));
    }
    const own = SYSTEMS.includes(ctx.query.system) ? ctx.query.system : systemOf();
    drawSystem(own);
    const systems = tabs({ label: t('clients.drive.system'), active: own, items: SYSTEMS.map(id => ({ id, text: SYSTEM_NAMES[id] })), onChange: drawSystem });

    // ----- Schritt 3: Arbeiten -----
    const rules = [drive.status.commentRequired ? 'comment' : 'save', 'lock', 'delete', 'approval'];
    add(el, pageHeader({ title: t('clients.connect.title'), subtitle: t('clients.connect.intro') }), h('div', { class: 'stack connect' },
      drive.status.enabled ? null : notice('warning', t('clients.connect.disabled'), can('operations.settings') ? { label: 'ui.nav.settings', onClick: () => ctx.navigate('#/verwaltung/einstellungen/clients.drive') } : null),
      drive.status.enabled && !drive.secure ? notice('warning', t('clients.connect.insecure')) : null,
      waiting, refused,
      step(1, 'clients.device.title', [h('p', { class: 'muted' }, t('clients.device.text')), access, h('h3', { class: 'section-label' }, t('clients.device.own')), devices]),
      step(2, 'clients.drive.title', [systems, how]),
      step(3, 'clients.use.title', h('ul', { class: 'howto' }, rules.map(r => h('li', {}, t('clients.use.' + r))))),
      card({ title: t('clients.other.title'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('clients.other.text')), h('p', { class: 'muted' }, t('clients.other.plakette')), labelled('clients.other.address', drive.address || location.origin, 'server-address'), h('div', {}, h('a', { href: '#/konto' }, t('clients.other.link')))) })));
  },
};

/** Übersicht für Verwalter. */
const all = {
  id: 'clients.devices', route: '/benutzer/geraete', nav: { section: 'users', label: 'security.device.title', icon: 'network', order: 46, permission: 'users.sessions' },
  render(el, ctx) {
    const list = dataList({
      id: 'devices', ctx, path: '/devices', live: 'programs', sort: '-lastUsedAt', label: t('security.device.title'), name: (d) => d.name + ' · ' + d.user.name,
      onOpen: (d) => { if (can('users.view')) ctx.navigate('#/benutzer/' + seg(d.user.id) + '?tab=sessions'); },
      columns: [
        { key: 'user', label: 'security.user.one', primary: true, minWidth: 170, render: (d) => person(d.user) },
        { key: 'name', label: 'clients.device.name', sort: true, width: 200, hideBelow: 450, under: (d) => d.name },
        { key: 'client', label: 'security.session.client', width: 220, hideBelow: 1100 },
        { key: 'address', label: 'security.session.address', mono: true, width: 150, hideBelow: 900 },
        { key: 'createdAt', label: 'security.field.created', sort: true, sortDesc: true, width: 150, format: 'dateTime', hideBelow: 1050 },
        { key: 'lastUsedAt', label: 'clients.device.lastUsed', sort: true, sortDesc: true, width: 150, hideBelow: 550, render: (d) => (d.lastUsedAt ? ago(d.lastUsedAt) : t('security.device.neverUsed')) },
      ],
      filters: can('users.view') ? [{ name: 'user', type: 'person', kind: 'user', label: 'security.user.one', pinned: true }] : [],
      empty: { icon: 'network', title: t('security.device.empty'), text: t('security.device.emptyText') },
      bulk: [{ id: 'revoke', label: 'security.device.revoke', icon: 'logout', danger: true, confirm: revokeQuestion, run: (ids) => api.post('/devices/bulk', { action: 'revoke', ids }) }],
    });
    ctx.onQuery(list.applyQuery);
    el.append(pageHeader({ title: t('security.device.title'), subtitle: t('security.device.intro') }), list);
  },
};

registerCommand({ id: 'clients.connect', label: 'clients.connect.title', icon: 'network', permission: 'client.connect', href: '#/verbinden' });

export default [connect, all];
