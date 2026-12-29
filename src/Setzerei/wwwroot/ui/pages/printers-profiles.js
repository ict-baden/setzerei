// SPDX-License-Identifier: MIT
// Druckprofile: gemeinsame Druckeinstellungen für mehrere Drucker. Liste, Anlegen, Duplizieren, Bearbeiten, wer sie benutzt.

import { t, h, replace, api, seg, can, live, dataList, pageHeader, breadcrumb, card, kv, form, saveBar, dialog, confirm, toast, notice, emptyState, isAbort, keepFocus, registerSearch } from '../kit.js';
import { created, throwRest } from './security-users.js';
import { flat, languageName, nested, printerOptions, printerPath, settingsFields, settingsRows } from './printers-common.js';

const LIST = '/drucker/profile';
const path = (id) => '#' + LIST + '/' + seg(id);
const NONE = { darkness: null, speedIps: null, printMode: null, topShiftMm: null, leftShiftMm: null, rotate180: null, media: null };
const values = (p) => ({ name: p?.name, description: p?.description, language: p?.language ?? null, ...flat('settings', { ...NONE, ...p?.settings }) });

registerSearch({
  id: 'printProfiles', order: 32, label: 'printers.nav.profiles', icon: 'layers',
  search: async (q, signal) => (await api.get('/printer-profiles', { query: { q, limit: 5 }, signal, background: true })).items.map(p => ({ title: p.name, sub: p.description, href: path(p.id) })),
});

const fields = (options) => [
  { name: 'name', type: 'text', label: 'printers.field.name', maxLength: 100 },
  { name: 'language', type: 'select', label: 'printers.field.language', optional: true, hideOptional: true, emptyLabel: 'printers.profile.anyLanguage', help: 'printers.profile.languageHelp', options: options.languages.map(l => ({ value: l.id, text: l.name })) },
  { name: 'description', type: 'textarea', rows: 2, label: 'printers.field.description', maxLength: 1000, optional: true, wide: true },
  { type: 'heading', label: 'printers.profile.values', help: 'printers.profile.valuesHelp' },
  ...settingsFields(),
];

/** Die Werte in einer Zeile: „Schwärzung 12 · 4 Zoll/s“. */
const summary = (s) => settingsRows(s).map(([label, value]) => label + ' ' + value).join(' · ');

async function createProfile(ctx, from) {
  try {
    const start = values(from);
    if (from) start.name = t('printers.profile.copyName', { name: from.name });
    const f = form({ columns: 2, values: start, fields: fields(await printerOptions()) });
    const r = await dialog({
      title: t(from ? 'printers.profile.duplicate' : 'printers.profile.create'), icon: 'layers', size: 'wide', body: f,
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        try { return await api.post('/printer-profiles', nested(v.values)); } catch (e) { return throwRest(f, e); }
      } }],
    }).closed;
    if (r) { toast(t('printers.profile.created', { name: r.name }), 'success'); ctx.navigate(path(r.id)); }
  } catch (e) { toast(e); }
}

/** Löscht nach Rückfrage; true, wenn es weg ist. */
async function deleteProfile(p) {
  if (!await confirm({ title: t('printers.profile.delete'), text: t('printers.profile.deleteNamed', { name: p.name }), confirmLabel: 'ui.common.delete', danger: true })) return false;
  await api.del('/printer-profiles/' + seg(p.id), { version: p.version });
  toast(t('printers.profile.deleted', { name: p.name }), 'success');
  return true;
}

const list = {
  id: 'printers.profiles', route: LIST, nav: { section: 'printers', label: 'printers.nav.profiles', icon: 'layers', order: 30 },
  async render(el, ctx) {
    const manage = can('printers.manageProfiles');
    const options = await printerOptions();
    const profiles = dataList({
      id: 'printers.profiles', ctx, path: '/printer-profiles', live: 'printers', sort: 'name', href: (p) => path(p.id), label: t('printers.nav.profiles'),
      columns: [
        { key: 'name', label: 'printers.field.name', primary: true, sort: true, minWidth: 180 },
        { key: 'settings', label: 'printers.profile.values', minWidth: 260, render: (p) => summary(p.settings) || t('printers.settings.none'), hideBelow: 700, under: (p) => summary(p.settings) || t('printers.settings.none') },
        { key: 'language', label: 'printers.field.language', width: 170, hideBelow: 900, render: (p) => (p.language ? languageName(options, p.language) : t('printers.profile.anyLanguage')) },
        { key: 'printerCount', label: 'ui.nav.printers', width: 100, align: 'end', format: 'integer', hideBelow: 500 },
        { key: 'updatedAt', label: 'security.field.updated', width: 160, sort: true, sortDesc: true, format: 'dateTime', hideBelow: 1100 },
      ],
      rowActions: manage ? (p) => [
        { label: 'printers.profile.duplicate', icon: 'copy', onClick: () => createProfile(ctx, p) }, null,
        { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: async () => { try { if (await deleteProfile(p)) profiles.reload(); } catch (e) { toast(e); } } },
      ] : undefined,
      empty: { icon: 'layers', title: t('printers.profile.empty'), text: t('printers.profile.intro'), actions: manage ? [{ label: 'printers.profile.create', icon: 'plus', onClick: () => createProfile(ctx) }] : [] },
    });
    ctx.onQuery(profiles.applyQuery);
    el.append(pageHeader({ title: t('printers.nav.profiles'), subtitle: t('printers.profile.intro'), actions: [manage && { label: 'printers.profile.create', icon: 'plus', kind: 'primary', onClick: () => createProfile(ctx) }] }), profiles);
  },
};

