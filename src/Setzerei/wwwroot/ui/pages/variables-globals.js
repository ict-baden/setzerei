// SPDX-License-Identifier: MIT
// Globale Variablen und Zähler: Liste, Anlegen, Regeln, Wert setzen, Verlauf, Austausch mit Plakette.

import {
  t, h, replace, fmt, api, seg, can, live, download, dataList, pageHeader, breadcrumb, card, form, saveBar, dialog, toast, notice, person, ago, chip, table, statusDot, stat, tabs, fileDrop, button, menu,
  registerSearch, registerCommand, isAbort, keepFocus, errorNotice, chipList,
} from '../kit.js';
import { checked, throwRest } from './security-users.js';
import { bulkDelete, confirmDelete, usageCard } from '../usage.js';

const LIST = '/daten/variablen';
const path = (id) => '#' + LIST + '/' + seg(id);
const options = (prefix, values) => values.map(v => ({ value: v, label: prefix + '.' + v }));
/** Wochentag 1 = Montag; der 1. Januar 2024 war einer. */
const weekday = (n) => new Intl.DateTimeFormat(document.documentElement.lang || undefined, { weekday: 'long', timeZone: 'UTC' }).format(new Date(Date.UTC(2024, 0, n)));

registerSearch({
  id: 'variables', order: 50, label: 'ui.nav.variables', icon: 'record', permission: 'variables.view',
  search: async (q, signal) => (await api.get('/variables', { query: { q, limit: 5 }, signal, background: true })).items.map(v => ({ title: v.name, sub: v.output ?? v.value, href: path(v.id) })),
});
registerCommand({ id: 'variables.create', order: 50, label: 'variables.create', icon: 'plus', permission: 'variables.manage', run: () => create((v) => { location.hash = path(v.id); }) });

const kindIcon = (kind) => (kind === 'counter' ? 'record' : 'note');
/** Was auf dem nächsten Etikett steht. */
const shown = (v) => (v.output == null ? null : v.output === '' ? h('span', { class: 'muted' }, t('variables.noValue')) : h('span', { class: 'mono' }, v.output));
const state = (v) => (v.exhausted ? statusDot('critical', t('variables.exhausted')) : v.remaining != null && v.remaining <= 100 ? statusDot('warning', t('variables.remaining', { count: v.remaining })) : null);

