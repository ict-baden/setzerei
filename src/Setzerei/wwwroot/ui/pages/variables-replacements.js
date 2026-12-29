// SPDX-License-Identifier: MIT
// Ersetzungen: Tabellen mit Suchtext und Ersatz, für Werte in Automatisierungen oder für Datenverbindungen (dort geheim).

import {
  t, h, replace, api, seg, live, dataList, pageHeader, breadcrumb, card, form, saveBar, dialog, toast, notice, chip, chipList, statusDot, button, registerSearch, isAbort, keepFocus, sameValue,
} from '../kit.js';
import { bulkDelete, confirmDelete, usageCard } from '../usage.js';
import { throwRest } from './security-users.js';

const LIST = '/daten/ersetzungen';
const path = (id) => '#' + LIST + '/' + seg(id);
const options = (prefix, values) => values.map(v => ({ value: v, label: prefix + '.' + v, help: prefix + '.' + v + '.help' }));

registerSearch({
  id: 'replacements', order: 52, label: 'ui.nav.replacements', icon: 'edit', permission: 'variables.replacements',
  search: async (q, signal) => (await api.get('/replacements', { query: { q, limit: 5 }, signal, background: true })).items.map(r => ({ title: r.name, sub: r.description, href: path(r.id) })),
});

async function create(ctx) {
  const f = form({ fields: [
    { name: 'name', type: 'text', label: 'variables.field.name', maxLength: 100 },
    { name: 'purpose', type: 'radio', cards: true, label: 'variables.replacement.purpose', default: 'values', options: options('variables.replacement.purpose', ['values', 'connections']) },
  ] });
  const r = await dialog({
    title: t('variables.replacement.create'), icon: 'edit', size: 'wide', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await api.post('/replacements', { ...v.values, match: v.values.purpose === 'connections' ? 'part' : 'whole' }); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
  if (r) ctx.navigate(path(r.id));
}

const list = {
  id: 'variables.replacements', route: LIST, nav: { section: 'data', label: 'ui.nav.replacements', icon: 'edit', order: 30, permission: 'variables.replacements' },
  render(el, ctx) {
    const add = { label: 'variables.replacement.create', icon: 'plus', kind: 'primary', onClick: () => create(ctx) };
    const tables = dataList({
      id: 'replacements', ctx, path: '/replacements', live: 'replacements', sort: 'name', href: (r) => path(r.id), label: t('ui.nav.replacements'),
      columns: [
        { key: 'name', label: 'variables.field.name', primary: true, sort: true, minWidth: 170 },
        { key: 'purpose', label: 'variables.replacement.purpose', sort: true, width: 180, hideBelow: 600, render: (r) => t('variables.replacement.purpose.' + r.purpose), under: (r) => t('variables.replacement.purpose.' + r.purpose) },
        { key: 'entryCount', label: 'variables.replacement.entries', width: 110, align: 'end', format: 'integer', hideBelow: 420 },
        { key: 'enabled', label: 'variables.field.state', width: 130, hideBelow: 500, render: (r) => statusDot(r.enabled ? 'good' : 'off', t(r.enabled ? 'security.status.active' : 'security.status.disabled')) },
        { key: 'description', label: 'variables.field.description', width: 260, hideBelow: 950 },
        { key: 'updatedAt', label: 'variables.connection.updated', sort: true, sortDesc: true, width: 150, format: 'dateTime', hideBelow: 1100 },
      ],
      filters: [{ name: 'purpose', type: 'select', label: 'variables.replacement.purpose', pinned: true, options: ['values', 'connections'].map(p => ({ value: p, label: 'variables.replacement.purpose.' + p })) }],
      empty: { icon: 'edit', title: t('variables.replacement.empty'), text: t('variables.replacement.intro'), actions: [add] },
      bulk: [{ id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, confirm: bulkDelete('/replacements', 'variables.replacement.delete', 'variables.replacement.deleteText'), run: (ids) => api.post('/replacements/bulk', { action: 'delete', ids }) }],
    });
    ctx.onQuery(tables.applyQuery);
    el.append(pageHeader({ title: t('ui.nav.replacements'), subtitle: t('variables.replacement.intro'), actions: [add] }), tables);
  },
};

/**
 * Zeilen aus Suchtext und Ersatz. Bei geheimen Tabellen trägt jede Zeile einen Namen; ein leeres Feld lässt den gespeicherten Text stehen.
 * Einfügen mehrerer Zeilen aus einer Tabellenkalkulation füllt die Zeilen darunter.
 */
function entriesEditor(secret, onChange) {
  const names = [...(secret ? ['label'] : []), 'search', 'replacement'];
  const body = h('tbody');
  const root = /** @type {any} */ (h('div', { class: 'stack' }, h('table', { class: ['entry-table', secret && 'entry-secret'] },
    h('thead', {}, h('tr', {}, names.map(n => h('th', { scope: 'col' }, t('variables.replacement.' + n))), h('th', {}, h('span', { class: 'sr-only' }, t('ui.common.remove'))))), body)));
  let saved = [];
  /** @type {Array<{id: string|null, inputs: Record<string, HTMLInputElement>, row: HTMLElement, error: HTMLElement}>} */
  let rows = [];
  function make(e) {
    const error = h('div', { class: 'field-error', hidden: true });
    const row = { id: e.id || null, inputs: /** @type {any} */ ({}), row: null, error };
    for (const n of names) {
      const kept = secret && e.id && n !== 'label';
      const input = /** @type {HTMLInputElement} */ (h('input', { class: ['input', n !== 'label' && 'mono'], 'aria-label': t('variables.replacement.' + n), maxlength: '1000', autocomplete: 'off', spellcheck: 'false', type: kept || secret && n !== 'label' ? 'password' : 'text', placeholder: kept ? t('ui.form.unchanged') : undefined }));
      input.value = e[n] ?? '';
      input.addEventListener('input', () => { error.hidden = true; onChange(); });
      input.addEventListener('paste', (ev) => paste(ev, row, n));
      row.inputs[n] = input;
    }
    row.row = h('tr', {}, names.map(n => h('td', {}, row.inputs[n], n === names[0] ? error : null)), h('td', { class: 'entry-tools' }, button({ icon: 'close', title: 'ui.common.remove', kind: 'ghost', size: 'small', onClick: () => remove(row) })));
    return row;
  }
  function paste(ev, row, column) {
    const text = ev.clipboardData?.getData('text/plain') || '';
    if (!/[\t\n]/.test(text.trim())) return;
    ev.preventDefault();
    const at = rows.indexOf(row);
    text.replace(/\r/g, '').replace(/\n+$/, '').split('\n').forEach((line, i) => {
      if (!rows[at + i]) insert({});
      line.split('\t').forEach((cell, j) => { const n = names[names.indexOf(column) + j]; if (n) rows[at + i].inputs[n].value = cell; });
    });
    onChange();
  }
  function insert(e) { const r = make(e); rows.push(r); body.append(r.row); return r; }
  function remove(r) {
    const at = rows.indexOf(r);
    rows.splice(at, 1);
    r.row.remove();
    const next = rows[Math.min(at, rows.length - 1)];
    if (next) next.inputs[names[0]].focus(); else add.focus();
    onChange();
  }
  const add = button({ label: 'variables.replacement.addEntry', icon: 'plus', size: 'small', onClick: () => { insert({}).inputs[names[0]].focus(); onChange(); } });
  root.append(h('div', { class: 'row' }, add, h('span', { class: 'muted small' }, t('variables.replacement.pasteHelp'))));
  root.setValue = (entries) => { saved = entries || []; rows = []; body.replaceChildren(); saved.forEach(insert); if (!saved.length) insert({}); };
  const raw = () => rows.map(r => ({ id: r.id, ...Object.fromEntries(names.map(n => [n, r.inputs[n].value])) })).filter(r => r.id || names.some(n => r[n]));
  root.isDirty = () => !sameValue(raw(), saved.map(e => ({ id: e.id, ...Object.fromEntries(names.map(n => [n, e[n] ?? ''])) })));
  root.getValue = () => raw().map(({ id, label, search, replacement }) => ({ id: id || undefined, label: label || undefined, search: secret && id && !search ? undefined : search, replacement: secret && id && !replacement ? undefined : replacement }));
  root.raw = raw;
  /**
   * Nach dem Speichern: Als gespeichert gilt, was abgeschickt wurde (raw() von da); neue Zeilen bekommen ihre Kennung aus der Antwort.
   * Was seitdem getippt wurde, bleibt stehen, auch die Schreibmarke.
   */
  root.settle = (sent, next) => {
    if (sameValue(raw(), sent)) { root.setValue(next); return; }
    const open = sent.map((e, i) => ({ ...e, id: e.id || next[i]?.id || null, added: !e.id }));
    const like = (r, some) => open.findIndex(e => (r.id ? r.id === e.id : e.added && names[some ? 'some' : 'every'](n => e[n] === r.inputs[n].value && (!some || e[n]))));
    for (const some of [false, true]) {
      for (const r of rows) {
        const i = like(r, some);
        if (i < 0) continue;
        const [was] = open.splice(i, 1);
        r.id = was.id;
        // Geheimes steht nach dem Speichern nicht mehr im Feld
        if (secret) for (const n of names.slice(1)) if (r.inputs[n].value === was[n]) r.inputs[n].value = '';
      }
    }
    saved = next;
  };
  /** Neuer Stand vom Server; eigene Änderungen an den Zeilen bleiben. */
  root.rebase = (next) => {
    const mine = root.isDirty() ? raw() : null;
    if (mine && sameValue(saved, next)) return;
    root.setValue(next);
    // Zeilen, die es nicht mehr gibt, kommen als neue wieder; ihre Kennung gilt nicht mehr.
    if (mine) root.setRaw(mine.map(m => (next.some(e => e.id === m.id) ? m : { ...m, id: null })));
  };
  root.setRaw = (list_) => { rows = []; body.replaceChildren(); list_.forEach(insert); };
  /** Fehler der Schnittstelle zu „entries[3].search“; liefert, was übrig bleibt. */
  root.setErrors = (fields) => {
    const filled = rows.filter(r => r.id || names.some(n => r.inputs[n].value));
    const rest = {};
    for (const [name, errors] of Object.entries(fields)) {
      const m = /^entries\[(\d+)\]\.(\w+)/.exec(name);
      const row = m && filled[Number(m[1])];
      if (!row) { rest[name] = errors; continue; }
      row.error.textContent = [errors].flat().map(x => t(x.key, x.args)).join(' ');
      row.error.hidden = false;
      row.inputs[m[2]]?.focus();
    }
    return rest;
  };
  return root;
}

const detail = {
  id: 'variables.replacement', parent: 'variables.replacements', route: LIST + '/:id', permission: 'variables.replacements', narrow: true,
  async render(el, ctx) {
    const url = '/replacements/' + seg(ctx.params.id);
    let item = await api.get(url, { signal: ctx.signal });
    const secret = item.purpose === 'connections';
    ctx.title(item.name);
    const values = (r) => ({ name: r.name, description: r.description, match: r.match, ignoreCase: r.ignoreCase });
    const update = () => bar.update();
    const f = form({ columns: 2, values: values(item), onChange: update, fields: [
      { name: 'name', type: 'text', label: 'variables.field.name', maxLength: 100 },
      { name: 'description', type: 'text', label: 'variables.field.description', maxLength: 1000, optional: true },
      { name: 'match', type: 'select', label: 'variables.replacement.match', options: ['whole', 'part'].map(m => ({ value: m, label: 'variables.replacement.match.' + m })), help: 'variables.replacement.matchHelp' },
      { name: 'ignoreCase', type: 'bool', label: 'variables.replacement.ignoreCase' },
    ] });
    const entries = entriesEditor(secret, update);
    entries.setValue(item.entries);
    const isDirty = () => f.isDirty() || entries.isDirty();
    const bar = saveBar({
      ctx, isDirty, onReset: () => { f.reset(); entries.setValue(item.entries); }, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
      onSave: async () => {
        if (!f.getValues().ok) return;
        try {
          const [sent, rows] = [f.raw(), entries.raw()];
          const next = await api.patch(url, { ...f.changes(), ...(entries.isDirty() ? { entries: entries.getValue() } : {}) }, { version: item.version });
          f.settle(sent);
          entries.settle(rows, next.entries);
          apply(next, true);
          toast(t('ui.common.saved'), 'success');
        } catch (e) {
          if (!e.fields) throw e;
          const rest = entries.setErrors(e.fields);
          return Object.keys(rest).length ? throwRest(f, Object.assign(e, { fields: rest })) : false;
        }
      },
    });
    const head = h('div');
    function apply(r, keep = false) {
      item = r;
      if (keep) f.rebase(values(r)); else f.markSaved(values(r));
      if (keep) entries.rebase(r.entries); else entries.setValue(r.entries);
      bar.update();
      draw();
    }
    const draw = () => keepFocus(head, () => replace(head, breadcrumb([{ text: t('ui.nav.replacements'), href: ctx.listHref(LIST) }, { text: item.name }]),
      pageHeader({ title: item.name, icon: 'edit', subtitle: h('span', { class: 'row' }, chipList([t('variables.replacement.purpose.' + item.purpose)]), statusDot(item.enabled ? 'good' : 'off', t(item.enabled ? 'security.status.active' : 'security.status.disabled'))), actions: [
        { label: item.enabled ? 'security.disable' : 'security.enable', icon: item.enabled ? 'block' : 'check', focus: 'enabled', onClick: toggle },
        { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: remove }] }),
      secret ? notice('info', t('variables.replacement.secretText')) : null), document.getElementById('main'));
    async function toggle() {
      try {
        const r = await api.patch(url, { enabled: !item.enabled }, { version: item.version });
        if (isDirty()) { item = { ...item, enabled: r.enabled, version: r.version }; draw(); } else apply(r);
      } catch (e) { toast(e); }
    }
    async function remove() {
      if (!await confirmDelete('/replacements', [item.id], t('variables.replacement.delete'), t('variables.replacement.deleteNamed', { name: item.name }))) return;
      try { await api.del(url, { version: item.version }); ctx.guard(() => false); toast(t('variables.replacement.deleted', { name: item.name }), 'success'); ctx.navigate(ctx.listHref(LIST)); } catch (e) { toast(e); }
    }
    const refresh = async () => {
      try {
        const r = await api.get(url, { signal: ctx.signal, background: true });
        if (r.version !== item.version) { if (isDirty()) bar.outdated(); else apply(r); }
      } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    };
    ctx.onDispose(live.on('replacements', (d) => { if (d?.id === item.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    draw();
    bar.update();
    el.append(head, card({ body: f }), card({ title: t('variables.replacement.entries'), body: entries }), ...(secret ? [] : [tryCard(url, isDirty), usageCard(ctx, '/replacements', [item.id])]), bar);
  },
};

/** Probiert die gespeicherte Tabelle an einem Wert aus. */
function tryCard(url, isDirty) {
  const out = h('div', { 'aria-live': 'polite' });
  const f = form({ fields: [{ name: 'value', type: 'text', label: 'variables.replacement.tryValue', mono: true, maxLength: 4000, optional: true, hideOptional: true }] });
  const go = button({ label: 'variables.replacement.try', icon: 'play', type: 'submit' });
  const el = h('form', { class: 'stack', novalidate: true }, h('p', { class: 'muted' }, t('variables.replacement.tryText')), f, h('div', { class: 'row' }, go), out);
  el.addEventListener('submit', async (e) => {
    e.preventDefault();
    try {
      const r = await api.post(url + '/test', { value: f.getValues().values.value ?? '' });
      replace(out, h('div', { class: 'secret-box' }, h('code', { class: 'mono' }, r.output || '–'), chip(t(r.changed ? 'variables.replacement.changed' : 'variables.replacement.same'), { tone: r.changed ? 'good' : undefined })), isDirty() ? h('p', { class: 'muted small' }, t('variables.replacement.trySaved')) : null);
    } catch (x) { toast(x); }
  });
  return card({ title: t('variables.replacement.try'), body: el });
}

export default [list, detail];
