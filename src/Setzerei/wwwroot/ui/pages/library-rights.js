// SPDX-License-Identifier: MIT
// Rechte aller Rollen an einem Ordner: was geerbt ist, was hier abweicht, und zurück zum Geerbten.

import { t, h, replace, api, seg, button, chip, dialog, notice, sameValue, toast, withRight } from '../kit.js';
import { roleName } from '../names.js';
import { ROOT } from '../library.js';

/** Öffnet den Dialog. folder: Ordner aus dem Modell der Ablage. */
export async function folderRights(folder) {
  const path = '/library/folders/' + seg(folder.id) + '/rights';
  let roles;
  let rights;
  try {
    const [list, catalog] = await Promise.all([api.get(path), api.get('/permissions')]);
    [roles, rights] = [list.items, catalog.folderRights];
  } catch (e) { toast(e); return; }
  const top = folder.id === ROOT;
  /** Eigene Rechte je Rolle; null = erbt. */
  const own = new Map(roles.map(r => [r.roleId, r.own ? [...r.own] : null]));
  const now = (r) => own.get(r.roleId) ?? r.inherited;
  const same = (a, b) => sameValue(a && [...a].sort(), b && [...b].sort());
  const changed = () => roles.filter(r => !r.administrator && !same(own.get(r.roleId), r.own));
  const body = h('div', { class: 'stack' });

  function draw(focus) {
    replace(body,
      h('p', { class: 'muted' }, t(top ? 'library.rights.introRoot' : 'library.rights.intro')),
      h('div', { class: 'tbl-scroll' }, h('table', { class: 'tbl-table rights-table' },
        h('thead', {}, h('tr', {}, h('th', { scope: 'col' }, t('ui.nav.roles')), rights.map(r => h('th', { scope: 'col', title: t(r.descriptionKey) }, t(r.labelKey))), top ? null : h('th', { scope: 'col' }, t('library.rights.origin')))),
        h('tbody', {}, roles.map((role) => {
          const name = roleName(role);
          const mine = own.get(role.roleId);
          const value = now(role);
          const source = role.administrator ? h('span', { class: 'muted small' }, t('library.rights.administrator'))
            : mine ? h('span', { class: 'row' }, chip(t('library.rights.own'), { tone: 'accent' }), button({ icon: 'undo', title: 'library.rights.reset', size: 'small', kind: 'ghost', focus: 'reset:' + role.roleId, onClick: () => { own.set(role.roleId, null); draw(role.roleId + ':' + rights[0].key); } }))
              : h('span', { class: 'muted small' }, role.inheritedFrom ? t('library.rights.from', { name: role.inheritedFrom.name }) : t('library.rights.fromRole'));
          return h('tr', { class: mine && !top ? 'is-own' : undefined },
            h('th', { scope: 'row' }, h('span', { class: 'row' }, name, role.status !== 'active' ? chip(t('security.status.' + role.status)) : null, value.length || role.administrator ? null : chip(t('ui.rights.noAccess'), { tone: 'critical' })), h('span', { class: 'muted small rights-members' }, t('security.memberCount', { count: role.memberCount }))),
            rights.map((r) => {
              const key = role.roleId + ':' + r.key;
              return h('td', {}, h('input', { type: 'checkbox', class: 'check', checked: role.administrator || value.includes(r.key), disabled: role.administrator, 'data-focus': key, 'aria-label': t('ui.rights.cell', { right: t(r.labelKey), target: name }),
                onchange: (e) => { own.set(role.roleId, withRight(rights, value, r.key, e.currentTarget.checked, 'implies')); draw(key); } }));
            }),
            top ? null : h('td', { class: 'rights-origin' }, source));
        })))),
      h('details', { class: 'help' }, h('summary', {}, t('ui.rights.explain')), h('dl', { class: 'kv' }, rights.map(r => [h('dt', {}, t(r.labelKey)), h('dd', {}, t(r.descriptionKey))]))));
    if (focus) /** @type {HTMLElement} */ (body.querySelector('[data-focus="' + CSS.escape(focus) + '"]'))?.focus();
  }
  draw();
  const r = await dialog({
    title: t('library.rights.title', { folder: folder.name }), icon: 'shield', size: 'wide', body, isDirty: () => changed().length > 0,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async (dlg) => {
      const some = changed();
      if (!some.length) return null;
      try { return await api.put(path, { roles: some.map(x => ({ roleId: x.roleId, version: x.version, rights: own.get(x.roleId) })) }); } catch (e) {
        if (!e.isConflict) throw e;
        // Stand neu holen, eigene Änderungen behalten
        const kept = new Map(some.map(x => [x.roleId, own.get(x.roleId)]));
        roles = (await api.get(path)).items;
        own.clear();
        for (const x of roles) own.set(x.roleId, kept.has(x.roleId) ? kept.get(x.roleId) : x.own ? [...x.own] : null);
        draw();
        body.prepend(notice('info', t('ui.conflict.loaded')));
        dlg.setError(null);
        return false;
      }
    } }],
  }).closed;
  if (r) toast(t('ui.common.saved'), 'success');
}
