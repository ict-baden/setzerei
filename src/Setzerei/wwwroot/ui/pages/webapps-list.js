// SPDX-License-Identifier: MIT
// Web-Anwendungen: Liste, Anlegen, Sammelaktionen, Berechtigte als CSV-Datei.

import { t, h, replace, ago, api, button, can, dataList, dialog, download, errorNotice, fileDrop, fmt, form, menu, pageHeader, registerCommand, registerSearch, stat, statusDot, toast } from '../kit.js';
import { throwRest } from './security-users.js';
import { decode } from './printers-add.js';
import { appHref, appState, withConsent } from './webapps-common.js';

registerSearch({
  id: 'webapps', order: 24, label: 'webapps.nav.list', icon: 'tiles', permission: 'webapps.view',
  search: async (q, signal) => (await api.get('/webapps', { query: { q, limit: 6 }, signal, background: true })).items.map(a => ({ title: a.name, sub: [t('webapps.state.' + a.state), a.description].filter(Boolean).join(' · '), href: appHref(a.id) })),
});
registerCommand({ id: 'webapps.create', order: 24, label: 'webapps.create', icon: 'plus', permission: 'webapps.manage', run: () => createApp((id) => { location.hash = appHref(id); }) });

async function createApp(open) {
  const f = form({ fields: [
    { name: 'name', type: 'text', label: 'webapps.field.name', maxLength: 100, example: t('webapps.nameExample') },
    { name: 'description', type: 'textarea', label: 'webapps.field.description', help: 'webapps.descriptionHelp', maxLength: 500, rows: 2, optional: true },
  ] });
  const made = await dialog({
    title: t('webapps.create'), icon: 'tiles', body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('webapps.createText')), f),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await api.post('/webapps', v.values); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
  if (made) open(made.id);
}

const ACTIONS = { add: 'good', update: 'busy', same: 'off', error: 'critical' };
const COLUMNS = ['app', 'kind', 'member', 'printers'];

/** Berechtigte aus einer CSV-Datei: erst ansehen, dann übernehmen. */
async function importMembers(done) {
  let text = null;
  const body = h('div', { class: 'stack' });
  const start = () => replace(body, h('p', { class: 'muted' }, t('webapps.import.text')), fileDrop({ accept: ['.csv', '.txt'], maxBytes: 2_000_000, onFiles: ([file]) => check(file) }), h('p', { class: 'muted small' }, t('webapps.import.format')));
  async function check(file) {
    try {
      text = await decode(file);
      const { rows } = await api.post('/webapps/members/import/preview', { text });
      const n = (action) => rows.filter(r => r.action === action).length;
      const changes = n('add') + n('update');
      box.buttons.run.disabled = !changes;
      replace(body, h('div', { class: 'stats' }, stat({ label: t('webapps.import.add'), value: fmt.integer(n('add')), tone: n('add') ? 'good' : undefined }), stat({ label: t('webapps.import.update'), value: fmt.integer(n('update')) }), stat({ label: t('webapps.import.error'), value: fmt.integer(n('error')), tone: n('error') ? 'critical' : undefined })),
        n('error') ? h('p', { class: 'muted' }, t('webapps.import.errorsSkipped')) : null,
        h('div', { class: 'import-scroll' }, h('table', { class: 'tbl-table import-table', 'aria-label': t('webapps.import.preview') },
          h('thead', {}, h('tr', {}, h('th', { scope: 'col', class: 'num' }, t('webapps.import.line')), h('th', { scope: 'col' }, t('webapps.import.action')), COLUMNS.map(c => h('th', { scope: 'col' }, t('webapps.column.' + c))))),
          h('tbody', {}, rows.map(r => h('tr', { class: r.action === 'error' ? 'has-error' : '' }, h('td', { class: 'num' }, String(r.line)), h('td', {}, statusDot(ACTIONS[r.action], t('webapps.import.' + r.action))),
            COLUMNS.map(c => h('td', { class: [r.errors[c] && 'is-bad'] }, r.values[c] || h('span', { class: 'muted' }, '–'), (r.errors[c] || []).map(e => h('div', { class: 'field-error' }, t(e.key, e.args)))))))))),
        h('div', {}, button({ label: 'webapps.import.other', icon: 'undo', size: 'small', onClick: () => { text = null; box.buttons.run.disabled = true; start(); } })));
    } catch (e) { text = null; start(); body.prepend(errorNotice(e.fields ? Object.values(e.fields).flat().map(x => t(x.key, x.args)).join(' ') : e)); }
  }
  start();
  const box = dialog({
    title: t('webapps.import.title'), icon: 'upload', size: 'wide', isDirty: () => text != null, body,
    actions: [{ label: 'ui.common.cancel', value: null }, { id: 'run', label: 'webapps.import.run', kind: 'primary', submit: true, disabled: true, onClick: async () => {
      const r = await withConsent((confirmed) => api.post('/webapps/members/import', { text, confirmed }));
      return r ? r.rows.filter(x => x.action === 'add' || x.action === 'update').length : false;
    } }],
  });
  const count = await box.closed;
  if (count == null) return;
  toast(t('webapps.import.done', { count }), 'success');
  done();
}

