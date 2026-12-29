// SPDX-License-Identifier: MIT
// Eingabemaske einer Web-Anwendung: Felder ordnen, beschriften und vorbelegen, Werte nachschlagen, Datensätze zur Auswahl. Alles bleibt Entwurf.

import { t, h, replace, announce, button, card, chip, dialog, emptyState, form, icon, keepFocus, notice } from '../kit.js';
import { maskRows, moved, pairByName } from '../webapps-input.js';
import { inputOf } from './printing-print.js';
import { choice, duplicateWarning, filtersEditor, pairsEditor, sourceEditor } from './webapps-common.js';

const NEW_FIELD = (name) => ({ name, label: null, help: null, mode: 'ask', required: false, value: null, choices: [], lookup: null });
const labelOf = (row) => row.setup?.label || row.variable?.label || row.name;

/** Auswahl aus einer Datenverbindung für ein Feld. read(): Angaben oder ein Schlüssel, was fehlt. */
function lookupEditor(o) {
  const v = o.value || { connectionId: '', table: null, column: '', labelColumn: null, filters: [], fill: [], strict: true };
  let filters = null;
  let fill = null;
  let columns = [];
  const strict = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'switch', role: 'switch', checked: v.strict }));
  // Unterscheiden sich gleiche Werte nur in Spalten, die nichts ausfüllen, ist es für den Druck dieselbe Zeile.
  const warning = duplicateWarning(() => {
    const s = source.read();
    const filled = fill?.read().pairs.map(p => p.column) || [];
    return s.connectionId && v.column && filled.length ? { ...s, column: v.column, columns: filled, within: filters.columns() } : null;
  });
  const source = sourceEditor({
    connections: o.connections, value: v, draw: (names, first) => {
      columns = names;
      const others = o.fields.filter(f => f.name.toLowerCase() !== o.name.toLowerCase());
      if (!first) {
        v.column = pairByName(names, [{ name: o.name, label: o.label }])[0]?.column || '';
        v.labelColumn = null;
        v.filters = [];
        v.fill = pairByName(names.filter(c => c !== v.column), others);
      }
      const all = names.map(c => ({ value: c, text: c }));
      filters = filtersEditor({ label: 'webapps.lookup.filters', help: 'webapps.lookup.filtersHelp', columns: names, fields: others, values: v.filters, onChange: () => warning.check() });
      fill = pairsEditor({ label: 'webapps.lookup.fill', help: 'webapps.lookup.fillHelp', add: 'webapps.lookup.addFill', columns: names, fields: others, values: v.fill.map(p => ({ ...p })), onChange: () => warning.check() });
      warning.check();
      return h('div', { class: 'stack' }, h('div', { class: 'form form-2' }, choice({ label: 'webapps.lookup.column', help: 'webapps.lookup.columnHelp', value: v.column, options: all, onChange: (x) => { v.column = x || ''; warning.check(); } }),
        choice({ label: 'webapps.lookup.labelColumn', help: 'webapps.lookup.labelColumnHelp', value: v.labelColumn, options: all, empty: 'webapps.lookup.noLabel', onChange: (x) => { v.labelColumn = x; } })),
      h('label', { class: 'switch-row' }, strict, h('span', { class: 'choice-text' }, h('span', {}, t('webapps.lookup.strict')), h('span', { class: 'field-help' }, t('webapps.lookup.strictHelp')))), fill, filters, warning);
    },
  });
  return {
    el: source,
    read() {
      const s = source.read();
      if (!s.connectionId || !columns.length || !v.column) return { problem: 'webapps.lookup.incomplete' };
      const a = filters.read();
      const b = fill.read();
      if (!a.ok || !b.ok) return { problem: 'webapps.data.pairIncomplete' };
      return { lookup: { ...s, column: v.column, labelColumn: v.labelColumn, filters: a.filters, fill: b.pairs, strict: strict.checked } };
    },
  };
}

