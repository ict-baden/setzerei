// SPDX-License-Identifier: MIT
// Rechte einer Rolle: allgemeine Rechte nach Bereichen und Ausnahmen je Ordner oder Druckergruppe. Beschreibung: ui/KIT.md.

import { t } from '../i18n.js';
import { icon } from '../icons.js';
import { matchQuery, mergeList, mergeTargetRights } from '../util.js';
import { h, add, replace, uniqueId } from './dom.js';
import { button, chip, emptyState, notice, registerFilter } from './controls.js';
import { dialog } from './dialog.js';
import { tree, treeFromList } from './tree.js';

/** Alles, was ein Recht mitbringt (transitiv), aus dem Katalog des Servers. */
export function closure(items, key, field = 'requires') {
  const by = new Map(items.map(p => [p.key, p]));
  const out = new Set();
  const open = [key];
  while (open.length) for (const r of by.get(open.pop())?.[field] || []) if (!out.has(r)) { out.add(r); open.push(r); }
  return out;
}

/** Setzt oder entfernt ein Recht samt Folgen: Voraussetzungen kommen dazu, Rechte, die darauf bauen, fallen weg. */
export function withRight(items, value, key, on, field = 'requires') {
  const next = new Set(value);
  if (on) { next.add(key); for (const k of closure(items, key, field)) next.add(k); }
  else { next.delete(key); for (const p of items) if (next.has(p.key) && closure(items, p.key, field).has(key)) next.delete(p.key); }
  return items.filter(p => next.has(p.key)).map(p => p.key);
}

/**
 * Allgemeine Rechte nach Bereichen, mit Suche und Schalter je Bereich.
 * @param {{catalog: {areas: object[], permissions: object[]}, value: string[], disabled?: boolean, onChange?: (value: string[]) => void}} o
 * @returns {HTMLElement & {getValue: () => string[], setValue: (v: string[]) => void, rebase: (base: string[], next: string[]) => void}}
 *   rebase überträgt die eigenen Änderungen gegenüber base auf den neueren Stand next
 */
export function permissionMatrix(o) {
  const all = o.catalog.permissions;
  let value = [...o.value];
  let query = '';
  const boxes = new Map();
  const groups = [];
  const search = /** @type {HTMLInputElement} */ (h('input', { type: 'search', class: 'input', placeholder: t('ui.rights.search'), 'aria-label': t('ui.rights.search'), autocomplete: 'off', spellcheck: 'false' }));
  const none = h('div', { hidden: true }, emptyState({ icon: 'filter', title: t('ui.table.noMatch'), compact: true }));
  const list = h('div', { class: 'rights' });
  const count = h('span', { class: 'tbl-count', role: 'status' });
  const root = /** @type {any} */ (h('div', { class: 'stack' }, h('div', { class: 'tbl-bar' }, h('div', { class: 'search-box' }, icon('search', { size: 15 }), search, h('kbd', { class: 'kbd' }, '/')), count), list, none));
  registerFilter(search);

  function change(next) {
    value = next;
    sync();
    o.onChange?.(value);
  }
  for (const area of o.catalog.areas) {
    const items = all.filter(p => p.area === area.id);
    if (!items.length) continue;
    const head = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', disabled: !!o.disabled, 'aria-label': t('ui.rights.wholeArea', { area: t(area.labelKey) }) }));
    head.addEventListener('change', () => { let next = value; const on = head.checked; for (const p of items) next = withRight(all, next, p.key, on); change(next); });
    const rows = items.map((p) => {
      const id = uniqueId('perm');
      const box = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', id, disabled: !!o.disabled, 'aria-describedby': id + '-d', dataset: { permission: p.key } }));
      box.addEventListener('change', () => change(withRight(all, value, p.key, box.checked)));
      boxes.set(p.key, box);
      const needs = p.requires?.length ? t('ui.rights.includes', { names: p.requires.map(k => t('security.permission.' + k)).join(', ') }) : '';
      const row = h('label', { class: 'right-row', for: id }, box, h('span', { class: 'right-text' },
        h('span', { class: 'right-name' }, t(p.labelKey), p.elevated ? chip(t('ui.rights.elevated'), { tone: 'warning', icon: 'shield', title: t('ui.rights.elevatedHelp') }) : null),
        h('span', { class: 'field-help', id: id + '-d' }, [t(p.descriptionKey), needs].filter(Boolean).join(' '))));
      return { el: row, text: [t(p.labelKey), t(p.descriptionKey), p.key, t(area.labelKey)].join(' ') };
    });
    const n = h('span', { class: 'muted small' });
    const el = h('section', { class: 'right-area' }, h('div', { class: 'right-head' }, head, h('h3', {}, t(area.labelKey)), n), h('div', { class: 'right-list' }, rows.map(r => r.el)));
    groups.push({ el, head, items, rows, n });
    list.append(el);
  }
  function sync() {
    const have = new Set(value);
    for (const [k, box] of boxes) box.checked = have.has(k);
    for (const g of groups) {
      const on = g.items.filter(p => have.has(p.key)).length;
      g.head.checked = on === g.items.length;
      g.head.indeterminate = on > 0 && on < g.items.length;
      g.n.textContent = t('ui.rights.count', { on, total: g.items.length });
    }
    count.textContent = t('ui.rights.count', { on: have.size, total: all.length });
  }
  search.addEventListener('input', () => {
    query = search.value;
    for (const g of groups) {
      for (const r of g.rows) r.el.hidden = !matchQuery(r.text, query);
      g.el.hidden = g.rows.every(r => r.el.hidden);
    }
    none.hidden = groups.some(g => !g.el.hidden);
  });
  root.getValue = () => [...value];
  root.setValue = (v) => { value = [...v]; sync(); };
  root.rebase = (base, next) => {
    const merged = mergeList(base, value, next);
    // was ein Recht voraussetzt, gehört auch nach dem Zusammenführen dazu
    root.setValue(merged.reduce((v, key) => withRight(all, v, key, true), merged));
  };
  sync();
  return root;
}