async function create(done) {
  const f = form({
    columns: 2, fields: [
      { name: 'kind', type: 'radio', cards: true, label: 'variables.field.kind', wide: true, default: 'counter', options: ['counter', 'value'].map(k => ({ value: k, label: 'variables.kind.' + k, help: 'variables.kind.' + k + '.help', icon: kindIcon(k) })) },
      { name: 'name', type: 'text', label: 'variables.field.name', maxLength: 50, help: 'variables.nameHelp', wide: true },
      { name: 'value', type: 'text', label: 'variables.field.startValue', maxLength: 1000, optional: true, mono: true, help: 'variables.startValueHelp' },
      { name: 'description', type: 'text', label: 'variables.field.description', maxLength: 1000, optional: true },
    ],
  });
  const v = await dialog({
    title: t('variables.create'), icon: 'record', size: 'wide', body: f, initialFocus: f.input('name'),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
      const r = f.getValues();
      if (!r.ok) return false;
      try { return await api.post('/variables', r.values); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
  if (v) done(v);
}

/** Setzt den Wert; gelingt nur, wenn er noch der ist, den man gesehen hat. */
async function setValue(v) {
  let expected = v.value;
  const f = form({ fields: [{ name: 'value', type: 'text', label: v.kind === 'counter' ? 'variables.field.nextValue' : 'variables.field.value', mono: true, maxLength: 1000, optional: v.kind === 'value', default: v.value, help: v.kind === 'counter' ? 'variables.setCounterHelp' : undefined }] });
  return dialog({
    title: t('variables.setValue'), icon: 'edit', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'variables.setValue', kind: 'primary', submit: true, onClick: async (ctrl) => {
      const r = f.getValues();
      if (!r.ok) return false;
      try { return await api.put('/variables/' + seg(v.id) + '/value', { value: r.values.value ?? '', expected }); } catch (e) {
        // Inzwischen weitergezählt: zeigen, was jetzt gilt; ein zweiter Klick setzt den Wert bewusst.
        if (e.key === 'variables.valueChanged') { expected = e.args?.value ?? expected; ctrl.setError(e); return false; }
        return throwRest(f, e);
      }
    } }],
  }).closed;
}

const ACTIONS = { create: 'good', update: 'accent', invalid: 'critical', unchanged: undefined, skip: undefined };

async function importFile(done) {
  let file = null;
  let preview = null;
  const choices = form({ fields: [
    { name: 'overwrite', type: 'bool', label: 'variables.import.overwrite', help: 'variables.import.overwriteHelp' },
    { name: 'keepValues', type: 'bool', label: 'variables.import.keepValues', help: 'variables.import.keepValuesHelp', default: true, visibleIf: (v) => v.overwrite },
  ], onChange: () => check() });
  const result = h('div', { 'aria-live': 'polite' });
  const send = (dry) => {
    const { overwrite, keepValues = true } = choices.getValues().values;
    return api.post('/variables/import', file, { query: { preview: dry, overwrite, keepValues } });
  };
  const useful = () => preview?.items.filter(i => i.action === 'create' || i.action === 'update').length || 0;
  async function check() {
    if (!file) return;
    try {
      preview = await send(true);
      replace(result, table({
        label: t('variables.import.preview'), rows: preview.items, key: 'name', filter: false, maxHeight: '320px', empty: { title: t('variables.import.empty') },
        columns: [
          { key: 'name', label: 'variables.field.name', minWidth: 140 },
          { key: 'action', label: 'variables.import.action', width: 170, render: (i) => chip(t('variables.import.action.' + i.action), { tone: ACTIONS[i.action], title: Object.values(i.errors || {}).flat().map(e => t(e.key, e.args)).join(' ') || undefined }) },
          { key: 'newValue', label: 'variables.field.value', mono: true, width: 170, hideBelow: 420, render: (i) => (i.oldValue != null && i.oldValue !== i.newValue ? i.oldValue + ' → ' + i.newValue : i.newValue) },
        ],
      }), preview.items.some(i => i.errors) ? notice('warning', h('ul', { class: 'plain-list' }, preview.items.filter(i => i.errors).slice(0, 5).map(i => h('li', {}, i.name, ': ', Object.values(i.errors).flat().map(e => t(e.key, e.args)).join(' '))))) : null);
    } catch (e) { preview = null; replace(result, errorNotice(e)); }
    d.buttons.apply.disabled = !useful();
  }
  const d = dialog({
    title: t('variables.import.title'), icon: 'upload', size: 'wide',
    body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('variables.import.text')), fileDrop({ accept: ['.json'], maxBytes: 8 * 1024 * 1024, compact: true, onFiles: ([x]) => { file = x; check(); } }), choices, result),
    actions: [{ label: 'ui.common.cancel', value: null }, { id: 'apply', label: 'variables.import.apply', kind: 'primary', submit: true, disabled: true, onClick: async () => { await send(false); return useful(); } }],
  });
  const count = await d.closed;
  if (count) { toast(t('variables.import.done', { count }), 'success'); done(); }
}