/** Ein Feld bearbeiten. Liefert die neuen Angaben, 'reset' oder null. */
function editField(row, o) {
  const setup = row.setup || NEW_FIELD(row.name);
  const variable = row.variable;
  const closed = !!variable?.choicesOnly; // die Vorlage nimmt nur Werte ihrer eigenen Liste
  const refused = closed && setup.value && !variable.choices.includes(setup.value);
  const f = form({
    columns: 2, values: { ...setup, value: refused ? null : setup.value, choices: setup.choices || [], useLookup: !!setup.lookup },
    onChange: () => { lookupBox.hidden = !showsLookup(); },
    fields: [
      { name: 'mode', type: 'radio', cards: true, wide: true, label: 'webapps.mask.mode', options: ['ask', 'readOnly', 'hidden'].map(x => ({ value: x, label: 'webapps.mask.' + x, help: 'webapps.mask.' + x + 'Help' })) },
      { name: 'label', type: 'text', label: 'webapps.mask.label', optional: true, hideOptional: true, maxLength: 200, placeholder: undefined, example: variable?.label || row.name, visibleIf: (v) => v.mode !== 'hidden' },
      { name: 'help', type: 'text', label: 'webapps.mask.help', help: 'webapps.mask.helpHelp', optional: true, hideOptional: true, maxLength: 500, visibleIf: (v) => v.mode === 'ask' },
      closed ? { name: 'value', type: 'select', label: 'webapps.mask.value', help: 'webapps.mask.valueHelp', optional: true, hideOptional: true, options: variable.choices.map(x => ({ value: x, text: x })) }
        : { name: 'value', type: 'text', label: 'webapps.mask.value', help: 'webapps.mask.valueHelp', optional: true, hideOptional: true, maxLength: Math.min(variable?.maxLength || 2000, 2000), example: variable?.default || undefined },
      { name: 'required', type: 'bool', label: 'webapps.mask.required', help: variable?.required ? 'webapps.mask.requiredAlready' : 'webapps.mask.requiredHelp', visibleIf: (v) => v.mode === 'ask', locked: !!variable?.required },
      { name: 'choices', type: 'chips', wide: true, label: 'webapps.mask.choices', help: 'webapps.mask.choicesHelp', optional: true, hideOptional: true, max: 500, visibleIf: (v) => v.mode === 'ask' && !v.useLookup },
      { name: 'useLookup', type: 'bool', wide: true, label: 'webapps.mask.useLookup', help: 'webapps.mask.useLookupHelp', visibleIf: (v) => v.mode === 'ask' && (o.connections || setup.lookup), locked: !o.connections },
    ],
  });
  const showsLookup = () => { const v = f.raw(); return !!o.connections && v.mode === 'ask' && v.useLookup; };
  const lookup = o.connections ? lookupEditor({ connections: o.connections, value: setup.lookup ? structuredClone(setup.lookup) : null, name: row.name, label: labelOf(row), fields: o.fields }) : null;
  const lookupBox = h('fieldset', { class: 'sub-fields' }, h('legend', {}, t('webapps.lookup.title')), lookup?.el);
  lookupBox.hidden = !showsLookup();
  return dialog({
    title: t('webapps.mask.edit', { name: labelOf(row) }), icon: 'edit', size: 'wide', body: h('div', { class: 'stack' }, h('p', { class: 'muted small' }, t('webapps.mask.nameInTemplate', { name: row.name })), f, lookupBox),
    actions: [row.setup ? { label: variable ? 'webapps.mask.reset' : 'ui.common.remove', icon: 'undo', value: 'reset' } : null, { label: 'ui.common.cancel', value: null }, { label: 'ui.common.apply', kind: 'primary', submit: true, onClick: () => {
      const v = f.getValues();
      if (!v.ok) return false;
      const all = f.raw();
      let found = o.connections ? null : setup.lookup;
      if (showsLookup()) {
        const r = lookup.read();
        if (r.problem) throw t(r.problem);
        found = r.lookup;
      }
      const { useLookup, ...rest } = v.values;
      const choices = useLookup ? [] : rest.choices || setup.choices || [];
      const value = rest.value || null;
      const foreign = closed ? choices.filter(x => !variable.choices.includes(x)) : [];
      if (foreign.length) { f.setError('choices', t('webapps.mask.choiceRefused', { value: foreign[0], choices: variable.choices.join(', ') })); return false; }
      if (value && choices.length && !choices.includes(value)) { f.setError('value', t('webapps.valueNotInChoices')); return false; }
      return { ...setup, ...rest, label: rest.label || null, help: rest.help || null, value, choices, required: all.mode === 'ask' && !!all.required, lookup: all.mode === 'ask' && useLookup ? found : null };
    } }].filter(Boolean),
  }).closed;
}