/**
 * Rechte an Ordnern oder Druckergruppen: Vorgabe der Rolle und Ausnahmen. Eine Ausnahme ersetzt den geerbten Satz und gilt
 * für alles darunter; eine Ausnahme ohne Haken heißt „kein Zugriff“.
 * @param {{rights: Array<{key: string, labelKey: string, descriptionKey: string, implies: string[]}>, targets: Array<{id: string, parentId: string|null, name: string}>,
 *   value: {default: string[], overrides: Array<{id: string, name: string|null, rights: string[]}>}, disabled?: boolean, kind: 'folder'|'printerGroup',
 *   onChange?: (value: object) => void}} o
 * @returns {HTMLElement & {getValue: () => {default: string[], overrides: Array<{id: string, rights: string[]}>}, setValue: (v: object) => void,
 *   rebase: (base: object, next: object) => void}} rebase überträgt die eigenen Änderungen gegenüber base auf den neueren Stand next
 */
export function targetRights(o) {
  let value = structuredClone(o.value);
  const parents = new Map(o.targets.map(x => [x.id, x]));
  const root = /** @type {any} */ (h('div', { class: 'stack' }));
  const pathOf = (id) => {
    const names = [];
    for (let n = parents.get(id), i = 0; n && i < 50; n = parents.get(n.parentId), i++) names.unshift(n.name);
    return names.join(' / ');
  };
  function change(fn, focus) {
    fn();
    draw();
    if (focus) /** @type {HTMLElement} */ (root.querySelector('[data-focus="' + CSS.escape(focus) + '"]'))?.focus();
    o.onChange?.(root.getValue());
  }
  function row(id, name, rights, set, onRemove) {
    return h('tr', {}, h('th', { scope: 'row' }, h('span', { class: 'row' }, name, rights.length ? null : chip(t('ui.rights.noAccess'), { tone: 'critical' }))), o.rights.map((r) => {
      const key = id + ':' + r.key;
      return h('td', {}, h('input', { type: 'checkbox', class: 'check', checked: rights.includes(r.key), disabled: !!o.disabled, 'data-focus': key, 'aria-label': t('ui.rights.cell', { right: t(r.labelKey), target: typeof name === 'string' ? name : name.textContent }),
        onchange: (e) => { const on = e.currentTarget.checked; change(() => set(withRight(o.rights, rights, r.key, on, 'implies')), key); } }));
    }), o.disabled ? null : h('td', {}, onRemove ? button({ icon: 'trash', title: 'ui.rights.removeException', kind: 'ghost', size: 'small', onClick: onRemove }) : null));
  }
  function draw() {
    const sorted = value.overrides.map(x => ({ x, path: pathOf(x.id) || x.name || '' })).sort((a, b) => a.path.localeCompare(b.path));
    replace(root,
      h('div', { class: 'tbl-scroll' }, h('table', { class: 'tbl-table rights-table' },
        h('thead', {}, h('tr', {}, h('th', { scope: 'col' }, t(o.kind === 'folder' ? 'ui.rights.folder' : 'ui.rights.printerGroup')), o.rights.map(r => h('th', { scope: 'col', title: t(r.descriptionKey) }, t(r.labelKey))), o.disabled ? null : h('th', { scope: 'col' }, h('span', { class: 'sr-only' }, t('ui.table.actions'))))),
        h('tbody', {}, row('default', h('strong', {}, t(o.kind === 'folder' ? 'ui.rights.allFolders' : 'ui.rights.allPrinterGroups')), value.default, (v) => { value.default = v; }, null),
          sorted.map(({ x, path }) => row(x.id, path || t('ui.rights.gone'), x.rights, (v) => { x.rights = v; }, () => change(() => { value.overrides = value.overrides.filter(y => y !== x); }, 'add')))))),
      o.disabled ? null : h('div', { class: 'row' }, button({ icon: 'plus', label: 'ui.rights.addException', focus: 'add', disabled: !o.targets.length, onClick: addException }),
        o.targets.length ? null : h('span', { class: 'muted small' }, t(o.kind === 'folder' ? 'ui.rights.noFolders' : 'ui.rights.noPrinterGroups'))),
      h('details', { class: 'help' }, h('summary', {}, t('ui.rights.explain')), h('p', { class: 'muted small' }, t('ui.rights.exceptionHelp')),
        h('dl', { class: 'kv' }, o.rights.map(r => [h('dt', {}, t(r.labelKey)), h('dd', {}, t(r.descriptionKey))]))));
  }
  async function addException() {
    const taken = new Set(value.overrides.map(x => x.id));
    let picked = null;
    const source = treeFromList(o.targets);
    const error = h('div', { 'aria-live': 'polite' });
    const view = tree({ ...source, label: t(o.kind === 'folder' ? 'ui.rights.folder' : 'ui.rights.printerGroup'), maxHeight: '45vh', onSelect: (n) => { picked = n; replace(error); }, aside: (n) => (taken.has(n.id) ? chip(t('ui.rights.hasException')) : null) });
    await dialog({
      title: t('ui.rights.addException'), icon: 'shield', body: h('div', { class: 'stack' }, view, error),
      actions: [{ label: 'ui.common.cancel', value: null }, {
        label: 'ui.common.add', kind: 'primary', submit: true,
        onClick: () => {
          if (!picked || taken.has(picked.id)) { replace(error, notice('warning', t(picked ? 'ui.rights.alreadyThere' : 'ui.rights.pickFirst'))); return false; }
          change(() => { value.overrides.push({ id: picked.id, name: picked.name, rights: [...value.default] }); }, 'add');
          return true;
        },
      }],
    }).closed;
  }
  root.getValue = () => ({ default: [...value.default], overrides: value.overrides.map(x => ({ id: x.id, rights: [...x.rights] })) });
  root.setValue = (v) => { value = structuredClone(v); draw(); };
  root.rebase = (base, next) => root.setValue(mergeTargetRights(base, value, next));
  draw();
  return root;
}