const list = {
  id: 'variables.globals', route: LIST, nav: { section: 'data', label: 'ui.nav.variables', icon: 'record', order: 10, permission: 'variables.view' },
  render(el, ctx) {
    const manage = can('variables.manage');
    const start = () => create((v) => ctx.navigate(path(v.id)));
    const exportAll = (ids) => download('/variables/export', { query: ids ? { id: ids } : undefined }).catch(e => toast(e));
    const variables = dataList({
      id: 'variables', ctx, path: '/variables', live: 'variables', sort: 'name', href: (v) => path(v.id), label: t('ui.nav.variables'),
      columns: [
        { key: 'name', label: 'variables.field.name', primary: true, sort: true, minWidth: 180 },
        { key: 'kind', label: 'variables.field.kind', sort: true, width: 120, hideBelow: 800, render: (v) => t('variables.kind.' + v.kind) },
        { key: 'value', label: 'variables.field.onNextLabel', sort: true, minWidth: 160, render: (v) => shown(v) || state(v), under: (v) => shown(v) || state(v), hideBelow: 450 },
        { key: 'state', label: 'variables.field.state', width: 170, hideBelow: 900, render: (v) => (v.output == null ? null : state(v)) },
        { key: 'description', label: 'variables.field.description', width: 260, hideBelow: 1050 },
        { key: 'valueChangedAt', label: 'variables.field.valueChanged', sort: true, sortDesc: true, width: 150, hideBelow: 650, render: (v) => ago(v.valueChangedAt) },
        { key: 'updatedAt', label: 'variables.field.rulesChanged', sort: true, sortDesc: true, hidden: true, width: 150, format: 'dateTime' },
      ],
      filters: [
        { name: 'kind', type: 'select', label: 'variables.field.kind', pinned: true, options: options('variables.kind', ['counter', 'value']) },
        { name: 'exhausted', type: 'select', label: 'variables.field.state', options: [{ value: 'true', label: 'variables.exhausted' }] },
      ],
      empty: { icon: 'record', title: t('variables.empty'), text: t('variables.intro'), actions: manage ? [{ label: 'variables.create', icon: 'plus', kind: 'primary', onClick: start }, { label: 'variables.import.title', icon: 'upload', onClick: () => importFile(() => variables.reload()) }] : [] },
      rowActions: (v) => (manage ? [{ label: 'variables.setValue', icon: 'edit', onClick: async () => { if (await setValue(v)) { toast(t('variables.valueSet'), 'success'); variables.reload(); } } }] : []),
      bulk: [
        { id: 'export', label: 'variables.export', icon: 'download', run: async (ids) => { await exportAll(ids); return null; } },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, permission: 'variables.manage', confirm: bulkDelete('/variables', 'variables.delete', 'variables.deleteText'), run: (ids) => api.post('/variables/bulk', { action: 'delete', ids }) },
      ],
    });
    ctx.onQuery(variables.applyQuery);
    const exchange = button({ label: 'variables.exchange', icon: 'file', focus: 'exchange' });
    exchange.addEventListener('click', () => menu(exchange, [
      manage ? { label: 'variables.import.title', icon: 'upload', onClick: () => importFile(() => variables.reload()) } : null,
      { label: 'variables.exportAll', icon: 'download', onClick: () => exportAll() },
    ].filter(Boolean)));
    el.append(pageHeader({ title: t('ui.nav.variables'), subtitle: t('variables.intro'), actions: [exchange, manage ? { label: 'variables.create', icon: 'plus', kind: 'primary', onClick: start } : null].filter(Boolean) }), variables);
  },
};

const values = (v) => ({
  name: v.name, description: v.description, prefix: v.prefix, suffix: v.suffix, minimum: v.minimum, maximum: v.maximum, allowed: v.allowed, customCharacters: v.customCharacters,
  padding: v.padding, padCharacter: v.padCharacter, fixedLength: v.fixedLength, length: v.length, mode: v.mode, step: v.step, repeatEach: v.repeatEach, rolloverAtLimits: v.rolloverAtLimits, resetValue: v.resetValue,
  resetKind: v.dateReset?.kind ?? null, resetWeekday: v.dateReset?.kind === 'weekday' ? v.dateReset.day ?? null : null, resetDay: v.dateReset?.kind === 'dayOfMonth' ? v.dateReset.day ?? 1 : 1, resetTime: v.dateReset?.time?.slice(0, 5) ?? '00:00',
});

const CHARACTERS = ['any', 'digits', 'alphanumeric', 'letters', 'digitsAndUppercase', 'hexadecimal', 'ascii7', 'code39', 'code128', 'code128A', 'code128B', 'code128C', 'codabar', 'interleaved2of5', 'numericField', 'smart', 'custom'];

