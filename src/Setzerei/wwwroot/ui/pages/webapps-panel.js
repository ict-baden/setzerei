// SPDX-License-Identifier: MIT
// Web-Anwendungen einer Person oder Gruppe auf deren Seite, dazu Kurzcode und Ausweise für die Anmeldung am Arbeitsplatz.

import { t, h, replace, ago, api, button, can, card, confirm, copyButton, dialog, emptyState, errorNotice, form, icon, isAbort, notice, registerPrincipalPanel, seg, setBusy, table, toast } from '../kit.js';
import { throwRest } from './security-users.js';
import { appHref, withConsent } from './webapps-common.js';

/** Neuer Kurzcode, nur dieses eine Mal lesbar. */
const showCode = (code) => dialog({
  title: t('webapps.codes.new'), icon: 'key', size: 'small', dismissable: false, body: h('div', { class: 'stack' }, h('div', { class: 'device-code mono', dataset: { secret: 'code' } }, code), notice('warning', t('webapps.codes.once')), h('div', { class: 'row' }, copyButton(code))),
  actions: [{ label: 'webapps.codes.noted', kind: 'primary', submit: true, value: true }],
}).closed;

/**
 * Karte „Anmeldung am Arbeitsplatz“ mit Kurzcode und Ausweisen.
 * @param {{path: string, name: string|null, renew: string, signal: AbortSignal}} o path: Liste; renew: Weg für einen neuen Code; name: null = eigene Daten, dann ohne Ausweise
 */
export async function codesCard(o) {
  const box = h('div', { class: 'stack' });
  async function load() { draw((await api.get(o.path, { signal: o.signal })).items); }
  async function renew(has) {
    if (has && !await confirm({ title: t('webapps.codes.renew'), text: t(o.name ? 'webapps.codes.renewText' : 'webapps.codes.renewOwnText', { name: o.name }), confirmLabel: 'webapps.codes.renew' })) return;
    try { const { code } = await api.post(o.renew); await showCode(code); await load(); } catch (e) { toast(e); }
  }
  async function addBadge() {
    const f = form({ fields: [{ name: 'value', type: 'password', label: 'webapps.codes.badgeValue', help: 'webapps.codes.badgeValueHelp', maxLength: 200 }, { name: 'label', type: 'text', label: 'webapps.codes.badgeLabel', maxLength: 100, optional: true, example: t('webapps.codes.badgeExample') }] });
    const ok = await dialog({
      title: t('webapps.codes.addBadge'), icon: 'user', body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('webapps.codes.badgeText')), f),
      actions: [{ label: 'ui.common.cancel', value: null }, { id: 'add', label: 'ui.common.add', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        try { await api.post(o.path + '/badges', v.values); return true; } catch (e) { return throwRest(f, e); }
      } }],
    }).closed;
    if (ok) { toast(t('webapps.codes.badgeAdded'), 'success'); load().catch(toast); }
  }
  async function remove(c) {
    if (!await confirm({ title: t('webapps.codes.remove'), text: t('webapps.codes.removeText', { name: o.name }), confirmLabel: 'ui.common.remove', danger: true })) return;
    try { await api.del(o.path + '/' + seg(c.id)); await load(); } catch (e) { toast(e); }
  }
  function draw(items) {
    const code = items.find(c => c.kind === 'code');
    replace(box, h('p', { class: 'muted' }, t(o.name ? 'webapps.codes.text' : 'webapps.codes.ownText')), items.length ? table({
      label: t('webapps.codes.title'), filter: false, rows: items, key: 'id',
      columns: [{ key: 'kind', label: 'webapps.codes.kind', minWidth: 150, render: (c) => h('span', { class: 'row' }, icon(c.kind === 'code' ? 'key' : 'user', { size: 15 }), t('webapps.codes.' + c.kind), c.label ? h('span', { class: 'muted' }, c.label) : null) }, { key: 'createdAt', label: 'webapps.codes.created', width: 150, format: 'dateTime', hideBelow: 560 }, { key: 'lastUsedAt', label: 'webapps.codes.lastUsed', width: 150, render: (c) => ago(c.lastUsedAt, t('webapps.codes.never')) }],
      rowActions: o.name ? [{ id: 'remove', label: 'ui.common.remove', icon: 'trash', danger: true, onClick: remove }] : undefined,
    }) : emptyState({ icon: 'key', title: t('webapps.codes.none'), compact: true }),
    h('div', { class: 'row' }, button({ label: code ? 'webapps.codes.renew' : 'webapps.codes.create', icon: 'key', onClick: () => renew(!!code) }), o.name ? button({ label: 'webapps.codes.addBadge', icon: 'plus', onClick: addBadge }) : null));
  }
  await load();
  return card({ title: t('webapps.codes.title'), body: box });
}

