// SPDX-License-Identifier: MIT
// Web-Anwendungen verwalten: Wege, Zustände und Bausteine, die mehrere Seiten brauchen.

import { t, h, replace, api, button, can, chip, confirm, debounce, dialog, errorNotice, field, icon, isAbort, loading, notice, seg, statusDot, store, table, uniqueId } from '../kit.js';
import { groupPath, printerGroups } from './printers-common.js';

export const LIST = '#/anwendungen';
export const STATIONS = '#/arbeitsplaetze';
export const appHref = (id) => LIST + '/' + seg(id);
export const stationHref = (id) => STATIONS + '/' + seg(id);

const STATES = { draft: 'off', active: 'good', withdrawn: 'warning' };

/** Zustand einer Anwendung mit dem Hinweis auf Änderungen, die noch niemand sieht. */
export const appState = (a) => h('span', { class: 'row' }, statusDot(STATES[a.state], t('webapps.state.' + a.state)), a.changed && a.state !== 'draft' ? chip(t('webapps.changed'), { tone: 'warning' }) : null, a.broken ? chip(t('webapps.broken'), { tone: 'critical', icon: 'alert' }) : null);

/**
 * Führt eine Änderung aus, die vielen Personen auf einmal Zugang geben kann: Der Server fragt dann zurück, und wir die Person.
 * @template T
 * @param {(confirmed: boolean) => Promise<T>} send
 * @returns {Promise<T|null>} null, wenn die Person es sich anders überlegt
 */
export async function withConsent(send) {
  try { return await send(false); } catch (e) {
    if (e?.key !== 'webapps.confirmMany') throw e;
    return await confirm({ title: t('webapps.many.title'), text: t('webapps.confirmMany', e.args), confirmLabel: 'webapps.many.confirm' }) ? send(true) : null;
  }
}

/**
 * Liste gewählter Dinge mit Symbol, Zusatz und Knopf zum Entfernen.
 * @param {{items: Array<{id: string, name: string, sub?: string, icon: string, problem?: string|null, extra?: Node|null}>, editable: boolean, empty: string,
 *   onRemove: (id: string) => void}} o empty und problem: fertige Texte
 */
export function chosenList(o) {
  if (!o.items.length) return h('p', { class: 'muted chosen-empty' }, o.empty);
  return h('ul', { class: 'chosen' }, o.items.map(x => h('li', {}, icon(x.icon, { size: 18 }), h('span', { class: 'chosen-text' }, h('span', {}, x.name), x.sub ? h('span', { class: 'muted small' }, x.sub) : null, x.problem ? h('span', { class: 'small critical-text' }, x.problem) : null), x.extra || null,
    o.editable ? button({ icon: 'close', size: 'small', kind: 'ghost', focus: 'remove:' + x.id, attrs: { 'aria-label': t('ui.common.removeNamed', { name: x.name }), title: t('ui.common.removeNamed', { name: x.name }) }, onClick: () => o.onRemove(x.id) }) : null)));
}

/**
 * Mehrere Einträge aus einer Tabelle wählen.
 * @param {{title: string, intro?: string, rows: object[], columns: object[], empty: object, taken?: string[]}} o title: fertig; intro: Schlüssel; taken: fehlen in der Liste
 * @returns {Promise<object[]|null>}
 */
async function pickRows(o) {
  const rows = o.rows.filter(r => !o.taken?.includes(r.id));
  let keys = [];
  const list = table({ columns: o.columns, rows, key: 'id', selectable: true, label: o.title, maxHeight: '50vh', empty: o.empty, onSelectionChange: (k) => { keys = k; } });
  return dialog({
    title: o.title, size: 'wide', icon: 'printer', isDirty: () => false, body: h('div', { class: 'stack' }, o.intro ? h('p', { class: 'muted' }, t(o.intro)) : null, list),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.add', kind: 'primary', submit: true, onClick: () => rows.filter(r => keys.includes(r.id)) }],
  }).closed;
}

