// SPDX-License-Identifier: MIT
// Übersicht: Kacheln der Module (registerTile). Jede Kachel lädt für sich; scheitert eine, bleiben die anderen.

import { t, h, notice, replace, can, store, errorNotice, isAbort, loading, pageHeader, stat, api, registerTile, roleChips, emptyState } from '../kit.js';
import '../first-steps.js';
import { getCommands, getTiles } from '../registry.js';

registerTile({
  id: 'security.numbers', order: 70, size: 'wide', permission: ['users.view', 'users.sessions', 'apiClients.manage'],
  async render(el, ctx) {
    const get = (path, query) => api.get(path, { query: { limit: 1, ...query }, signal: ctx.signal, background: true });
    const [users, locked, sessions, clients] = await Promise.all([
      can('users.view') ? get('/users') : null, can('users.view') ? get('/users', { 'filter.status': 'locked' }) : null,
      can('users.sessions') ? get('/sessions') : null, can('apiClients.manage') ? get('/api-clients') : null]);
    replace(el, h('div', { class: 'stats' },
      users && stat({ label: t('ui.nav.accounts'), value: String(users.total), icon: 'users', href: '#/benutzer', sub: t('ui.overview.accountsSub') }),
      locked && stat({ label: t('ui.overview.locked'), value: String(locked.total), icon: 'lock', href: '#/benutzer?status=locked', tone: locked.total ? 'warning' : undefined, sub: t(locked.total ? 'ui.overview.lockedSub' : 'ui.overview.lockedNone') }),
      sessions && stat({ label: t('ui.overview.sessions'), value: String(sessions.total), icon: 'monitor', href: '#/benutzer/sitzungen', sub: t('ui.overview.sessionsSub') }),
      clients && stat({ label: t('ui.nav.apiClients'), value: String(clients.total), icon: 'key', href: '#/benutzer/api-zugaenge', sub: t('ui.overview.clientsSub') })));
  },
});

registerTile({
  id: 'overview.me', order: 90, size: 'medium',
  render(el) {
    const { me } = store;
    replace(el, h('h2', { class: 'card-title' }, t('ui.overview.account')), h('p', { class: 'muted' }, t('ui.overview.signedInAs', { name: me.displayName })),
      me.roles.length ? roleChips(me.roles, 6) : h('p', { class: 'muted' }, t('ui.overview.noRole')), h('div', { class: 'tile-foot' }, h('a', { href: '#/konto' }, t('ui.nav.account'))));
  },
});

export default {
  id: 'overview', route: '/uebersicht', nav: { section: 'overview', label: 'ui.nav.overview', icon: 'home' },
  render(el, ctx) {
    const tiles = getTiles().filter(x => can(x.permission) && x.visible?.() !== false);
    const grid = h('div', { class: 'tiles' });
    // die häufigsten Befehle auch als Knöpfe
    const actions = getCommands().filter(c => can(c.permission)).slice(0, 3).map(c => ({ label: c.label, icon: c.icon, onClick: () => (c.run ? c.run() : ctx.navigate(c.href)) }));
    el.append(pageHeader({ title: t('ui.nav.overview'), subtitle: t('ui.overview.hello', { name: store.me.displayName }), actions }), grid);
    if (!store.me.roles.length) grid.before(notice('warning', t('ui.overview.noRole')));
    if (!tiles.length) grid.append(emptyState({ icon: 'home', title: t('ui.table.empty') }));
    for (const tile of tiles) {
      const box = h('section', { class: ['card', 'tile', 'tile-' + (tile.size || 'medium')], dataset: { tile: tile.id } }, loading());
      grid.append(box);
      const draw = async () => {
        try { await tile.render(box, ctx); } catch (e) { if (!isAbort(e)) { console.warn(e); replace(box, errorNotice(e, draw)); } }
      };
      draw();
    }
  },
};
