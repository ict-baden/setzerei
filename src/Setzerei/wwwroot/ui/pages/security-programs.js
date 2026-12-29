// SPDX-License-Identifier: MIT
// Programme (Plakette), die mit dem Konto einer Person angemeldet sind: Übersicht für Verwalter, Karte in „Mein Konto“, Bestätigung des Codes.

import { t, h, replace, api, seg, can, live, dataList, pageHeader, card, confirm, toast, person, chip, ago, table, form, button, kv, fmt, notice, emptyState, errorText, isAbort, keepFocus, setBusy, store } from '../kit.js';

const programName = (p) => h('span', { class: 'row' }, h('span', {}, p.program, p.version ? h('span', { class: 'muted' }, ' ', p.version) : null), p.current ? chip(t('security.program.current'), { tone: 'good' }) : null);
const revokeQuestion = (rows) => ({ title: t('security.program.revoke'), text: t('security.program.revokeText', { count: rows.length }), confirmLabel: 'security.program.revoke', danger: true });

const list = {
  id: 'security.programs', route: '/benutzer/programme', nav: { section: 'users', label: 'ui.nav.programs', icon: 'monitor', order: 45, permission: 'users.sessions' },
  render(el, ctx) {
    const programs = dataList({
      id: 'programs', ctx, path: '/programs', live: 'programs', sort: '-lastUsedAt', name: (p) => p.program + ' · ' + p.device, label: t('ui.nav.programs'),
      onOpen: (p) => { if (can('users.view')) ctx.navigate('#/benutzer/' + seg(p.user.id) + '?tab=sessions'); },
      columns: [
        { key: 'user', label: 'security.user.one', primary: true, minWidth: 170, render: (p) => person(p.user) },
        { key: 'program', label: 'security.program.one', sort: true, width: 170, hideBelow: 700, render: programName },
        { key: 'device', label: 'security.program.device', sort: true, width: 180, hideBelow: 450, under: (p) => p.program + ' · ' + p.device },
        { key: 'address', label: 'security.session.address', mono: true, width: 150, hideBelow: 900 },
        { key: 'createdAt', label: 'security.session.created', sort: true, sortDesc: true, width: 150, format: 'dateTime', hideBelow: 1050 },
        { key: 'lastUsedAt', label: 'security.apiClient.lastUsed', sort: true, sortDesc: true, width: 150, hideBelow: 550, render: (p) => ago(p.lastUsedAt) },
        { key: 'expiresAt', label: 'security.session.expires', width: 150, format: 'dateTime', hideBelow: 1200 },
      ],
      filters: can('users.view') ? [{ name: 'user', type: 'person', kind: 'user', label: 'security.user.one', pinned: true }] : [],
      empty: { icon: 'monitor', title: t('security.program.empty'), text: t('security.program.emptyText') },
      bulk: [{ id: 'revoke', label: 'security.program.revoke', icon: 'logout', danger: true, confirm: revokeQuestion, run: (ids) => api.post('/programs/bulk', { action: 'revoke', ids }) }],
    });
    ctx.onQuery(programs.applyQuery);
    el.append(pageHeader({ title: t('ui.nav.programs'), subtitle: t('security.program.intro') }), programs);
  },
};

/**
 * Karte mit den Programmen einer Person.
 * @param {object} ctx
 * @param {{path: string, remove: (p: object) => string, topic: string, text: string}} o text: Erklärung; path: Weg der Liste; remove: Weg zum Abmelden; topic: Live-Ereignis
 */