/** Recht an einem Drucker: das an seiner Gruppe, ohne Gruppe das allgemeine. */
const mayPrint = (groups, groupId) => store.me.administrator || (groupId ? groups.find(g => g.id === groupId)?.rights.includes('print') : store.me.defaultPrinterGroupRights.includes('print'));

/** Drucker wählen, auf denen man selbst drucken darf: Andere kann niemand freigeben. */
export async function pickPrinters(taken) {
  const [printers, groups] = await Promise.all([api.all('/printers', { query: { sort: 'name' } }), printerGroups()]);
  return pickRows({
    title: t('webapps.printers.add'), intro: 'webapps.printers.addText', taken, rows: printers.filter(p => mayPrint(groups, p.group?.id)), empty: { icon: 'printer', title: t('webapps.printers.noMore'), compact: true },
    columns: [{ key: 'name', label: 'printers.field.name', minWidth: 160 }, { key: 'group', label: 'printers.field.group', value: (p) => p.group?.name, width: 170, hideBelow: 520 }, { key: 'location', label: 'printers.field.location', width: 180, hideBelow: 640 }],
  });
}

/** Druckergruppen wählen. */
export async function pickPrinterGroups(taken) {
  const groups = await printerGroups();
  return pickRows({
    title: t('webapps.printers.addGroup'), intro: 'webapps.printers.addGroupText', taken, rows: groups.filter(g => mayPrint(groups, g.id)), empty: { icon: 'folder', title: t('webapps.printers.noMoreGroups'), compact: true },
    columns: [{ key: 'name', label: 'printers.field.group', value: groupPath, minWidth: 200 }, { key: 'printerCount', label: 'ui.nav.printers', align: 'end', width: 100, value: (g) => g.counts?.total ?? g.printerCount }],
  });
}

/**
 * Auswahlfeld mit Beschriftung.
 * @param {{label: string, help?: string, value?: string|null, options: Array<{value: string, text: string}>, empty?: string, onChange: (value: string|null) => void}} o
 *   label, help und empty: Schlüssel; ein Wert, den es nicht mehr gibt, bleibt sichtbar
 */
export function choice(o) {
  const options = !o.value || o.options.some(x => x.value === o.value) ? o.options : [{ value: o.value, text: t('webapps.data.gone', { name: o.value }) }, ...o.options];
  const select = /** @type {HTMLSelectElement} */ (h('select', { class: 'input' }, h('option', { value: '' }, t(o.empty || 'ui.form.choose')), options.map(x => h('option', { value: x.value }, x.text))));
  select.value = o.value || '';
  select.addEventListener('change', () => o.onChange(select.value || null));
  return field(t(o.label), select, { help: o.help ? t(o.help) : undefined });
}

/**
 * Zuordnung „Spalte → Feld“ in mehreren Zeilen.
 * @param {{label: string, help: string, add: string, columns: string[], fields: Array<{name: string, label: string}>, values: Array<{column: string, field: string}>, onChange: () => void}} o Schlüssel
 */
export function pairsEditor(o) {
  const list = h('div', { class: 'pairs' });
  const id = uniqueId('pairs');
  const root = /** @type {any} */ (h('div', { class: 'field field-wide', role: 'group', 'aria-labelledby': id }, h('div', { class: 'field-label', id }, t(o.label)), h('div', { class: 'field-help' }, t(o.help)), list,
    h('div', {}, button({ label: o.add, icon: 'plus', size: 'small', onClick: () => { o.values.push({ column: '', field: '' }); draw(); /** @type {HTMLElement} */ (list.lastElementChild?.querySelector('select'))?.focus(); } }))));
  const select = (value, items, label, set) => {
    const el = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', 'aria-label': t(label) }, h('option', { value: '' }, t(label)), items.map(x => h('option', { value: x.value }, x.text)), value && !items.some(x => x.value === value) ? h('option', { value }, t('webapps.data.gone', { name: value })) : null));
    el.value = value;
    el.addEventListener('change', () => { set(el.value); o.onChange(); });
    return el;
  };
  function draw() {
    replace(list, o.values.map((p, i) => h('div', { class: 'pair' }, select(p.column, o.columns.map(c => ({ value: c, text: c })), 'webapps.data.column', (v) => { p.column = v; }), icon('arrowRight', { size: 16 }),
      select(p.field, o.fields.map(f => ({ value: f.name, text: f.label })), 'webapps.data.field', (v) => { p.field = v; }), button({ icon: 'close', size: 'small', kind: 'ghost', title: 'ui.common.remove', onClick: () => { o.values.splice(i, 1); draw(); o.onChange(); } }))));
  }
  draw();
  root.setValues = (values) => { o.values = values; draw(); };
  /** Vollständige Zeilen; halb ausgefüllte zählen als Fehler. */
  root.read = () => ({ ok: o.values.every(p => !p.column === !p.field), pairs: o.values.filter(p => p.column && p.field).map(p => ({ column: p.column, field: p.field })) });
  return root;
}