function fields(v) {
  const counter = v.kind === 'counter';
  const sets = (x) => !counter || x.mode === 'characterSet';
  return [
    { name: 'name', type: 'text', label: 'variables.field.name', maxLength: 50, help: 'variables.nameHelp' },
    { name: 'description', type: 'text', label: 'variables.field.description', maxLength: 1000, optional: true },
    ...(counter ? [
      { type: 'heading', label: 'variables.group.counting' },
      { name: 'mode', type: 'select', label: 'variables.field.mode', options: options('variables.mode', ['numeric', 'characterSet', 'smart']), help: 'variables.modeHelp' },
      { name: 'step', type: 'int', label: 'variables.field.step', help: 'variables.stepHelp', width: 'short' },
      { name: 'repeatEach', type: 'int', label: 'variables.field.repeatEach', min: 1, max: 1_000_000, help: 'variables.repeatEachHelp', width: 'short' },
    ] : []),
    { name: 'allowed', type: 'select', label: counter ? 'variables.field.alphabet' : 'variables.field.allowed', options: options('variables.allowed', counter ? CHARACTERS.filter(c => c !== 'any' && c !== 'smart') : CHARACTERS), visibleIf: sets, optional: counter, emptyLabel: 'ui.form.choose', hideOptional: true },
    { name: 'customCharacters', type: 'text', mono: true, label: 'variables.field.customCharacters', maxLength: 500, visibleIf: (x) => sets(x) && x.allowed === 'custom', help: counter ? 'variables.customCharactersHelp' : undefined },
    { type: 'heading', label: 'variables.group.limits' },
    { name: 'minimum', type: 'text', mono: true, label: 'variables.field.minimum', maxLength: 200, optional: true },
    { name: 'maximum', type: 'text', mono: true, label: 'variables.field.maximum', maxLength: 200, optional: true },
    ...(counter ? [
      { name: 'rolloverAtLimits', type: 'bool', label: 'variables.field.rollover', help: 'variables.rolloverHelp' },
      { type: 'heading', label: 'variables.group.restart' },
      { name: 'resetKind', field: 'dateReset', type: 'select', label: 'variables.field.resetKind', optional: true, hideOptional: true, emptyLabel: 'variables.reset.never', options: options('variables.reset', ['date', 'weekday', 'month', 'dayOfMonth', 'year', 'timeOfDay', 'hour', 'minute', 'second']) },
      { name: 'resetWeekday', type: 'select', label: 'variables.field.resetWeekday', optional: true, hideOptional: true, emptyLabel: 'variables.reset.newWeek', options: [1, 2, 3, 4, 5, 6, 7].map(n => ({ value: n, text: weekday(n) })), visibleIf: (x) => x.resetKind === 'weekday' },
      { name: 'resetDay', field: 'dateReset.day', type: 'int', label: 'variables.field.resetDay', min: 1, max: 31, width: 'short', visibleIf: (x) => x.resetKind === 'dayOfMonth' },
      { name: 'resetTime', field: 'dateReset.time', type: 'text', label: 'variables.field.resetTime', example: '06:00', width: 'short', pattern: '^([01]?\\d|2[0-3]):[0-5]\\d$', patternError: 'variables.timeInvalid', visibleIf: (x) => x.resetKind === 'timeOfDay' },
      { name: 'resetValue', type: 'text', mono: true, label: 'variables.field.resetValue', maxLength: 200, optional: true, help: 'variables.resetValueHelp' },
    ] : []),
    { type: 'heading', label: 'variables.group.output', help: 'variables.group.outputHelp' },
    { name: 'prefix', type: 'text', mono: true, label: 'variables.field.prefix', maxLength: 200, optional: true },
    { name: 'suffix', type: 'text', mono: true, label: 'variables.field.suffix', maxLength: 200, optional: true },
    { name: 'length', type: 'int', label: 'variables.field.length', min: 1, max: 100_000, optional: true, width: 'short', help: 'variables.lengthHelp' },
    { name: 'padding', type: 'select', label: 'variables.field.padding', options: options('variables.padding', ['none', 'left', 'right', 'both']) },
    { name: 'padCharacter', type: 'custom', label: 'variables.field.padCharacter', visibleIf: (x) => x.padding !== 'none', control: character },
    { name: 'fixedLength', type: 'bool', label: 'variables.field.fixedLength', help: 'variables.fixedLengthHelp' },
  ];
}