export default {
  id: 'webapps.apps', route: '/anwendungen', nav: { section: 'print', label: 'webapps.nav.list', icon: 'tiles', order: 40, permission: 'webapps.view' },
  render(el, ctx) {
    const manage = can('webapps.manage');
    const create = () => createApp((id) => ctx.navigate(appHref(id)));
    const bulk = (action) => (ids) => api.post('/webapps/bulk', { action, ids });
    const ask = (action, danger) => (rows) => ({ title: t('webapps.' + action), text: t('webapps.' + action + 'Many', { count: rows.length }), confirmLabel: danger ? 'ui.common.delete' : 'webapps.' + action });
    const list = dataList({
      id: 'webapps', ctx, path: '/webapps', live: 'webapps', sort: 'name', href: (a) => appHref(a.id), label: t('webapps.nav.list'),
      columns: [
        { key: 'name', label: 'webapps.field.name', primary: true, sort: true, minWidth: 200, render: (a) => h('span', { class: 'person-text' }, h('span', { class: 'person-name' }, a.name), a.description ? h('span', { class: 'person-detail' }, a.description) : null) },
        { key: 'state', label: 'webapps.field.state', width: 260, sort: true, hideBelow: 560, render: appState, under: appState },
        { key: 'members', label: 'webapps.field.members', align: 'end', format: 'integer', width: 120, hideBelow: 700 },
        { key: 'updatedAt', label: 'webapps.field.updated', sort: true, sortDesc: true, width: 150, hideBelow: 900, render: (a) => ago(a.updatedAt) },
        { key: 'publishedAt', label: 'webapps.field.published', sort: true, sortDesc: true, width: 150, hidden: true, render: (a) => ago(a.publishedAt, null) },
      ],
      filters: [{ name: 'state', type: 'select', label: 'webapps.field.state', pinned: true, options: ['draft', 'active', 'withdrawn'].map(x => ({ value: x, label: 'webapps.state.' + x })) }],
      empty: { icon: 'tiles', title: t('webapps.empty'), text: t('webapps.intro'), actions: manage ? [{ label: 'webapps.create', icon: 'plus', kind: 'primary', onClick: create }] : [] },
      bulk: manage ? [
        { id: 'withdraw', label: 'webapps.withdraw', icon: 'pause', confirm: ask('withdraw'), run: bulk('withdraw') }, { id: 'resume', label: 'webapps.resume', icon: 'play', run: bulk('resume') },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, done: 'ui.list.bulkDeleted', confirm: ask('delete', true), run: bulk('delete') },
      ] : [],
    });
    ctx.onQuery(list.applyQuery);
    const more = button({ label: 'webapps.members.file', icon: 'file', attrs: { 'aria-haspopup': 'menu' }, onClick: () => menu(more, [
      { label: 'webapps.export', icon: 'download', onClick: () => download('/webapps/members/export').catch(toast) },
      manage ? { label: 'webapps.import.title', icon: 'upload', onClick: () => importMembers(() => list.restart()) } : null].filter(Boolean)) });
    el.append(pageHeader({ title: t('webapps.nav.list'), subtitle: t('webapps.intro'), actions: [more, manage && { label: 'webapps.create', icon: 'plus', kind: 'primary', onClick: create }] }), list);
  },
};