/**
 * Bedingungen „Spalte gleich Feld“ oder „Spalte gleich fester Wert“ in mehreren Zeilen.
 * @param {{label: string, help: string, columns: string[], fields: Array<{name: string, label: string}>, values: Array<{column: string, field: string|null, value: string|null}>, onChange?: () => void}} o Schlüssel
 */
export function filtersEditor(o) {
  const FIXED = '\u0000'; // kein Feld heißt so
  const rows = o.values.map(x => ({ column: x.column, field: x.field || (x.value == null ? '' : FIXED), value: x.value || '' }));
  const list = h('div', { class: 'pairs' });
  const id = uniqueId('filters');
  const changed = () => o.onChange?.();
  const select = (value, items, label, set) => {
    const el = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', 'aria-label': t(label) }, h('option', { value: '' }, t(label)), items.map(x => h('option', { value: x.value }, x.text)), value && !items.some(x => x.value === value) ? h('option', { value }, t('webapps.data.gone', { name: value })) : null));
    el.value = value;
    el.addEventListener('change', () => { set(el.value); changed(); });
    return el;
  };
  const text = (x) => {
    const el = /** @type {HTMLInputElement} */ (h('input', { type: 'text', class: 'input', maxlength: '2000', 'aria-label': t('webapps.filter.value'), placeholder: t('webapps.filter.value') }));
    el.value = x.value;
    el.addEventListener('input', () => { x.value = el.value; changed(); });
    return el;
  };
  function draw() {
    replace(list, rows.map((x, i) => h('div', { class: ['pair', x.field === FIXED && 'has-value'] }, select(x.column, o.columns.map(c => ({ value: c, text: c })), 'webapps.data.column', (v) => { x.column = v; }), h('span', { class: 'pair-is' }, '='),
      select(x.field, [{ value: FIXED, text: t('webapps.filter.fixed') }, ...o.fields.map(f => ({ value: f.name, text: f.label }))], 'webapps.filter.compare', (v) => { x.field = v; draw(); if (v === FIXED) /** @type {HTMLElement} */ (list.children[i].querySelector('input'))?.focus(); }),
      x.field === FIXED ? text(x) : null, button({ icon: 'close', size: 'small', kind: 'ghost', title: 'ui.common.remove', onClick: () => { rows.splice(i, 1); draw(); changed(); } }))));
  }
  draw();
  const root = /** @type {any} */ (h('div', { class: 'field field-wide', role: 'group', 'aria-labelledby': id }, h('div', { class: 'field-label', id }, t(o.label)), h('div', { class: 'field-help' }, t(o.help)), list,
    h('div', {}, button({ label: 'webapps.lookup.addFilter', icon: 'plus', size: 'small', onClick: () => { rows.push({ column: '', field: '', value: '' }); draw(); /** @type {HTMLElement} */ (list.lastElementChild?.querySelector('select'))?.focus(); } }))));
  /** Vollständige Bedingungen; halb ausgefüllte zählen als Fehler. */
  root.read = () => ({
    ok: rows.every(x => !x.column && !x.field || (x.column && x.field && (x.field !== FIXED || x.value.trim()))),
    filters: rows.filter(x => x.column && x.field).map(x => (x.field === FIXED ? { column: x.column, field: null, value: x.value.trim() } : { column: x.column, field: x.field, value: null })),
  });
  /** Spalten, nach denen gefiltert wird. */
  root.columns = () => rows.filter(x => x.column && x.field).map(x => x.column);
  return root;
}