const detail = {
  id: 'printers.profile', parent: 'printers.profiles', route: LIST + '/:id',
  async render(el, ctx) {
    const url = '/printer-profiles/' + seg(ctx.params.id);
    let [profile, options] = await Promise.all([api.get(url, { signal: ctx.signal }), printerOptions()]);
    const manage = can('printers.manageProfiles');
    ctx.title(profile.name);
    const f = form({ columns: 2, values: values(profile), disabled: !manage, fields: fields(options), onChange: () => bar.update() });
    const bar = saveBar({
      ctx, isDirty: () => manage && f.isDirty(), onReset: f.reset, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
      onSave: async () => {
        if (!f.getValues().ok) return;
        const all = nested(f.getValues().values);
        const body = Object.fromEntries(Object.keys(f.changes()).map(k => k.split('.')[0]).map(k => [k, all[k]]));
        const sent = f.raw();
        try { const next = await api.patch(url, body, { version: profile.version }); f.settle(sent); apply(next, true); toast(t('ui.common.saved'), 'success'); } catch (e) { throwRest(f, e); }
      },
    });
    const head = h('div');
    const aside = h('div', { class: 'stack' });
    function apply(p, keep = false) {
      profile = p;
      if (keep) f.rebase(values(p)); else f.markSaved(values(p));
      if (!manage) f.setDisabled(true);
      bar.update();
      keepFocus(head, draw, document.getElementById('main'));
    }
    function draw() {
      replace(head, breadcrumb([{ text: t('printers.nav.profiles'), href: ctx.listHref(LIST) }, { text: profile.name }]), pageHeader({
        title: profile.name, icon: 'layers', subtitle: t('printers.profile.usedBy', { count: profile.printerCount }),
        actions: manage ? [{ label: 'printers.profile.duplicate', icon: 'copy', focus: 'copy', onClick: () => createProfile(ctx, profile) }, { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: remove }] : [],
      }), manage && profile.printerCount ? notice('info', t('printers.profile.affects', { count: profile.printerCount })) : null);
      const hidden = profile.printerCount - profile.printers.length;
      replace(aside, card({ title: t('ui.nav.printers'), body: profile.printerCount ? h('ul', { class: 'feed' }, profile.printers.map(p => h('li', {}, h('a', { href: printerPath(p.id) }, p.name))), hidden > 0 ? h('li', { class: 'muted small' }, t('printers.profile.hidden', { count: hidden })) : null)
        : emptyState({ icon: 'printer', title: t('printers.profile.unused'), text: t('printers.profile.unusedText'), compact: true }) }),
      card({ body: kv([[t('security.field.updated'), created(profile.updatedAt, profile.updatedBy)]], { skipEmpty: true }) }));
    }
    async function remove() {
      try { if (!await deleteProfile(profile)) return; ctx.guard(() => false); ctx.navigate(ctx.listHref(LIST)); } catch (e) { toast(e); }
    }
    const refresh = async () => {
      try {
        const p = await api.get(url, { signal: ctx.signal, background: true });
        if (p.version !== profile.version && f.isDirty()) bar.outdated(); else if (p.version !== profile.version || p.printerCount !== profile.printerCount) apply(p, f.isDirty());
      } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    };
    ctx.onDispose(live.on('printers', (d) => { if (!d || d.type === 'printer' || d.id === profile.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    draw();
    bar.update();
    el.append(head, h('div', { class: 'with-aside' }, h('div', {}, card({ body: f }), bar), aside));
  },
};

export default [list, detail];