/** Datensätze einrichten. Liefert die neuen Angaben oder null. */
function editRecords(records, o) {
  const v = records ? structuredClone(records) : { connectionId: '', table: null, keyColumn: '', columns: [], fields: [], filters: [], quantityColumn: null };
  let names = [];
  let pairs = null;
  let filters = null;
  let shown = null;
  const source = sourceEditor({
    connections: o.connections, value: v, draw: (columns, first) => {
      names = columns;
      if (!first) Object.assign(v, { keyColumn: columns[0] || '', columns: columns.slice(0, 5), fields: pairByName(columns, o.fields), filters: [], quantityColumn: null });
      const all = columns.map(c => ({ value: c, text: c }));
      pairs = pairsEditor({ label: 'webapps.records.fields', help: 'webapps.records.fieldsHelp', add: 'webapps.lookup.addFill', columns, fields: o.fields, values: v.fields.map(p => ({ ...p })), onChange: () => warning.check() });
      filters = filtersEditor({ label: 'webapps.records.filters', help: 'webapps.records.filtersHelp', columns, fields: o.fields, values: v.filters || [], onChange: () => warning.check() });
      warning.check();
      shown = form({ values: { columns: v.columns }, fields: [{ name: 'columns', type: 'multi', scroll: true, label: 'webapps.records.columns', help: 'webapps.records.columnsHelp', options: all.map(x => ({ value: x.value, text: x.text })), optional: true, hideOptional: true }] });
      return h('div', { class: 'stack' }, h('div', { class: 'form form-2' }, choice({ label: 'webapps.records.keyColumn', help: 'webapps.records.keyColumnHelp', value: v.keyColumn, options: all, onChange: (x) => { v.keyColumn = x || ''; warning.check(); } }),
        choice({ label: 'webapps.records.quantityColumn', help: 'webapps.records.quantityColumnHelp', value: v.quantityColumn, options: all, empty: 'webapps.records.noQuantity', onChange: (x) => { v.quantityColumn = x; warning.check(); } })), pairs, filters, shown, warning);
    },
  });
  const warning = duplicateWarning(() => {
    const s = source.read();
    const used = pairs ? [...pairs.read().pairs.map(p => p.column), v.quantityColumn].filter(Boolean) : [];
    return s.connectionId && v.keyColumn && used.length ? { ...s, column: v.keyColumn, columns: used, within: filters.columns() } : null;
  });
  return dialog({
    title: t('webapps.records.title'), icon: 'table', size: 'wide', body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('webapps.records.text')), source),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.apply', kind: 'primary', submit: true, onClick: () => {
      const s = source.read();
      if (!s.connectionId || !names.length || !v.keyColumn) throw t('webapps.records.incomplete');
      const p = pairs.read();
      if (!p.ok) throw t('webapps.data.pairIncomplete');
      if (!p.pairs.length) throw t('webapps.recordsWithoutField');
      const where = filters.read();
      if (!where.ok) throw t('webapps.data.pairIncomplete');
      const own = where.filters.find(x => x.field && p.pairs.some(y => y.field.toLowerCase() === x.field.toLowerCase()));
      if (own) throw t('webapps.filterFromRecord', { name: own.field });
      const { columns } = shown.raw();
      return { ...s, keyColumn: v.keyColumn, columns: names.filter(c => columns.includes(c)), fields: p.pairs, filters: where.filters, quantityColumn: v.quantityColumn };
    } }],
  }).closed;
}

/** Füllt die Tabelle dieses Feld? Dann gibt es dafür kein Eingabefeld. */
const fromRecords = (draft, name) => !!draft.records?.fields.some(f => f.field.toLowerCase() === name.toLowerCase());

