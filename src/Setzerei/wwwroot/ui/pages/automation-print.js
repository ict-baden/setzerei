// SPDX-License-Identifier: MIT
// Abschnitt Drucken einer Automatik: welche Vorlage auf welchem Drucker, unter welcher Bedingung, welcher Wert in welches Feld. Daneben das
// fertige Etikett zum Beispiel.

import { t, h, replace, api, button, card, chip, debounce, dialog, emptyState, errorText, fmt, form, icon, isAbort, notice, preview, prompt, uniqueId } from '../kit.js';
import { fileHref, pickFile } from '../library.js';
import { fromField, literal, newStep, plain, sameName, suggestValues } from '../automation-model.js';
import { errorLines, fieldText } from './automation-common.js';
import { insertButton, section, systemFieldName } from './automation-editor.js';
import { previewProblem, templateName } from './printing-common.js';

const OPERATORS = ['equals', 'notEquals', 'oneOf', 'contains', 'startsWith', 'endsWith', 'greater', 'less', 'empty', 'notEmpty'];
const FORM_TIME = 60_000;

/** Felder einer Vorlage; kurz zwischengespeichert, denn jeder Abschnitt fragt danach. */
const forms = new Map();
function formOf(id, signal) {
  const hit = forms.get(id);
  if (hit && Date.now() - hit.at < FORM_TIME) return hit.promise;
  const promise = api.get('/print/form', { query: { template: id }, signal, background: true });
  promise.catch(() => forms.delete(id));
  forms.set(id, { at: Date.now(), promise });
  return promise;
}

/**
 * Woher ein Wert kommt: eine Auswahl aus festen Vorgaben, Feldern der Daten, Angaben des Servers, eigenem Text und Formel; nur die letzten beiden
 * haben ein Eingabefeld.
 * @param {{state: object, rule: object|null, none?: string, fixed?: Array<{value: string, text: string}>, fixedLabel?: string, label: string, number?: boolean, onChange: (rule: object|null) => void}} o
 *   none: fertiger Text für „keine Angabe“; ohne ihn ist eine nötig
 */
function ruleInput(o) {
  const { state } = o;
  let { rule } = o;
  const names = () => state.fieldNames();
  const select = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', 'aria-label': o.label }));
  const text = /** @type {HTMLInputElement} */ (h('input', { type: 'text', class: 'input', 'aria-label': t('automation.value.textOf', { field: o.label }), maxlength: 4000, autocomplete: 'off', spellcheck: 'false' }));
  const entry = h('div', { class: 'input-with' }, text, insertButton(state, () => text, () => rule?.kind));
  const extras = button({ icon: 'settings', title: 'automation.value.more', kind: 'ghost', size: 'small', onClick: async () => { const next = await transformDialog(state, rule, o.label); if (next) { rule = next; o.onChange(rule); draw(); } } });
  const marks = h('div', { class: 'chips' });
  function key() {
    if (!rule) return 'none';
    if (rule.kind === 'field') return 'field:' + rule.source;
    const value = plain(rule);
    if (rule.kind === 'text' && o.fixed && value != null) { const hit = o.fixed.find(x => x.value === value || x.text === value); if (hit) return 'fixed:' + hit.value; if (!value) return ''; }
    return rule.kind;
  }
  function draw() {
    const now = key();
    const fields = names();
    const group = (label, options) => (options.length ? h('optgroup', { label }, options) : null);
    const own = rule?.kind === 'field' && !fields.includes(rule.source) && !state.options.systemFields.includes(rule.source) ? [rule.source] : [];
    replace(select, o.none ? h('option', { value: 'none' }, o.none) : now === '' || now === 'none' ? h('option', { value: '' }, t('ui.form.choose')) : null,
      o.fixed ? group(o.fixedLabel, [...o.fixed, ...(rule?.kind === 'text' && plain(rule) && !o.fixed.some(x => x.value === plain(rule) || x.text === plain(rule)) ? [] : [])].map(x => h('option', { value: 'fixed:' + x.value }, x.text))) : null,
      group(t('automation.fromData'), [...fields, ...own].map(n => h('option', { value: 'field:' + n }, n))),
      h('option', { value: 'text' }, t(o.number ? 'automation.value.number' : 'automation.value.text')), h('option', { value: 'formula' }, t('automation.value.formula')),
      group(t('automation.fromServer'), state.options.systemFields.map(n => h('option', { value: 'field:' + n }, systemFieldName(n)))));
    select.value = now;
    entry.hidden = !['text', 'formula'].includes(now);
    if (document.activeElement !== text) text.value = rule?.source ?? '';
    text.classList.toggle('mono', now === 'formula');
    text.placeholder = now === 'formula' ? 'UPPER([Artikel])' : o.number ? '1' : '';
    extras.hidden = !rule;
    const set = rule ? [rule.replacements ? t('automation.value.replaced', { name: rule.replacements }) : null, rule.case !== 'keep' && rule.case ? t('automation.value.case.' + rule.case) : null, rule.maxLength ? t('automation.value.cut', { max: rule.maxLength }) : null, rule.whenEmpty ? t('automation.value.whenEmptyChip', { text: rule.whenEmpty }) : null].filter(Boolean) : [];
    replace(marks, set.map(x => chip(x)));
    marks.hidden = !set.length;
  }
  select.addEventListener('change', () => {
    const [kind, ...rest] = select.value.split(':');
    const value = rest.join(':');
    const keep = rule ? { trim: rule.trim, dropControl: rule.dropControl, replacements: rule.replacements, case: rule.case, maxLength: rule.maxLength, whenEmpty: rule.whenEmpty } : {};
    rule = kind === 'none' || !kind ? null : kind === 'field' ? { ...keep, ...fromField(value) } : kind === 'fixed' ? literal(value) : { ...keep, kind, source: rule?.kind === kind ? rule.source : kind === 'text' && rule?.kind === 'field' ? `{${rule.source}}` : kind === 'formula' && rule?.kind === 'field' ? `[${rule.source}]` : '' };
    o.onChange(rule);
    draw();
    if (!entry.hidden) text.focus();
  });
  text.addEventListener('input', () => { rule = { ...rule, source: text.value }; o.onChange(rule); });
  const el = /** @type {any} */ (h('div', { class: 'rule' }, h('div', { class: 'rule-row' }, select, extras), entry, marks));
  el.refresh = () => { if (document.activeElement !== select) draw(); };
  draw();
  return el;
}