/**
 * Warnt, wenn ein Wert in mehreren verschiedenen Zeilen steht: Dann muss der Bediener die Zeile wählen, und ein Scan allein genügt nicht.
 * @param {() => object|null} question Angaben für /webapps/data-check; null: Es gibt nichts zu prüfen
 */
export function duplicateWarning(question) {
  const el = /** @type {any} */ (h('div', { role: 'status' }));
  let run = null;
  el.check = debounce(async () => {
    run?.abort();
    const body = question();
    if (!body) { replace(el); return; }
    run = new AbortController();
    try {
      const { ambiguous, more } = await api.post('/webapps/data-check', body, { signal: run.signal, background: true });
      replace(el, ambiguous.length ? notice('warning', t(more ? 'webapps.data.ambiguousMore' : 'webapps.data.ambiguous', { column: body.column, values: ambiguous.map(x => '„' + x + '“').join(', ') })) : null);
    } catch (e) { if (!isAbort(e)) { replace(el); console.warn(e); } }
  }, 300);
  return el;
}

/**
 * Datenverbindung und Tabelle wählen; darunter zeichnet draw die Angaben zu den Spalten.
 * @param {{connections: object[], value: {connectionId: string, table: string|null}, draw: (columns: string[], first: boolean) => Node, signal?: AbortSignal}} o
 *   first: Es sind die Spalten der gespeicherten Quelle, nicht einer neu gewählten
 */
export function sourceEditor(o) {
  const state = { connectionId: o.value.connectionId || null, table: o.value.table || null };
  const tables = h('div');
  const body = h('div', { class: 'stack' });
  const root = /** @type {any} */ (h('div', { class: 'stack' }, o.connections.length ? h('div', { class: 'form form-2' }, choice({ label: 'webapps.data.connection', value: state.connectionId, options: o.connections.map(c => ({ value: c.id, text: c.name })), onChange: (v) => { state.connectionId = v; state.table = null; loadTables(false); } }), tables)
    : notice('info', t('webapps.data.noConnection'), can('variables.connections') ? { label: 'webapps.data.toConnections', icon: 'arrowRight', onClick: () => { location.hash = '#/daten/verbindungen'; } } : null), body));
  let run = 0;
  const url = () => '/connections/' + seg(state.connectionId);
  async function loadTables(first) {
    const now = ++run;
    replace(tables);
    replace(body);
    if (!state.connectionId) return;
    if (o.connections.find(c => c.id === state.connectionId)?.kind === 'csv') { loadColumns(first); return; }
    replace(body, loading());
    try {
      const { items } = await api.get(url() + '/tables', { signal: o.signal });
      if (now !== run) return;
      if (!state.table && items.length === 1) state.table = items[0].name;
      replace(tables, choice({ label: 'webapps.data.table', value: state.table, options: items.map(x => ({ value: x.name, text: x.name })), onChange: (v) => { state.table = v; loadColumns(false); } }));
      replace(body);
      if (state.table) loadColumns(first);
    } catch (e) { if (now === run && !isAbort(e)) replace(body, errorNotice(e, () => loadTables(first))); }
  }
  async function loadColumns(first) {
    const now = ++run;
    replace(body, loading());
    try {
      const { items } = await api.get(url() + '/columns', { query: { table: state.table || undefined }, signal: o.signal });
      if (now === run) replace(body, o.draw(items.map(c => c.name), first));
    } catch (e) { if (now === run && !isAbort(e)) replace(body, errorNotice(e, () => loadColumns(first))); }
  }
  root.read = () => ({ ...state });
  loadTables(true);
  return root;
}