/** So sieht die Maske für einen Bediener aus. */
function sampleForm(draft, variables) {
  const rows = maskRows(draft.fields, variables).filter(r => !fromRecords(draft, r.name)).filter(r => (r.variable && (r.setup || draft.options.showOtherFields)) || (r.setup && !variables.length)).filter(r => r.setup?.mode !== 'hidden');
  if (!rows.length) return null;
  return form({ fields: rows.map((r, i) => {
    const s = r.setup || {};
    const choices = s.choices?.length ? s.choices : r.variable?.choices || [];
    const { spec } = inputOf({ name: r.name, label: labelOf(r), description: s.help, type: r.variable?.type || 'text', required: s.required || !!r.variable?.required, default: s.value ?? r.variable?.default ?? '', choices, choicesOnly: !!choices.length, allowed: 'any' }, i);
    return { ...spec, validate: undefined, optional: s.mode === 'readOnly' ? false : spec.optional, locked: s.mode === 'readOnly', lockedHint: s.mode === 'readOnly' ? 'webapps.run.fixed' : undefined };
  }) });
}

/**
 * Reiter „Eingabemaske“.
 * @param {{editable: boolean, connections: () => Promise<object[]|null>, change: (part: object) => void}} o connections: null, wenn man sie nicht sehen darf; change: übernimmt Teile des Entwurfs
 * @returns {HTMLElement & {draw: (draft: object, variables: object, references: object) => void}}
 */