/** Ein einzelnes Zeichen; ein Leerzeichen zählt (die Textfelder des Formulars schneiden es ab). */
function character({ id, value, changed, describedBy, disabled }) {
  const el = /** @type {any} */ (h('input', { id, class: 'input mono input-num', maxlength: '1', value: value ?? ' ', disabled, autocomplete: 'off', 'aria-describedby': describedBy }));
  el.addEventListener('input', changed);
  el.getValue = () => el.value;
  el.setValue = (v) => { el.value = v ?? ' '; };
  return el;
}

/** Eingaben des Formulars so, wie die Schnittstelle sie erwartet. */
function toInput(changes, all) {
  const { resetKind, resetWeekday, resetDay, resetTime, ...rest } = changes;
  if (rest.allowed === null) delete rest.allowed;
  if (['resetKind', 'resetWeekday', 'resetDay', 'resetTime'].some(k => k in changes)) {
    const kind = all.resetKind;
    rest.dateReset = !kind ? null : { kind, day: kind === 'weekday' ? all.resetWeekday ?? null : kind === 'dayOfMonth' ? all.resetDay : null, time: kind === 'timeOfDay' ? all.resetTime : null };
  }
  return rest;
}

const detail = {
  id: 'variables.global', parent: 'variables.globals', route: LIST + '/:id', permission: 'variables.view',
  async render(el, ctx) {
    const url = '/variables/' + seg(ctx.params.id);
    let variable = await api.get(url, { signal: ctx.signal });
    const manage = can('variables.manage');
    ctx.title(variable.name);
    const f = form({ columns: 2, values: values(variable), fields: fields(variable), disabled: !manage, onChange: () => bar.update() });
    const bar = saveBar({
      ctx, isDirty: () => manage && f.isDirty(), onReset: f.reset, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
      onSave: async () => {
        if (!checked(f, reveal)) return;
        const sent = f.raw();
        try { const next = await api.patch(url, toInput(f.changes(), f.getValues({ quiet: true }).values), { version: variable.version }); f.settle(sent); apply(next, true); toast(t('ui.common.saved'), 'success'); } catch (e) { throwRest(f, e, reveal); }
      },
    });
    const head = h('div');
    const facts = h('div', { class: 'stats' });
    const panels = { rules: card({ body: f }), history: h('div'), usage: h('div') };
    let history = null;

    function apply(v, keep = false) {
      variable = v;
      if (keep) f.rebase(values(v)); else f.markSaved(values(v));
      if (!manage) f.setDisabled(true);
      bar.update();
      draw();
    }
    const draw = () => keepFocus(head, drawHead, document.getElementById('main'));
    function drawHead() {
      const v = variable;
      replace(head, breadcrumb([{ text: t('ui.nav.variables'), href: ctx.listHref(LIST) }, { text: v.name }]),
        pageHeader({ title: v.name, icon: kindIcon(v.kind), subtitle: h('span', { class: 'row' }, chipList([t('variables.kind.' + v.kind)]), v.description), actions: manage ? [
          { label: 'variables.setValue', icon: 'edit', kind: v.exhausted ? 'primary' : undefined, focus: 'value', onClick: change }, { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: remove }] : [] }),
        v.exhausted ? notice('error', t('variables.exhaustedText')) : null);
      replace(facts,
        stat({ label: t('variables.field.onNextLabel'), value: v.output == null ? '–' : v.output === '' ? t('variables.noValue') : h('span', { class: 'mono' }, v.output), sub: v.repeatEach > 1 ? t('variables.repeatState', { done: v.repeatState, of: v.repeatEach }) : undefined }),
        v.kind === 'counter' ? stat({ label: t('variables.field.remaining'), value: v.remaining == null ? t('variables.unlimited') : fmt.integer(v.remaining), tone: v.exhausted ? 'critical' : v.remaining != null && v.remaining <= 100 ? 'warning' : undefined, sub: v.rolloverAtLimits ? t('variables.startsAgain') : undefined }) : null,
        stat({ label: t('variables.field.valueChanged'), value: ago(v.valueChangedAt), sub: v.valueChangedBy ? person(v.valueChangedBy) : undefined }));
    }
    async function change() {
      const next = await setValue(variable);
      if (next) { quiet(next); toast(t('variables.valueSet'), 'success'); }
    }
    async function remove() {
      if (!await confirmDelete('/variables', [variable.id], t('variables.delete'), t('variables.deleteNamed', { name: variable.name }))) return;
      try { await api.del(url, { version: variable.version }); ctx.guard(() => false); toast(t('variables.deleted', { name: variable.name }), 'success'); ctx.navigate(ctx.listHref(LIST)); } catch (e) { toast(e); }
    }
    /** Übernimmt einen Stand; geänderte Regeln gehen dabei nicht über offene Eingaben. */
    function quiet(v) {
      if (!f.isDirty()) { apply(v); return; }
      if (v.version !== variable.version) bar.outdated();
      variable = { ...v, version: variable.version };
      draw();
    }
    const refresh = async () => {
      try { quiet(await api.get(url, { signal: ctx.signal, background: true })); } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    };
    ctx.onDispose(live.on('variables', (d) => { if (d?.id === variable.id) { refresh(); history?.reload(); } }));
    ctx.onDispose(live.onResync(refresh));

    function show(id) {
      for (const [k, p] of Object.entries(panels)) p.hidden = k !== id;
      if (id === 'usage' && !panels.usage.childElementCount) replace(panels.usage, usageCard(ctx, '/variables', [variable.id]));
      if (id !== 'history' || history) return;
      history = dataList({
        id: 'variableValues', ctx, path: url + '/values', sort: '-changedAt', name: (c) => c.newValue, label: t('variables.history'),
        columns: [
          { key: 'newValue', label: 'variables.field.newValue', primary: true, mono: true, minWidth: 140 },
          { key: 'oldValue', label: 'variables.field.oldValue', mono: true, width: 170, hideBelow: 600 },
          { key: 'change', label: 'variables.field.change', width: 200, hideBelow: 700, render: (c) => t('variables.change.' + c.change, { count: c.amount ?? 0 }), under: (c) => t('variables.change.' + c.change, { count: c.amount ?? 0 }) },
          { key: 'changedAt', label: 'variables.field.at', sort: true, sortDesc: true, width: 160, format: 'dateTime' },
          { key: 'changedBy', label: 'variables.field.by', width: 200, hideBelow: 800, render: (c) => (c.changedBy ? person(c.changedBy) : t('audit.actorKind.system')) },
        ],
        filters: [{ name: 'change', type: 'select', label: 'variables.field.change', pinned: true, options: ['reserved', 'drawn', 'set', 'rules', 'imported', 'created'].map(x => ({ value: x, text: t('variables.change.' + x, { count: 0 }) })) }],
        empty: { icon: 'history', title: t('variables.historyEmpty') },
      });
      replace(panels.history, history);
      ctx.onQuery(history.applyQuery);
    }
    const items = [{ id: 'rules', label: 'variables.rules', icon: 'settings' }, { id: 'history', label: 'variables.history', icon: 'history' }, { id: 'usage', label: 'ui.usage.title', icon: 'template' }];
    const start = items.some(i => i.id === ctx.query.tab) ? ctx.query.tab : 'rules';
    const tabBar = tabs({ items, active: start, label: variable.name, onChange: (id) => { ctx.setQuery({ tab: id === 'rules' ? null : id }); show(id); } });
    const reveal = () => { if (panels.rules.hidden) { tabBar.select('rules'); ctx.setQuery({ tab: null }); show('rules'); } };
    drawHead();
    bar.update();
    el.append(head, facts, tabBar, ...Object.values(panels), bar);
    show(start);
  },
};

export default [list, detail];