/** Seltener gebrauchte Umrechnungen eines Werts. */
function transformDialog(state, rule, label) {
  const f = form({ columns: 2, values: { trim: true, case: 'keep', ...rule }, fields: [
    { name: 'replacements', type: 'select', label: 'automation.value.replacements', help: 'automation.value.replacementsHelp', optional: true, hideOptional: true, options: [...new Set([...state.options.replacements.map(x => x.name), rule.replacements].filter(Boolean))], wide: true },
    { name: 'case', type: 'select', label: 'automation.value.case', options: ['keep', 'upper', 'lower'].map(value => ({ value, label: 'automation.value.case.' + value })) },
    { name: 'maxLength', type: 'int', label: 'automation.value.maxLength', min: 1, max: 100000, optional: true, hideOptional: true, width: 'short' },
    { name: 'whenEmpty', type: 'text', label: 'automation.value.whenEmpty', help: 'automation.value.whenEmptyHelp', optional: true, hideOptional: true, maxLength: 1000, wide: true },
    { name: 'trim', type: 'bool', label: 'automation.value.trim' }, { name: 'dropControl', type: 'bool', label: 'automation.value.dropControl' },
  ] });
  return dialog({ title: t('automation.value.moreTitle', { field: label }), icon: 'settings', body: f, actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.apply', kind: 'primary', submit: true, onClick: () => { const v = f.getValues(); return v.ok && { ...rule, ...v.values }; } }] }).closed;
}

/**
 * Was gedruckt wird: ein oder mehrere Drucke mit Bedingung, Vorlage, Drucker, Menge und Werten.
 * @param {object} state
 * @param {{targets: object[]}} o targets: Drucker, auf denen gedruckt werden darf
 */
export function printSection(state, o) {
  /** Eingaben, deren Auswahl sich mit den Feldern der Vorschau ändert. */
  let live = [];
  const fieldLabel = (path) => ({ template: 'printing.field.template', printer: 'printing.field.printer', quantity: 'automation.quantity', copies: 'printing.field.copies', jobName: 'automation.jobName' })[path];
  const printers = o.targets.map(p => ({ value: p.id, text: p.name }));

  /** Schritte, deren Vorlage selbst keinen Drucker nennt. */
  const printerless = new WeakSet();
  function rule(s, x, path, key, extra = {}) {
    const label = t(fieldLabel(key));
    const id = uniqueId('rule');
    const input = ruleInput({ state, rule: x[key], label, onChange: (v) => { x[key] = v ?? (key === 'template' ? literal('') : null); s.el.place(`${path}.${key}`)?.set(key === 'printer' && !v && printerless.has(x) ? t('automation.printer.none') : ''); state.changed(); }, ...extra });
    live.push(input);
    return h('div', { class: ['field', extra.wide && 'field-wide'] }, h('div', { class: 'field-label', id }, label), s.control(`${path}.${key}`, label, input), extra.help ? h('div', { class: 'field-help' }, t(extra.help)) : null);
  }

  function conditions(s, x, path) {
    if (!x.conditions.length) return h('div', { class: 'row' }, button({ label: 'automation.condition.add', icon: 'filter', size: 'small', onClick: () => { x.conditions.push({ field: state.fieldNames()[0] || '', operator: 'equals', value: '' }); s.redraw(); state.changed(); } }), h('span', { class: 'muted small' }, t('automation.condition.none')));
    return h('div', { class: 'stack' }, h('div', { class: 'row' }, h('strong', { class: 'small' }, t('automation.condition.title')), x.conditions.length > 1 ? select(['all', 'any'], x.anyCondition ? 'any' : 'all', 'automation.condition.', (v) => { x.anyCondition = v === 'any'; state.changed(); }, t('automation.condition.title')) : null),
      h('div', { class: 'entry-rows' }, x.conditions.map((c, i) => {
        const list = h('datalist', { id: uniqueId('known') }, state.fieldNames().map(n => h('option', { value: n })));
        const field = text(c.field, t('automation.condition.field'), (v) => { c.field = v; state.changed(); }, { list: list.id, placeholder: t('automation.condition.field') });
        const value = text(c.value, t('automation.condition.value'), (v) => { c.value = v; state.changed(); }, { placeholder: c.operator === 'oneOf' ? 'A; B; C' : t('automation.condition.value') });
        const operator = select(OPERATORS, c.operator, 'automation.operator.', (v) => { c.operator = v; value.hidden = ['empty', 'notEmpty'].includes(v); value.placeholder = v === 'oneOf' ? 'A; B; C' : t('automation.condition.value'); state.changed(); }, t('automation.condition.operator'));
        value.hidden = ['empty', 'notEmpty'].includes(c.operator);
        return h('div', { class: 'entry-row entry-condition' }, h('div', { class: 'entry-cell' }, s.control(`${path}.conditions[${i}].field`, t('automation.condition.field'), field), list), h('div', { class: 'entry-cell' }, operator), h('div', { class: 'entry-cell' }, s.control(`${path}.conditions[${i}].value`, t('automation.condition.value'), value)),
          button({ icon: 'trash', title: 'ui.common.remove', kind: 'ghost', size: 'small', className: 'entry-remove', onClick: () => { x.conditions.splice(i, 1); s.redraw(); state.changed(); } }));
      })), h('div', { class: 'row' }, button({ label: 'automation.condition.more', icon: 'plus', size: 'small', onClick: () => { x.conditions.push({ field: '', operator: 'equals', value: '' }); s.redraw(); state.changed(); } })));
  }
  const text = (value, label, set, extra = {}) => { const i = h('input', { type: 'text', class: 'input', value, 'aria-label': label, maxlength: 1000, autocomplete: 'off', spellcheck: 'false', ...extra }); i.addEventListener('input', () => set(i.value)); return i; };
  const select = (values, value, prefix, set, label) => { const i = h('select', { class: 'input', 'aria-label': label }, values.map(v => h('option', { value: v, selected: v === value }, t(prefix + v)))); i.addEventListener('change', () => set(i.value)); return i; };

  /** Vorlage: aus der Ablage gewählt oder in den Daten genannt. */
  function templateRow(s, x, path) {
    const id = plain(x.template);
    const fromData = x.template.kind !== 'text' || id == null;
    const choose = async () => {
      const file = await pickFile({ title: t('automation.template.pick'), kinds: ['template'] });
      if (!file) return;
      state.names.set(file.id, file.path || file.name);
      x.template = literal(file.id);
      s.redraw();
      state.changed();
    };
    const label = t('printing.field.template');
    if (fromData) return h('div', { class: 'stack' }, rule(s, x, path, 'template', { wide: true, help: 'automation.template.dataHelp' }), h('div', { class: 'row' }, button({ label: 'automation.template.fixed', icon: 'template', size: 'small', onClick: choose })));
    return h('div', { class: 'field' }, h('div', { class: 'field-label' }, label), s.control(path + '.template', label, h('div', { class: 'row' }, id ? h('a', { href: fileHref(id), target: '_blank', rel: 'noopener', class: 'template-link' }, icon('template', { size: 16 }), templateName(state.names.get(id) || t('automation.unknown'))) : null,
      button({ label: id ? 'automation.template.change' : 'automation.template.choose', icon: id ? null : 'template', kind: id ? undefined : 'primary', size: id ? 'small' : undefined, onClick: choose }),
      id ? null : button({ label: 'automation.template.fromData', kind: 'quiet', onClick: () => { x.template = fromField(state.format() === 'jobs' ? '$template' : ''); s.redraw(); state.changed(); } }))));
  }

  /** Zuordnung der Werte: je Feld der Vorlage eine Zeile. */
  function mapping(s, x, path, index) {
    const box = h('div', { class: 'stack' });
    const id = plain(x.template);
    const keyOf = (name) => Object.keys(x.values).find(k => k.toLowerCase() === name.toLowerCase());
    const row = (name, label, required, none, own) => {
      const now = keyOf(name);
      const shown = h('div', { class: 'map-value small', 'aria-live': 'off' });
      const input = ruleInput({ state, rule: now ? x.values[now] : null, label, none, onChange: (v) => { const k = keyOf(name) || name; if (v) x.values[k] = v; else delete x.values[k]; state.changed(); } });
      live.push(input);
      const refresh = () => {
        const job = state.preview?.jobs.find(j => j.step === index);
        const error = state.preview?.errors.find(e => e.step === index && Object.keys(e.fields || {}).some(k => k.toLowerCase() === name.toLowerCase()));
        const value = job?.values[0] && Object.entries(job.values[0]).find(([k]) => k.toLowerCase() === name.toLowerCase())?.[1];
        const bad = error && Object.entries(error.fields).find(([k]) => k.toLowerCase() === name.toLowerCase())[1].map(e => t(e.key, e.args)).join(' ');
        shown.classList.toggle('text-critical', !!bad);
        replace(shown, bad ? t('automation.map.record', { number: error.record, text: bad }) : value != null ? (value === '' ? h('span', { class: 'muted' }, t('automation.values.empty')) : value) : null);
      };
      refresh();
      rows.push(refresh);
      return h('div', { class: 'map-row' }, h('div', { class: 'map-name' }, h('span', {}, label), required ? h('span', { class: 'muted small' }, t('automation.map.required')) : null, own ? button({ icon: 'trash', title: 'ui.common.remove', kind: 'ghost', size: 'small', onClick: () => { delete x.values[keyOf(name)]; s.redraw(); state.changed(); } }) : null),
        s.control(`${path}.values.${now || name}`, label, input), shown);
    };
    const rows = [];
    live.push({ refresh: () => rows.forEach(f => f()) });
    const manual = (known = []) => {
      const others = Object.keys(x.values).filter(k => !known.some(f => f.name.toLowerCase() === k.toLowerCase()));
      return [others.map(k => row(k, k, false, undefined, true)), h('div', { class: 'row' }, button({ label: 'automation.map.add', icon: 'plus', size: 'small', onClick: async () => { const name = await prompt({ title: t('automation.map.add'), label: 'automation.map.name', maxLength: 100, confirmLabel: 'ui.common.add' }); if (name && !keyOf(name)) { x.values[name] = fromField(''); s.redraw(); state.changed(); } } }))];
    };
    if (!id) { replace(box, x.template.kind === 'text' && id === '' ? h('p', { class: 'muted' }, t('automation.map.templateFirst')) : [h('p', { class: 'muted small' }, t('automation.map.dynamic')), manual()]); return box; }
    formOf(id, state.ctx.signal).then((f) => {
      const fields = f.fields.filter(y => y.type !== 'heading');
      const auto = (name) => { const hit = x.matchNames && sameName(name, state.fieldNames()); return hit ? t('automation.map.same', { field: hit }) : t('automation.map.default'); };
      const offer = suggestValues(x, fields, state.fieldNames());
      const count = Object.keys(offer).length;
      replace(box, count ? notice('info', t('automation.map.suggest', { count, list: Object.entries(offer).slice(0, 5).map(([k, v]) => `${k} ← ${v.source}`).join(', ') }), { label: 'automation.map.apply', onClick: () => { Object.assign(x.values, offer); s.redraw(); state.changed(); } }) : null,
        fields.length ? h('div', { class: 'map' }, h('div', { class: 'map-row map-head' }, h('span', {}, t('automation.map.label')), h('span', {}, t('automation.map.from')), h('span', {}, t('automation.map.example'))), fields.map(y => row(y.name, y.label || y.name, y.required, auto(y.name)))) : h('p', { class: 'muted' }, t('automation.map.noFields')),
        Object.keys(x.values).some(k => !fields.some(y => y.name.toLowerCase() === k.toLowerCase())) ? manual(fields)[0] : null);
      if (f.printerId) printerless.delete(x); else printerless.add(x);
      if (!x.printer && !f.printerId) s.el.place(path + '.printer')?.set(t('automation.printer.none'));
    }).catch(e => { if (!isAbort(e)) replace(box, notice('error', errorText(e)), manual()); });
    return box;
  }

  function part(s, x, i, many) {
    const path = `steps[${i}]`;
    const { steps } = state.definition;
    const move = (d) => { steps.splice(i + d, 0, ...steps.splice(i, 1)); s.redraw(); state.changed(); };
    const usual = [{ value: '1', text: t('automation.quantity.one') }];
    return h('div', { class: many ? 'part' : 'stack' },
      many ? h('div', { class: 'part-head' }, h('h3', {}, t('automation.print.number', { number: i + 1 })), text(x.name || '', t('automation.print.name'), (v) => { x.name = v || null; state.changed(false); }, { placeholder: t('automation.print.name'), class: 'input print-name', maxlength: 100 }), h('span', { class: 'grow' }),
        button({ icon: 'chevronUp', title: 'automation.print.up', kind: 'ghost', size: 'small', disabled: i === 0, onClick: () => move(-1) }), button({ icon: 'chevronDown', title: 'automation.print.down', kind: 'ghost', size: 'small', disabled: i === steps.length - 1, onClick: () => move(1) }),
        button({ icon: 'trash', title: 'automation.print.remove', kind: 'ghost', size: 'small', onClick: () => { steps.splice(i, 1); s.redraw(); state.changed(); } })) : null,
      h('div', { class: 'stack' }, conditions(s, x, path),
        h('div', { class: 'form form-2' }, templateRow(s, x, path), rule(s, x, path, 'printer', { none: t('automation.printer.template'), fixed: printers, fixedLabel: t('automation.printer.list') }),
          rule(s, x, path, 'quantity', { none: usual[0].text, number: true, help: 'automation.quantityHelp' })),
        h('h3', { class: 'section-label' }, t('automation.map.title')), mapping(s, x, path, i),
        h('details', { class: 'more-fields' }, h('summary', {}, t('automation.more')), h('div', { class: 'form form-2' }, rule(s, x, path, 'copies', { none: usual[0].text, number: true, help: 'automation.copiesHelp' }), rule(s, x, path, 'jobName', { none: t('automation.jobName.auto') })),
          form({ columns: 2, values: x, fields: ['matchNames', 'combine', 'cutValues'].map(name => ({ name, type: 'bool', label: 'automation.print.' + name, help: `automation.print.${name}.help`, wide: true })), onChange: (name, v) => { x[name] = v[name]; state.changed(); } }))));
  }

  const el = section(state, (s) => {
    live = [];
    const { definition } = state;
    const many = definition.steps.length > 1;
    const conditional = many || definition.steps.some(x => x.conditions.length);
    return [definition.steps.map((x, i) => part(s, x, i, many)),
      s.control('steps', t('automation.section.print'), h('div', { class: 'row' }, button({ label: 'automation.print.add', icon: 'plus', size: 'small', onClick: () => { definition.steps.push(newStep()); s.redraw(); state.changed(); } }), h('span', { class: 'muted small' }, t('automation.print.addHelp')))),
      conditional ? s.form([many ? { name: 'allSteps', type: 'bool', label: 'automation.print.allSteps', help: 'automation.print.allStepsHelp', wide: true } : null, { name: 'skipUnmatched', type: 'bool', label: 'automation.print.skipUnmatched', help: 'automation.print.skipUnmatchedHelp', wide: true }]) : null];
  });
  let known = '';
  state.ctx.onDispose(state.watch(() => {
    // Kommen neue Felder dazu, ändern sich auch die Vorschläge und was „gleicher Name“ bedeutet.
    const names = state.fieldNames().join('\n');
    if (names !== known && !el.contains(document.activeElement)) { known = names; el.draw(); return; }
    known = names;
    for (const x of live) x.refresh();
  }));
  return el;
}

/** Das fertige Etikett zum Beispiel, mit dem, was insgesamt gedruckt würde. */
export function previewCard(state) {
  let at = 0;
  let run = null;
  const image = preview({ alt: t('automation.preview.title'), height: '300px' });
  const nav = h('div', { class: 'row' });
  const info = h('div', { class: 'stack', 'aria-live': 'polite' });
  const errors = h('div', { class: 'stack' });
  const labels = () => (state.preview?.jobs || []).flatMap((job, j) => job.values.map((_, r) => ({ job, j, r })));
  async function show() {
    run?.abort();
    const mine = run = new AbortController();
    const list = labels();
    const x = list[at];
    if (!x) { image.setSource(null); return; }
    try {
      const blob = await api.blob('/automations/preview/label', { body: state.request({ job: x.j, record: x.r }), query: { maxSize: 900 }, signal: mine.signal, background: true });
      if (mine === run) image.setSource(blob);
    } catch (e) { if (!isAbort(e) && mine === run) image.setMessage(previewProblem(e)); }
  }
  const later = debounce(show, 250);
  function draw() {
    const p = state.preview;
    const list = labels();
    at = Math.max(0, Math.min(at, list.length - 1));
    const step = (d) => { at += d; draw(); };
    const x = list[at];
    replace(nav, list.length > 1 ? [button({ icon: 'chevronLeft', title: 'automation.preview.previous', kind: 'ghost', size: 'small', disabled: at === 0, onClick: () => step(-1), focus: 'previous' }), h('span', { class: 'small' }, t('automation.preview.position', { at: at + 1, count: list.length })), button({ icon: 'chevronRight', title: 'automation.preview.next', kind: 'ghost', size: 'small', disabled: at >= list.length - 1, onClick: () => step(1), focus: 'next' })] : null,
      x ? h('span', { class: 'muted small' }, [templateName(x.job.template.name), printerText(x.job.printer)].filter(Boolean).join(' · ')) : null);
    // Solange die Vorlage noch nicht gewählt ist, ist das keine Störung, sondern der nächste Schritt.
    const waiting = state.definition.steps.every(x => plain(x.template) === '');
    const single = waiting ? [] : p?.errors.filter(e => e.record != null) || [];
    const whole = p?.errors.find(e => e.record == null);
    replace(info, !p || waiting ? null : h('p', { class: 'small' }, t('automation.preview.sum', { records: p.recordCount, jobs: p.jobCount, labels: p.labels }), p.skipped ? ' ' + t('automation.preview.skipped', { count: p.skipped }) : ''));
    replace(errors, whole && (state.format() === 'none' || p.records.length) ? notice('error', errorLines(whole)) : null, single.length ? notice('warning', [h('p', {}, t('automation.preview.errors', { count: single.length })), h('ul', { class: 'plain-list small' }, single.slice(0, 5).map(e => h('li', {}, h('strong', {}, t('automation.record', { number: e.record })), ': ', Object.entries(e.fields || {}).length ? Object.entries(e.fields).slice(0, 3).map(([k, v]) => fieldText(k, v)).join(' ') : errorText(e.error))))]) : null);
    empty.hidden = !!list.length;
    image.hidden = !list.length;
    replace(empty, emptyState({ icon: 'template', compact: true, title: t(waiting ? 'automation.preview.noTemplate' : state.hasSample() ? 'automation.preview.none' : 'automation.preview.noSample') }));
    later();
  }
  const printerText = (id) => (id ? (state.names.get(id) || state.targets?.find(p => p.id === id)?.name || id) : null);
  const empty = h('div');
  const el = card({ title: t('automation.preview.title'), className: 'automation-preview', body: h('div', { class: 'stack' }, nav, image, empty, info, errors) });
  state.ctx.onDispose(state.watch(draw));
  state.ctx.onDispose(() => { later.cancel(); run?.abort(); image.dispose(); });
  draw();
  return el;
}

/** So viele Datensätze des Beispiels ließen sich nicht drucken. */
export const failedRecords = (state) => new Set((state.preview?.errors || []).map(e => e.record)).size;

/** Zahlen der Vorschau als ein Satz, für die Zusammenfassung des Assistenten. */
export const summaryText = (state) => (state.preview ? t('automation.preview.sum', { records: fmt.integer(state.preview.recordCount), jobs: state.preview.jobCount, labels: state.preview.labels }) : null);