export function maskPanel(o) {
  const main = h('div', { class: 'stack' });
  const side = h('aside', { class: 'stack' });
  const root = /** @type {any} */ (h('div', { class: 'with-aside aside-half' }, main, side));
  let draft = null;
  let variables = null;
  let references = {};

  const allFields = () => maskRows(draft.fields, variables.items).map(r => ({ name: r.name, label: labelOf(r) === r.name ? r.name : labelOf(r) + ' (' + r.name + ')' }));
  /** Die Reihenfolge gilt nur für eingerichtete Felder; wer umordnet, richtet deshalb alle bis dahin ein. */
  function move(from, to) {
    const rows = moved(maskRows(draft.fields, variables.items), from, to);
    const last = Math.max(rows.findLastIndex(r => r.setup), from, to);
    o.change({ fields: rows.slice(0, last + 1).map(r => r.setup || NEW_FIELD(r.name)) });
    announce(t('webapps.mask.moved', { name: labelOf(rows[to]), position: to + 1 }));
  }
  async function edit(row) {
    const next = await editField(row, { connections: await o.connections(), fields: allFields() });
    if (!next) return;
    const at = draft.fields.findIndex(f => f.name === row.setup?.name);
    // Unveränderte Felder folgen den eingerichteten. Damit beim Bearbeiten nichts springt, sind auch die davor eingerichtet, wenn sie sichtbar sind.
    const before = at < 0 && draft.options.showOtherFields ? maskRows(draft.fields, variables.items).slice(draft.fields.length).map(r => r.name) : [];
    if (next === 'reset') o.change({ fields: at < draft.fields.length - 1 && draft.options.showOtherFields && row.variable ? draft.fields.map((f, i) => (i === at ? NEW_FIELD(f.name) : f)) : draft.fields.filter((_, i) => i !== at) });
    else o.change({ fields: at < 0 ? [...draft.fields, ...before.slice(0, before.indexOf(row.name)).map(NEW_FIELD), next] : draft.fields.map((f, i) => (i === at ? next : f)) });
  }
  /** Was an einem Feld anders ist als in der Vorlage. */
  function marks(r) {
    const s = r.setup;
    const v = r.variable;
    if (v && fromRecords(draft, r.name)) return [chip(t('webapps.mask.fromData', { name: references[draft.records.connectionId]?.name || '–' }), { icon: 'table' })];
    if (!v && variables.items.length) return [chip(t('webapps.mask.unknown'), { tone: 'warning', icon: 'alert' })];
    if (!s) return draft.options.showOtherFields ? [h('span', { class: 'muted small' }, t('webapps.mask.asTemplate'))] : [chip(t('webapps.mask.notShown'), { icon: 'eyeOff' })];
    return [
      s.mode === 'hidden' ? chip(t('webapps.mask.hidden'), { icon: 'eyeOff' }) : s.mode === 'readOnly' ? chip(t('webapps.mask.readOnly'), { icon: 'lock' }) : null,
      s.mode === 'ask' && (s.required || v?.required) ? chip(t('webapps.mask.required')) : null,
      s.value ? chip(t(s.mode === 'ask' ? 'webapps.mask.startsWith' : 'webapps.mask.always', { value: s.value })) : null,
      s.lookup ? chip(t('webapps.mask.fromData', { name: references[s.lookup.connectionId]?.name || '–' }), { icon: 'table' }) : s.choices.length ? chip(t('webapps.mask.choiceCount', { count: s.choices.length }), { icon: 'list' }) : null,
    ];
  }
  function fieldRow(r, i, count) {
    const name = labelOf(r);
    const act = (ic, key, to, off) => button({ icon: ic, size: 'small', kind: 'ghost', focus: r.name + ':' + key, disabled: off, attrs: { 'aria-label': t(key, { name }), title: t(key, { name }) }, onClick: () => move(i, to) });
    return h('li', { class: [(!r.setup && !draft.options.showOtherFields) || r.setup?.mode === 'hidden' || fromRecords(draft, r.name) ? 'is-off' : ''] }, h('span', { class: 'mask-text' }, h('strong', {}, name), name !== r.name ? h('span', { class: 'muted small' }, r.name) : null, h('span', { class: 'mask-marks' }, marks(r))),
      o.editable ? h('span', { class: 'mask-actions' }, act('chevronUp', 'ui.list.moveUp', i - 1, i === 0), act('chevronDown', 'ui.list.moveDown', i + 1, i === count - 1), button({ label: 'ui.common.edit', size: 'small', focus: r.name + ':edit', attrs: { 'aria-label': t('webapps.mask.edit', { name }) }, onClick: () => edit(r) })) : null);
  }
  function drawRecords() {
    const r = draft.records;
    const place = r ? [references[r.connectionId]?.name, r.table].filter(Boolean).join(' · ') : null;
    return card({ title: t('webapps.records.title'), className: 'card-plain', actions: !o.editable ? [] : r ? [{ label: 'ui.common.edit', focus: 'records:edit', onClick: records }, { label: 'ui.common.remove', icon: 'trash', kind: 'quiet', focus: 'records:remove', onClick: () => o.change({ records: null }) }] : [{ label: 'webapps.records.setUp', icon: 'table', focus: 'records:new', onClick: records }],
      body: r ? h('p', {}, t('webapps.records.summary', { source: place || '–', count: r.fields.length })) : h('p', { class: 'muted' }, t('webapps.records.none')) });
  }
  async function records() {
    const connections = await o.connections();
    if (!connections) { await dialog({ title: t('webapps.records.title'), size: 'small', body: notice('info', t('webapps.data.noRight')), actions: [{ label: 'ui.common.close', submit: true, value: null }] }).closed; return; }
    const next = await editRecords(draft.records, { connections, fields: allFields() });
    if (next) o.change({ records: next });
  }

  root.draw = (nextDraft, nextVariables, nextReferences) => {
    [draft, variables, references] = [nextDraft, nextVariables, nextReferences];
    const rows = maskRows(draft.fields, variables.items);
    const others = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'switch', role: 'switch', checked: draft.options.showOtherFields, disabled: !o.editable, 'data-focus': 'others', onchange: () => o.change({ options: { ...draft.options, showOtherFields: others.checked } }) }));
    keepFocus(main, () => replace(main, card({ title: t('webapps.mask.title'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('webapps.mask.intro')),
      variables.more ? notice('info', t('webapps.mask.more')) : null,
      rows.length ? h('ol', { class: 'mask-list' }, rows.map((r, i) => fieldRow(r, i, rows.length))) : emptyState({ icon: 'edit', title: t(draft.sources.length ? 'webapps.mask.none' : 'webapps.mask.noTemplates'), compact: true }),
      h('label', { class: 'switch-row' }, others, h('span', { class: 'choice-text' }, h('span', {}, t('webapps.mask.showOthers')), h('span', { class: 'field-help' }, t('webapps.mask.showOthersHelp'))))) }), drawRecords()));
    const sample = sampleForm(draft, variables.items);
    replace(side, card({ title: h('span', { class: 'row' }, icon('eye', { size: 16 }), t('webapps.mask.preview')), body: sample ? h('div', { class: 'stack' }, h('p', { class: 'muted small' }, t(draft.records ? 'webapps.mask.previewRecords' : 'webapps.mask.previewText')), h('div', { class: 'mask-sample' }, sample)) : h('p', { class: 'muted' }, t(draft.records ? 'webapps.mask.previewRecords' : 'webapps.mask.previewNone')) }));
  };
  return root;
}