/** Haken je Anwendung; was über Gruppen oder Rollen kommt, steht daneben. */
function assignmentsCard(who, items, signal) {
  const edit = can('webapps.manage');
  const path = '/webapps/assignments/' + who.kind + '/' + seg(who.id);
  const root = h('div');
  function draw(rows) {
    if (!rows.length) { replace(root, card({ title: t('webapps.nav.list'), body: emptyState({ icon: 'tiles', title: t('webapps.empty'), compact: true }) })); return; }
    const save = button({ label: 'ui.common.save', kind: 'primary', disabled: true, onClick: async () => {
      setBusy(save, true);
      try {
        const next = await withConsent((confirmed) => api.put(path, { appIds: [...picked], confirmed }, { signal }));
        if (next) { draw(next.items); toast(t('ui.common.saved'), 'success'); }
      } catch (e) { if (!isAbort(e)) toast(e); } finally { setBusy(save, false); }
    } });
    const picked = new Set(rows.filter(r => r.direct).map(r => r.app.id));
    const before = [...picked].sort().join();
    replace(root, card({ title: t('webapps.nav.list'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t(who.kind === 'user' ? 'webapps.assign.userText' : 'webapps.assign.groupText', { name: who.name })),
      h('ul', { class: 'assign-list' }, rows.map((r) => {
        const box = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', checked: r.direct, disabled: !edit, onchange: () => { if (box.checked) picked.add(r.app.id); else picked.delete(r.app.id); save.disabled = [...picked].sort().join() === before; } }));
        return h('li', {}, h('label', { class: 'check-label' }, box, h('span', {}, r.app.name)), r.state === 'active' ? null : h('span', { class: 'muted small' }, t('webapps.state.' + r.state)),
          r.through.length ? h('span', { class: 'muted small' }, t('webapps.assign.through', { names: r.through.join(', ') })) : null, h('a', { class: 'small', href: appHref(r.app.id) + '?tab=personen' }, t('webapps.assign.open')));
      })), edit ? h('div', {}, save) : null) }));
  }
  draw(items);
  return root;
}

registerPrincipalPanel({
  id: 'webapps', order: 50, label: 'webapps.nav.list', icon: 'tiles', kinds: ['user', 'group'], permission: 'webapps.view',
  async render(el, ctx, who) {
    try {
      const { items } = await api.get('/webapps/assignments/' + who.kind + '/' + seg(who.id), { signal: ctx.signal });
      const codes = who.kind === 'user' && can('webapps.stations') ? await codesCard({ path: '/webapps/codes/' + seg(who.id), renew: '/webapps/codes/' + seg(who.id) + '/code', name: who.name, signal: ctx.signal }) : null;
      replace(el, h('div', { class: 'stack' }, assignmentsCard(who, items, ctx.signal), codes));
    } catch (e) { if (!isAbort(e)) replace(el, errorNotice(e)); }
  },
});

/** Karte „Mein Kurzcode“ für die eigene Kontoseite; null, wenn die Person keine Web-Anwendung hat. */
export async function ownCodeCard(ctx) {
  const { apps } = await api.get('/webapps/run', { signal: ctx.signal, background: true });
  return apps.length ? codesCard({ path: '/webapps/my-code', renew: '/webapps/my-code', name: null, signal: ctx.signal }) : null;
}