/** Rechte als Text, z. B. „Sehen, Lesen“; leer: „kein Zugriff“. prefix: security.folderRight oder security.printerRight. */
export function rightsText(rights, prefix) {
  return rights?.length ? rights.map(r => t(prefix + '.' + r)).join(', ') : t('ui.rights.noAccess');
}

/**
 * Tatsächliche Rechte mit Herkunft (Antwort von GET /users/{id}/access), nur zum Lesen.
 * @param {{catalog: object, access: object, roleName: (role: object) => string}} o
 */
export function accessView(o) {
  const via = new Map(o.access.permissions.map(p => [p.key, p.roles]));
  const root = h('div', { class: 'stack' });
  const part = (title, x, prefix) => h('section', { class: 'right-area' }, h('div', { class: 'right-head' }, h('h3', {}, title)),
    h('dl', { class: 'kv right-kv' }, h('dt', {}, t('ui.rights.standard')), h('dd', {}, rightsText(x.default, prefix)), x.overrides.map(r => [h('dt', {}, r.name || t('ui.rights.gone')), h('dd', {}, rightsText(r.rights, prefix))])));
  if (o.access.administrator) add(root, notice('info', t('ui.rights.isAdministrator')));
  const areas = o.catalog.areas.map(a => ({ a, items: o.catalog.permissions.filter(p => p.area === a.id && via.has(p.key)) })).filter(x => x.items.length);
  if (!areas.length) add(root, emptyState({ icon: 'shield', title: t('ui.rights.nothing'), compact: true }));
  add(root, areas.map(({ a, items }) => h('section', { class: 'right-area' }, h('div', { class: 'right-head' }, h('h3', {}, t(a.labelKey))),
    h('ul', { class: 'right-have' }, items.map(p => h('li', {}, icon('check', { size: 14 }), h('span', { title: t(p.descriptionKey) }, t(p.labelKey)),
      o.access.administrator ? null : h('span', { class: 'muted small' }, via.get(p.key).map(o.roleName).join(', '))))))),
  part(t('ui.rights.folders'), o.access.folders, 'security.folderRight'), part(t('ui.rights.printerGroups'), o.access.printerGroups, 'security.printerRight'));
  return root;
}