export function programsCard(ctx, o) {
  const view = table({
    label: t('ui.nav.programs'), filter: false, rows: [], empty: { icon: 'monitor', title: t('security.program.none') },
    columns: [
      { key: 'program', label: 'security.program.one', minWidth: 160, render: programName, value: (p) => p.program },
      { key: 'device', label: 'security.program.device', width: 170 },
      { key: 'address', label: 'security.session.address', mono: true, width: 150, hideBelow: 800 },
      { key: 'createdAt', label: 'security.session.created', width: 150, format: 'dateTime', hideBelow: 900 },
      { key: 'lastUsedAt', label: 'security.apiClient.lastUsed', width: 150, hideBelow: 600, render: (p) => ago(p.lastUsedAt) },
    ],
    rowActions: [{ id: 'revoke', label: 'security.program.revoke', icon: 'logout', danger: true, onClick: async (p) => {
      if (!await confirm(revokeQuestion([p]))) return;
      try { await api.del(o.remove(p)); toast(t('security.program.revoked', { count: 1 }), 'success'); load(); } catch (e) { toast(e); }
    } }],
  });
  const load = async () => { try { view.update((await api.get(o.path, { signal: ctx.signal, background: true })).items); } catch (e) { if (!isAbort(e)) toast(e); } };
  load();
  ctx.onDispose(live.on(o.topic, load));
  return card({ title: t('ui.nav.programs'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t(o.text)), view) });
}

const clean = (code) => (code || '').replace(/[^a-z]/gi, '').toUpperCase().slice(0, 8);
const grouped = (code) => (code.length > 4 ? code.slice(0, 4) + '-' + code.slice(4) : code);

/** Bestätigung: Code vergleichen, dann erlauben oder ablehnen. */
const approve = {
  id: 'security.device', route: '/geraet/:code?', narrow: true, permission: 'client.connect',
  async render(el, ctx) {
    ctx.title(t('security.program.approveTitle'));
    const box = h('div', { 'aria-live': 'polite' });
    el.append(pageHeader({ title: t('security.program.approveTitle'), subtitle: t('security.program.approveText') }), box);

    function ask(error, value = '') {
      const f = form({ fields: [{ name: 'code', type: 'text', mono: true, label: 'security.program.code', example: 'BCDF-GHJK', maxLength: 12, help: 'security.program.codeHelp', width: 'short' }], values: { code: value } });
      const input = /** @type {HTMLInputElement} */ (f.input('code'));
      input.classList.add('input-code');
      input.addEventListener('input', () => { if (input.selectionStart === input.value.length) input.value = grouped(clean(input.value)); });
      const el_ = h('form', { class: 'stack', novalidate: true }, error ? notice('error', errorText(error)) : null, f, h('div', { class: 'row' }, button({ label: 'ui.common.next', kind: 'primary', type: 'submit' })));
      el_.addEventListener('submit', (e) => { e.preventDefault(); const v = f.getValues(); if (v.ok) look(clean(v.values.code)); });
      replace(box, card({ body: el_ }));
      f.focusFirst();
    }
    async function look(code) {
      try {
        const r = await api.get('/client/requests/' + seg(code), { signal: ctx.signal });
        const decide = async (yes, btn) => {
          setBusy(btn, true);
          try {
            await api.post('/client/requests/' + seg(code) + (yes ? '/approve' : '/deny'));
            keepFocus(box, () => replace(box, card({ body: emptyState(yes ? { icon: 'success', title: t('security.program.approved', { program: r.program }), text: t('security.program.approvedText') } : { icon: 'block', title: t('security.program.denied'), text: t('security.program.deniedText') }) })));
          } catch (e) { ask(e, r.userCode); }
        };
        replace(box, card({ body: h('div', { class: 'stack' },
          h('div', { class: 'device-code mono' }, r.userCode), h('p', { class: 'muted device-hint' }, t('security.program.compare')),
          kv([[t('security.program.one'), r.program + (r.version ? ' ' + r.version : '')], [t('security.program.device'), r.device], [t('security.session.address'), r.address, { mono: true }], [t('security.program.requested'), fmt.dateTime(r.createdAt)], [t('security.program.account'), store.me.displayName]], { skipEmpty: true }),
          notice('warning', t('security.program.warning')),
          h('div', { class: 'row' }, button({ label: 'security.program.allow', icon: 'check', kind: 'primary', onClick: (e) => decide(true, e.currentTarget) }), button({ label: 'security.program.deny', icon: 'close', onClick: (e) => decide(false, e.currentTarget) }))) }));
      } catch (e) { if (!isAbort(e)) ask(e, grouped(code)); }
    }
    const code = clean(ctx.params.code);
    if (code) await look(code); else ask();
  },
};

export default [list, approve];
