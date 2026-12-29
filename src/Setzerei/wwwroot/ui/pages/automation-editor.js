// SPDX-License-Identifier: MIT
// Aufbau einer Automatik als Formular: gemeinsamer Zustand eines Entwurfs und die Abschnitte Quelle, Daten, Rückmeldung und Regeln.
// Der Abschnitt Drucken steht in automation-print.js. Assistent und Detailseite zeigen dieselben Abschnitte.

import {
  t, h, replace, api, seg, can, button, card, debounce, dialog, errorText, fileDrop, fmt, form, getLanguage, isAbort, menu, notice, copyButton, setBusy, statusDot, table, toast, uniqueId, errorNotice,
} from '../kit.js';
import { SOURCES, addMarked, complete, fixedFormat, getPath, newField, setPath, setMailServer, mailServerText, sourceOf, toBase64 } from '../automation-model.js';
import { addSettingsEntry } from '../settings-entry.js';
import { errorLines, inputUrl, newKey, sourceName } from './automation-common.js';

const MAX_SAMPLE = 2 * 1024 * 1024;

// ---------- Zustand ----------

/**
 * Entwurf, den alle Abschnitte gemeinsam bearbeiten, samt Beispiel und Vorschau.
 * @param {{ctx: object, automation?: object, options: object, definition: object, runId?: string, onChange: () => void}} o runId: Eingabe dieser Ausführung als Beispiel
 */
export function draftState(o) {
  const watchers = new Set();
  const s = {
    ctx: o.ctx, automation: o.automation || null, options: o.options, definition: o.definition, password: undefined, names: new Map(Object.entries(o.automation?.names || {})),
    /** Beispiel aus dem Browser, noch nicht gespeichert: { name, bytes, data }. */
    sample: null, runId: o.runId || null, preview: null, previewError: null, sections: [],
  };
  let run = null;
  s.watch = (fn) => { watchers.add(fn); return () => watchers.delete(fn); };
  s.fieldNames = () => s.preview?.fields || [];
  s.format = () => fixedFormat(s.definition) || s.definition.format.kind;
  s.hasSample = () => !!(s.sample || s.runId || s.automation?.sampleName) || s.format() === 'none';
  s.request = (extra) => ({ definition: s.definition, automationId: s.automation?.id, data: s.sample?.data, fileName: s.sample?.name, runId: s.sample ? undefined : s.runId || undefined, ...extra });
  s.load = async () => {
    run?.abort();
    const mine = run = new AbortController();
    if (!s.hasSample()) { s.preview = null; s.previewError = null; for (const w of watchers) w(); return; }
    try {
      s.preview = await api.post('/automations/preview', s.request(), { signal: mine.signal, background: true });
      s.previewError = null;
    } catch (e) {
      if (isAbort(e) || mine !== run) return;
      s.previewError = e;
    }
    if (mine === run) for (const w of watchers) w();
  };
  const later = debounce(s.load, 450);
  o.ctx.onDispose(() => { later.cancel(); run?.abort(); });
  /** Etwas am Entwurf ist anders. */
  s.changed = (preview = true) => { o.onChange(); if (preview) later(); };
  s.setSample = async (name, bytes) => {
    if (bytes.length > MAX_SAMPLE) { toast(t('automation.sample.tooLarge', { max: fmt.bytes(MAX_SAMPLE) }), 'error'); return; }
    s.sample = { name, bytes, data: toBase64(bytes) };
    o.onChange();
    if (!fixedFormat(s.definition)) await s.detect(false);
    await s.load();
    for (const x of s.sections) x.sampled?.();
  };
  /** Erkennt den Aufbau des Beispiels. ask: auch dann, wenn das Format schon passt. */
  s.detect = async (force) => {
    const f = s.definition.format;
    const guess = await api.post('/automations/suggest', s.request({ definition: undefined }), { signal: o.ctx.signal }).catch(e => { if (force && !isAbort(e)) toast(e); return null; });
    if (!guess || (!force && f.kind !== guess.kind && ['text', 'printData', 'fixed', 'jobs', 'form'].includes(f.kind))) return;
    // Eigene Spalten und Felder gehen nicht verloren, nur weil ein anderes Beispiel dazukommt.
    s.definition.format = { ...f, ...guess, columns: guess.kind === f.kind && f.columns.length ? f.columns : guess.columns, fields: f.fields.length ? f.fields : guess.fields, recordPath: guess.kind === f.kind && f.recordPath ? f.recordPath : guess.recordPath, numbers: f.numbers };
    o.onChange();
    for (const x of s.sections) x.sampled?.();
  };
  /** Neuer Stand vom Server. */
  s.apply = (automation) => {
    s.automation = automation;
    s.definition = complete(automation.definition, s.options);
    s.password = undefined;
    s.sample = null;
    for (const [id, name] of Object.entries(automation.names || {})) s.names.set(id, name);
    for (const x of s.sections) x.draw();
    s.load();
  };
  /** Prüft alle Formulare; das erste falsche Feld bekommt den Fokus. */
  s.valid = () => s.sections.every(x => x.valid());
  /** Zeigt Meldungen des Servers an ihren Feldern; liefert, was kein Feld fand. */
  s.setErrors = (problems, focus = false) => {
    const rest = {};
    let first = null;
    for (const [path, list] of Object.entries(problems || {})) {
      const place = s.sections.map(x => x.place(path)).find(Boolean);
      if (!place) { rest[path] = list; continue; }
      place.set([list].flat().map(x => t(x.key, x.args)).join(' '));
      first ||= place;
    }
    if (focus) first?.focus();
    return rest;
  };
  s.placeOf = (path) => s.sections.map(x => x.place(path)).find(Boolean) || null;
  return s;
}

/** Speichert Name und Entwurf; legt die Automatik beim ersten Mal an. Danach liegen die Meldungen des Servers in state.automation.problems. */
export async function saveDraft(state, general) {
  // Kennwort und Beispiel können sich ändern, während die Anfrage unterwegs ist; das Neue bleibt dann ungespeichert stehen.
  const { password, sample, automation: before } = state;
  const body = { ...general, definition: state.definition, ...(password !== undefined ? { password } : {}) };
  state.automation = before ? await api.patch('/automations/' + seg(before.id), body, { version: before.version }) : await api.post('/automations', body);
  if (state.password === password) state.password = undefined;
  if (sample) {
    await api.put('/automations/' + seg(state.automation.id) + '/sample', new Blob([sample.bytes]), { query: { name: sample.name } });
    state.automation = { ...state.automation, sampleName: sample.name };
    if (state.sample === sample) state.sample = null;
  }
  for (const [id, name] of Object.entries(state.automation.names || {})) if (!state.names.has(id)) state.names.set(id, name);
  return state.automation;
}

/**
 * Abschnitt: verwaltet seine Formulare und einzelne Felder. draw() zeichnet ihn neu, place(weg) findet das Feld zu einer Meldung.
 * @param {ReturnType<typeof draftState>} state
 * @param {(s: object) => any} render liefert den Inhalt; s.form() und s.control() melden Felder an
 */
export function section(state, render) {
  let forms = [];
  let controls = [];
  const el = /** @type {any} */ (h('div', { class: 'stack' }));
  const s = {
    state, el,
    /** Formular, dessen Felder nach ihrem Weg im Entwurf heißen. Felder mit „_“ am Anfang gehören nur der Oberfläche. */
    form(fields, after) {
      fields = fields.filter(Boolean).map(x => (x.type === 'heading' ? x : { optional: !['int', 'bool'].includes(x.type) && !x.fixed, hideOptional: true, emptyLabel: 'ui.form.choose', ...x }));
      const inputs = fields.filter(x => x.type !== 'heading');
      const f = form({
        columns: 2, fields, values: Object.fromEntries(inputs.map(x => [x.name, x.value !== undefined ? x.value : getPath(state.definition, x.name)])),
        onChange: (name) => {
          const { values } = f.getValues({ quiet: true });
          for (const x of inputs) if (!x.name.startsWith('_') && Object.hasOwn(values, x.name)) setPath(state.definition, x.name, x.nullable && values[x.name] === '' ? null : values[x.name] ?? (x.nullable ? null : x.type === 'chips' || x.type === 'multi' ? [] : ''));
          after?.(name, values);
          state.changed(!name.startsWith('_') || name === '_data');
        },
      });
      forms.push({ f, fields: inputs });
      return f;
    },
    /** Einzelnes Feld außerhalb eines Formulars: Meldung darunter, Beschriftung für die Liste des Fehlenden. */
    control(path, label, input) {
      const err = h('div', { class: 'field-error', id: uniqueId('err'), hidden: true, 'aria-live': 'polite' });
      controls.push({ path, label, focus: () => (input.matches('input, select, textarea, button') ? input : input.querySelector('input:not([hidden]), select, textarea, button'))?.focus(),
        set: (text) => { err.textContent = text || ''; err.hidden = !text; } });
      return h('div', { class: 'cell-field' }, input, err);
    },
    redraw: () => el.draw(),
  };
  el.draw = () => { forms = []; controls = []; replace(el, render(s)); };
  el.valid = () => forms.every(({ f }) => f.getValues().ok);
  el.place = (path) => {
    for (const { f, fields } of forms) {
      const x = fields.find(y => y.name === path) || fields.find(y => path.startsWith(y.name + '.') || path.startsWith(y.name + '['));
      const input = x && f.input(x.name);
      if (!input || input.closest('.field')?.hidden) continue;
      return { label: t(x.label), set: (text) => f.setError(x.name, text), focus: () => { const more = input.closest('details'); if (more) more.open = true; (input.matches('input, select, textarea') ? input : input.querySelector('input, select, textarea, button'))?.focus(); } };
    }
    return controls.find(c => c.path === path) || controls.find(c => path.startsWith(c.path + '.') || path.startsWith(c.path + '[')) || null;
  };
  state.sections.push(el);
  el.draw();
  return el;
}

// ---------- Eingaben ----------

const enums = (list, prefix, help) => list.map(value => ({ value, label: prefix + value, help: help ? prefix + value + '.help' : undefined }));
const more = (...content) => h('details', { class: 'more-fields' }, h('summary', {}, t('automation.more')), content);

/** Textfeld mit Vorschlägen; load() holt sie beim ersten Betreten. */
function suggestInput(load, o = {}) {
  return ({ id, value, changed, describedBy, disabled }) => {
    const list = h('datalist', { id: uniqueId('known') });
    const input = /** @type {any} */ (h('input', { type: 'text', class: 'input', id, list: list.id, maxlength: o.max || 300, autocomplete: 'off', spellcheck: 'false', placeholder: o.example, 'aria-describedby': describedBy, disabled }));
    input.value = value ?? '';
    input.addEventListener('input', changed);
    input.addEventListener('focus', async () => { const names = await Promise.resolve(load()).catch(() => []); replace(list, names.map(n => h('option', { value: n }))); });
    const box = /** @type {any} */ (h('div', {}, input, list));
    box.getValue = () => input.value.trim();
    box.setValue = (v) => { input.value = v ?? ''; };
    return box;
  };
}

/** Knopf, der ein Feld an der Marke des zuletzt benutzten Eingabefelds einsetzt. */
export function insertButton(state, target, kind, extra = []) {
  const b = button({ icon: 'plus', title: 'automation.insertField', kind: 'ghost', size: 'small' });
  b.addEventListener('click', () => {
    const put = (name) => { const input = target(); if (!input) return; input.setRangeText(kind() === 'formula' ? `[${name}]` : `{${name}}`, input.selectionStart, input.selectionEnd, 'end'); input.focus(); input.dispatchEvent(new Event('input', { bubbles: true })); };
    const names = state.fieldNames();
    menu(b, [names.length ? { heading: t('automation.fromData') } : null, ...names.slice(0, 60).map(n => ({ text: n, onClick: () => put(n) })), { heading: t('automation.fromServer') },
      ...[...state.options.systemFields, ...extra].map(n => ({ text: systemFieldName(n), hint: n, onClick: () => put(n) }))].filter((x, i) => x || i));
  });
  return b;
}

/** Lesbarer Name einer Angabe des Servers. */
export const systemFieldName = (name) => t('automation.system.' + name.slice(1));

/** Zeilen zum Bearbeiten: je Zeile ein paar kurze Felder nebeneinander, schmal untereinander. */
function rowsEditor(s, o) {
  const { state } = s;
  const rows = () => getPath(state.definition, o.path);
  const box = h('div', { class: 'entry-rows' });
  const draw = () => replace(box, rows().map((row, i) => h('div', { class: 'entry-row' },
    o.columns.filter(c => !c.visibleIf || c.visibleIf(row)).map(c => {
      const id = uniqueId('row');
      const path = `${o.path}[${i}].${c.key}`;
      const set = (v) => { row[c.key] = v; state.changed(); };
      const input = c.options
        ? h('select', { class: 'input', id }, c.options.map(x => h('option', { value: x, selected: x === row[c.key] }, t(c.prefix + x))))
        : h('input', { type: 'text', class: ['input', c.type === 'int' && 'input-num'], id, inputmode: c.type === 'int' ? 'numeric' : undefined, value: row[c.key] ?? '', maxlength: 1000, spellcheck: 'false', autocomplete: 'off', placeholder: c.example });
      input.addEventListener(c.options ? 'change' : 'input', () => { set(c.type === 'int' ? Math.max(0, Number.parseInt(input.value, 10) || 0) : input.value || (c.nullable ? null : '')); if (c.options) draw(); });
      return h('div', { class: ['entry-cell', c.wide && 'is-wide'] }, h('label', { for: id, class: 'field-label' }, t(c.label)), s.control(path, t(c.label), input));
    }),
    button({ icon: 'trash', title: 'ui.common.remove', kind: 'ghost', size: 'small', className: 'entry-remove', onClick: () => { rows().splice(i, 1); draw(); state.changed(); } }))));
  draw();
  const add = button({ label: o.add, icon: 'plus', size: 'small', onClick: () => { rows().push(o.make(rows().length)); draw(); state.changed(); /** @type {HTMLElement} */ (box.lastElementChild?.querySelector('input'))?.focus(); } });
  return h('div', { class: 'stack' }, box, s.control(o.path, t(o.label), h('div', { class: 'row' }, add, o.tools || null)));
}

// ---------- Quelle ----------

export const dayNames = () => { const f = new Intl.DateTimeFormat(getLanguage(), { weekday: 'long', timeZone: 'UTC' }); return ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'].map((value, i) => ({ value, text: f.format(new Date(Date.UTC(2024, 0, 1 + i))) })); };
const seconds = () => t('common.unit.seconds');

/** Tabellen und Spalten einer Verbindung, einmal geholt. */
function tableNames(state) {
  const cache = new Map();
  const once = (key, load) => { if (!cache.has(key)) cache.set(key, load().catch(() => [])); return cache.get(key); };
  return {
    tables: (id) => (id ? once('t' + id, async () => (await api.get('/connections/' + seg(id) + '/tables', { signal: state.ctx.signal, background: true })).items.map(x => x.name)) : []),
    columns: (id, table) => (id && table ? once('c' + id + '\n' + table, async () => (await api.get('/connections/' + seg(id) + '/sample', { query: { table, limit: 1 }, signal: state.ctx.signal, background: true })).columns.map(x => x.name)) : []),
  };
}

const connectionOptions = (state, id, writes = false) => {
  const list = state.options.connections.map(c => ({ value: c.id, text: writes && !c.allowWrites ? t('automation.connectionReadOnly', { name: c.name }) : c.name }));
  return id && !list.some(x => x.value === id) ? [...list, { value: id, text: state.names.get(id) || t('automation.unknown') }] : list;
};
const folderOptions = (state, root) => [...new Set([...state.options.folders, root].filter(Boolean))].map(value => ({ value, text: value }));

const mailServers = (state, now) => [...new Set([...(state.options.mailServers || []), now].filter(Boolean))].map(value => ({ value, text: value }));

/**
 * Ein Ordner oder Mailserver muss freigegeben sein. Wer das darf, tut es gleich hier und verliert seine Eingaben nicht; die anderen erfahren, wen sie fragen.
 * @param {object} s Abschnitt
 * @param {'folders'|'mailServers'} name
 * @param {(value: string) => void} use setzt den neuen Wert im Entwurf
 */
function access(s, name, use) {
  const { options } = s.state;
  const missing = !options[name]?.length;
  if (!can('operations.settings')) return missing ? notice('warning', t(name === 'folders' ? 'automation.noFolders' : 'automation.noMailServers')) : null;
  const what = name === 'folders' ? 'folder' : 'mailServer';
  const add = async () => {
    try {
      const list = await addSettingsEntry({ section: 'automation.access', name, title: `automation.access.${what}.add`, text: `automation.access.${what}.text`, label: `automation.access.${what}`, example: name === 'folders' ? 'D:\\Etiketten\\Eingang' : 'imap.example.com:993' });
      if (!list) return;
      const made = list.find(x => !options[name]?.includes(x));
      options[name] = list;
      if (made) { use(made); s.state.changed(); }
      s.redraw();
    } catch (e) { toast(e); }
  };
  if (missing) return notice('info', t(`automation.access.${what}.missing`), { label: `automation.access.${what}.add`, icon: 'plus', onClick: add });
  return h('div', { class: 'row' }, button({ label: `automation.access.${what}.add`, icon: 'plus', size: 'small', kind: 'ghost', onClick: add }));
}

const SOURCE_FORMS = {
  folder: (s) => {
    const { folder } = s.state.definition.source;
    const by = (x) => 'source.folder.' + x;
    const approve = access(s, 'folders', (x) => { folder.root = x; });
    const first = !s.state.options.folders.length;
    return [
      first ? approve : null,
      s.form([
        { name: by('root'), type: 'select', label: 'automation.folder.root', help: can('operations.settings') ? 'automation.folder.rootHelpAdmin' : 'automation.folder.rootHelp', options: folderOptions(s.state, folder.root), wide: true },
        { name: by('path'), type: 'text', label: 'automation.folder.path', help: 'automation.folder.pathHelp', example: 'linie3', maxLength: 500 },
        { name: by('pattern'), type: 'text', label: 'automation.folder.pattern', help: 'automation.folder.patternHelp', example: '*.csv', maxLength: 200 },
      ]),
      first ? null : approve,
      more(s.form([
        { name: by('afterwards'), type: 'select', fixed: true, label: 'automation.folder.afterwards', options: enums(['move', 'delete'], 'automation.folder.afterwards.'), help: 'automation.folder.afterwardsHelp', wide: true },
        { name: by('doneFolder'), type: 'text', label: 'automation.folder.done', maxLength: 100, visibleIf: (v) => v[by('afterwards')] === 'move' },
        { name: by('errorFolder'), type: 'text', label: 'automation.folder.failed', maxLength: 100 },
        { name: by('order'), type: 'select', fixed: true, label: 'automation.folder.order', options: enums(['time', 'name'], 'automation.folder.order.'), newRow: true },
        { name: by('settleSeconds'), type: 'int', label: 'automation.folder.settle', help: 'automation.folder.settleHelp', min: 0, max: 3600, unit: seconds(), width: 'short' },
        { name: by('pollSeconds'), type: 'int', label: 'automation.poll', min: 1, max: 3600, unit: seconds(), width: 'short' },
      ])),
    ];
  },
  http: (s) => {
    const a = s.state.automation;
    const url = a ? inputUrl(a.id) : null;
    return [
      a ? h('div', { class: 'stack' }, h('div', {}, h('div', { class: 'field-label' }, t('automation.http.address')), h('div', { class: 'secret-box' }, h('code', { class: 'mono' }, url), copyButton(url))),
        h('div', {}, h('div', { class: 'field-label' }, t('automation.http.key')), s.control('source.http', t('automation.http.key'), h('div', { class: 'row' }, a.keyStart ? h('code', { class: 'mono' }, a.keyStart + '…') : h('span', { class: 'muted' }, t('automation.http.noKey')),
          a.keyStart ? h('span', { class: 'muted small' }, a.keyUsedAt ? t('automation.key.used', { at: fmt.dateTimeShort(a.keyUsedAt) }) : t('automation.key.unused')) : null,
          can('automation.manage') ? button({ label: a.keyStart ? 'automation.key.renew' : 'automation.key.create', icon: 'key', size: 'small', onClick: async () => { const next = await newKey(s.state.automation); if (next) { s.state.automation = next; s.state.keyChanged?.(next); s.redraw(); } } }) : null)),
          a.oldKey ? h('p', { class: 'small' }, t('automation.key.old', { start: a.oldKey.keyStart + '…', until: fmt.dateTimeShort(a.oldKey.until) }), ' ', a.oldKey.usedAt ? t('automation.key.oldUsed', { at: fmt.dateTimeShort(a.oldKey.usedAt) }) : t('automation.key.oldUnused')) : null),
        h('p', { class: 'muted small' }, t('automation.http.help')))
        : notice('info', t('automation.http.later')),
      more(s.form([{ name: 'source.http.networks', type: 'chips', label: 'automation.networks', help: 'automation.networksHelp', example: '192.168.10.0/24', wide: true, max: 100 }])),
    ];
  },
  tcp: (s) => {
    const by = (x) => 'source.tcp.' + x;
    const { tcpFrom, tcpTo, tcpAddress } = s.state.options;
    const is = (end) => (v) => v[by('end')] === end;
    return [
      tcpAddress === '127.0.0.1' ? notice('info', t('automation.tcp.localOnly'), can('operations.settings') ? { label: 'automation.toSettings', onClick: () => { location.hash = '#/verwaltung/einstellungen/automation.access'; } } : undefined) : null,
      s.form([
        { name: by('port'), type: 'int', label: 'automation.tcp.port', helpText: t('automation.tcp.portHelp', { from: String(tcpFrom), to: String(tcpTo) }), min: tcpFrom, max: tcpTo, width: 'short' },
        { name: by('end'), type: 'select', fixed: true, label: 'automation.tcp.end', help: 'automation.tcp.endHelp', options: enums(['close', 'text', 'length', 'idle'], 'automation.tcp.end.') },
        { name: by('endText'), type: 'text', label: 'automation.tcp.endText', help: 'automation.controlHelp', maxLength: 100, visibleIf: is('text'), newRow: true },
        { name: by('length'), type: 'int', label: 'automation.tcp.length', min: 1, max: 1048576, width: 'short', visibleIf: is('length'), newRow: true },
        { name: by('idleMilliseconds'), type: 'int', label: 'automation.tcp.idle', min: 50, max: 60000, unit: 'ms', width: 'short', visibleIf: is('idle'), newRow: true },
        { name: by('answer'), type: 'bool', label: 'automation.tcp.answer', help: 'automation.tcp.answerHelp', wide: true },
      ], (name) => { if (name === by('answer')) s.state.replyChanged?.(); }),
      more(s.form([{ name: by('networks'), type: 'chips', label: 'automation.networks', help: 'automation.networksHelp', example: '192.168.10.0/24', wide: true, max: 100 }])),
    ];
  },
  database: (s) => {
    const by = (x) => 'source.database.' + x;
    const { definition, options } = s.state;
    const d = () => s.state.definition.source.database;
    const names = tableNames(s.state);
    const column = suggestInput(() => names.columns(d().connectionId, d().table), { max: 128 });
    const hint = h('div');
    const check = () => {
      const c = options.connections.find(x => x.id === d().connectionId);
      replace(hint, c && !c.allowWrites && d().selection !== 'key' ? notice('warning', t('automation.database.needsWrites', { name: c.name }), { label: 'automation.database.openConnection', onClick: () => { location.hash = '#/daten/verbindungen/' + seg(c.id); } }) : null);
    };
    const flag = (v) => v[by('selection')] === 'flag';
    const f = s.form([
      { name: by('connectionId'), type: 'select', label: 'automation.connection', options: connectionOptions(s.state, definition.source.database.connectionId), help: 'automation.database.connectionHelp' },
      { name: by('table'), type: 'custom', label: 'automation.database.table', help: 'automation.database.tableHelp', control: suggestInput(() => names.tables(d().connectionId)) },
      { name: by('selection'), type: 'radio', cards: true, label: 'automation.database.selection', options: enums(['flag', 'key', 'delete'], 'automation.database.selection.', true), wide: true },
      { name: by('keyColumn'), type: 'custom', label: 'automation.database.key', help: 'automation.database.keyHelp', control: column, newRow: true },
      { name: by('flagColumn'), type: 'custom', label: 'automation.database.flag', help: 'automation.database.flagHelp', control: column, visibleIf: flag },
      { name: by('flagNew'), type: 'text', label: 'automation.database.flagNew', maxLength: 100, visibleIf: flag, newRow: true },
      { name: by('flagDone'), type: 'text', label: 'automation.database.flagDone', maxLength: 100, visibleIf: flag },
      { name: by('flagFailed'), type: 'text', label: 'automation.database.flagFailed', maxLength: 100, visibleIf: flag },
      { name: by('skipExisting'), type: 'bool', label: 'automation.database.skipExisting', help: 'automation.database.skipExistingHelp', visibleIf: (v) => v[by('selection')] === 'key', wide: true },
    ], check);
    check();
    return [options.connections.length || !can('variables.connections') ? null : notice('info', t('automation.database.none'), { label: 'automation.database.create', onClick: () => { location.hash = '#/daten/verbindungen'; } }), f, hint,
      more(s.form([{ name: by('pollSeconds'), type: 'int', label: 'automation.poll', min: 1, max: 86400, unit: seconds(), width: 'short' }]))];
  },
  schedule: (s) => {
    const by = (x) => 'source.schedule.' + x;
    const d = () => s.state.definition.source.schedule;
    const names = tableNames(s.state);
    const data = (v) => v._data;
    return [
      s.form([
        { name: by('kind'), type: 'radio', label: 'automation.schedule.kind', options: enums(['times', 'interval'], 'automation.schedule.kind.'), wide: true },
        { name: by('times'), type: 'chips', label: 'automation.schedule.times', example: '05:30', help: 'automation.schedule.timesHelp', max: 96, visibleIf: (v) => v[by('kind')] === 'times', validateItem: (v) => (/^([01]?\d|2[0-3]):[0-5]\d$/.test(v) ? null : 'automation.schedule.timeForm') },
        { name: by('minutes'), type: 'int', label: 'automation.schedule.minutes', min: 1, max: 10080, unit: t('common.unit.minutes'), width: 'short', visibleIf: (v) => v[by('kind')] === 'interval' },
        { name: by('days'), type: 'multi', label: 'automation.schedule.days', help: 'automation.schedule.daysHelp', options: dayNames() },
        { name: by('catchUp'), type: 'bool', label: 'automation.schedule.catchUp', help: 'automation.schedule.catchUpHelp', wide: true },
        { name: '_data', value: !!d().connectionId, type: 'bool', label: 'automation.schedule.data', help: 'automation.schedule.dataHelp', wide: true },
        { name: by('connectionId'), type: 'select', nullable: true, label: 'automation.connection', options: connectionOptions(s.state, d().connectionId), visibleIf: data },
        { name: by('table'), type: 'custom', nullable: true, label: 'automation.database.table', help: 'automation.database.tableHelp', control: suggestInput(() => names.tables(d().connectionId)), visibleIf: data },
      ], (name, v) => {
        if (name === '_data' && !v._data) { d().connectionId = null; d().table = null; }
        const format = fixedFormat(s.state.definition);
        if (s.state.definition.format.kind !== format) { s.state.definition.format.kind = format; s.state.formatChanged?.(); }
      }),
    ];
  },
  mail: (s) => {
    const by = (x) => 'source.mail.' + x;
    const attachments = (v) => v[by('content')] === 'attachments';
    const { mail } = s.state.definition.source;
    const server = mailServerText(mail);
    const hostOf = mail.host;
    return [
      access(s, 'mailServers', (x) => { setMailServer(mail, x); }),
      s.form([
        { name: by('host'), type: 'select', value: server, label: 'automation.mail.host', help: 'automation.mail.hostHelp', options: mailServers(s.state, server) },
        { name: by('userName'), type: 'text', label: 'automation.mail.user', maxLength: 200 },
        { name: '_password', type: 'password', label: 'automation.mail.password', secretSet: !!s.state.automation?.hasPassword, maxLength: 1000, autocomplete: 'new-password' },
        { name: by('folder'), type: 'text', label: 'automation.mail.folder', help: 'automation.mail.folderHelp', maxLength: 200 },
        { name: by('senders'), type: 'chips', label: 'automation.mail.senders', help: 'automation.mail.sendersHelp', example: 'erp@example.com', max: 100, wide: true },
        { name: by('subject'), type: 'text', nullable: true, label: 'automation.mail.subject', help: 'automation.mail.subjectHelp', maxLength: 200 },
        { name: by('content'), type: 'select', fixed: true, label: 'automation.mail.content', options: enums(['attachments', 'body'], 'automation.mail.content.'), newRow: true },
        { name: by('pattern'), type: 'text', label: 'automation.mail.pattern', help: 'automation.folder.patternHelp', maxLength: 200, visibleIf: attachments },
      ], (name, v) => {
        if (name === '_password') s.state.password = v._password || undefined;
        const chosen = v[by('host')] || '';
        if (name === by('host') && chosen !== server) { setMailServer(mail, chosen); s.redraw(); s.el.querySelector('select')?.focus(); } else mail.host = hostOf;
      }),
      more(s.form([
        { name: by('security'), type: 'select', fixed: true, label: 'automation.mail.security', options: ['tls', 'startTls', 'none'].map(value => ({ value, label: 'settings.operations.mail.security.' + value })) },
        { name: by('afterwards'), type: 'select', fixed: true, label: 'automation.mail.afterwards', options: enums(['seen', 'move', 'delete'], 'automation.mail.afterwards.'), newRow: true },
        { name: by('moveTo'), type: 'text', nullable: true, label: 'automation.mail.moveTo', maxLength: 200, visibleIf: (v) => v[by('afterwards')] === 'move' },
        { name: by('pollSeconds'), type: 'int', label: 'automation.poll', min: 10, max: 86400, unit: seconds(), width: 'short', newRow: true },
      ])),
    ];
  },
};

/** Woher die Daten kommen. choose: Die Art lässt sich hier wechseln. */
export function sourceSection(state, { choose = true } = {}) {
  const outcome = h('div', { class: 'outcome', 'aria-live': 'polite' });
  return section(state, (s) => {
    const { source } = state.definition;
    replace(outcome);
    const kind = choose ? form({ values: { kind: source.kind }, fields: [{ name: 'kind', type: 'select', label: 'automation.source', options: Object.keys(SOURCES).map(value => ({ value, text: sourceName(value) })) }], onChange: (_, v) => {
      source.kind = v.kind;
      source[v.kind] ||= sourceOf(v.kind, state.options);
      const format = fixedFormat(state.definition);
      if (format) state.definition.format.kind = format; else if (state.definition.format.kind === 'none') state.definition.format.kind = 'csv';
      state.changed();
      s.redraw();
      state.formatChanged?.();
      state.replyChanged?.();
    } }) : null;
    const test = source.kind === 'http' ? null : button({ label: 'automation.testSource', icon: 'play', size: 'small', onClick: () => testSource(state, test, outcome) });
    return [kind, SOURCE_FORMS[source.kind](s), test && source.kind !== 'schedule' ? h('div', { class: 'row' }, test, h('span', { class: 'muted small' }, t('automation.testSourceHelp'))) : null, outcome];
  });
}

/** Probiert die Quelle aus und bietet an, was sie gerade liefert, als Beispiel. */
export async function testSource(state, btn, outcome) {
  setBusy(btn, true);
  try {
    const r = await api.post('/automations/test-source', { automationId: state.automation?.id, definition: state.definition, password: state.password }, { signal: state.ctx.signal });
    const { kind } = state.definition.source;
    if (!r.ok) replace(outcome, notice('error', errorText(r.error)));
    else {
      const use = async () => { await state.setSample(r.sampleName || t('automation.sample.name'), Uint8Array.from(atob(r.sample), c => c.charCodeAt(0))); toast(t('automation.sample.taken'), 'success'); };
      replace(outcome, notice('success', [t('automation.test.' + kind, { count: r.count ?? 0 }), r.sample ? ' ' + t('automation.test.sample', { name: r.sampleName || '' }) : ''], r.sample ? { label: 'automation.sample.use', onClick: use } : undefined));
      if (r.sample && !state.hasSample()) await use();
    }
    return r;
  } catch (e) {
    if (isAbort(e)) return null;
    const rest = state.setErrors(e.fields, true);
    replace(outcome, e.fields && !Object.keys(rest).length ? null : errorNotice(e));
    return null;
  } finally { setBusy(btn, false); }
}

// ---------- Aufbau der Daten ----------

const DELIMITERS = [[';', 'semicolon'], [',', 'comma'], ['\\t', 'tab'], ['|', 'bar']];
const KINDS = ['csv', 'fixed', 'json', 'xml', 'text', 'printData', 'jobs', 'form', 'none'];

function formatFields(s, f) {
  const { state } = s;
  const encoding = { name: 'format.encoding', type: 'select', fixed: true, label: 'variables.connection.encoding', options: ['auto', 'utf8', 'windows1252', 'ascii', 'utf16', 'utf16BigEndian'].map(x => ({ value: x, label: 'variables.connection.encoding.' + x })) };
  const numbers = { name: 'format.numbers', type: 'select', fixed: true, label: 'automation.format.numbers', help: 'automation.format.numbersHelp', options: enums(['auto', 'comma', 'point'], 'automation.format.numbers.'), wide: true };
  const paths = () => state.preview?.recordPaths || [];
  switch (f.kind) {
    case 'csv': return [
      s.form([
        { name: 'format.delimiter', type: 'select', fixed: true, label: 'variables.connection.delimiter', options: [...DELIMITERS.map(([value, x]) => ({ value, label: 'variables.connection.delimiter.' + x })), ...(DELIMITERS.some(([d]) => d === f.delimiter) ? [] : [{ value: f.delimiter, text: f.delimiter }])] },
        { name: 'format.headerRow', type: 'bool', label: 'automation.format.headerRow', help: 'automation.format.headerRowHelp' },
        f.headerRow ? null : { name: '_columns', type: 'chips', value: f.columns.map(c => c.name), label: 'automation.format.columns', help: 'automation.format.columnsHelp', wide: true, max: 500 },
      ], (name, v) => {
        if (name === '_columns') { state.definition.format.columns = v._columns.map(x => ({ name: x, from: 1, length: 0 })); state.changed(); }
        if (name === 'format.headerRow') s.redraw();
      }),
      more(s.form([{ name: 'format.startRow', type: 'int', label: 'automation.format.startRow', help: 'automation.format.startRowHelp', min: 1, max: 100000, width: 'short' }, encoding, numbers]))];
    case 'fixed': return [rowsEditor(s, { path: 'format.columns', label: 'automation.format.fixedColumns', add: 'automation.format.addColumn', make: (i) => { const last = f.columns[i - 1]; return { name: '', from: last ? last.from + last.length : 1, length: 10 }; }, columns: [
      { key: 'name', label: 'automation.field.name', wide: true }, { key: 'from', label: 'automation.format.from', type: 'int' }, { key: 'length', label: 'automation.format.length', type: 'int' }] }),
    more(s.form([{ name: 'format.startRow', type: 'int', label: 'automation.format.startRow', help: 'automation.format.startRowHelp', min: 1, max: 100000, width: 'short' }, encoding, numbers]))];
    case 'json': case 'xml': return [s.form([{ name: 'format.recordPath', type: 'custom', nullable: true, label: 'automation.format.recordPath', help: 'automation.format.recordPathHelp', wide: true, control: suggestInput(paths, { example: 'auftrag.positionen' }) }]), more(s.form([numbers]))];
    case 'text': return [
      s.form([
        { name: 'format.split', type: 'select', fixed: true, label: 'automation.format.split', options: enums(['whole', 'lines', 'separator', 'startsWith'], 'automation.format.split.') },
        { name: 'format.splitText', type: 'text', nullable: true, label: 'automation.format.splitText', help: 'automation.controlHelp', maxLength: 200, visibleIf: (v) => ['separator', 'startsWith'].includes(v['format.split']) },
      ]),
      rowsEditor(s, { path: 'format.fields', label: 'automation.format.fields', add: 'automation.format.addField', make: () => newField(), columns: [
        { key: 'name', label: 'automation.field.name' }, { key: 'find', label: 'automation.format.find', options: ['between', 'position', 'pattern'], prefix: 'automation.format.find.' },
        { key: 'after', label: 'automation.format.after', nullable: true, example: 'NET:', visibleIf: (r) => r.find === 'between' }, { key: 'before', label: 'automation.format.before', nullable: true, example: 'kg', visibleIf: (r) => r.find === 'between' },
        { key: 'line', label: 'automation.format.line', type: 'int', visibleIf: (r) => r.find === 'position' }, { key: 'from', label: 'automation.format.from', type: 'int', visibleIf: (r) => r.find === 'position' }, { key: 'length', label: 'automation.format.length', type: 'int', visibleIf: (r) => r.find === 'position' },
        { key: 'pattern', label: 'automation.format.pattern', nullable: true, example: 'Nr\\. (\\d+)', wide: true, visibleIf: (r) => r.find === 'pattern' }] }),
      more(s.form([encoding, numbers]))];
    case 'form': return [more(s.form([numbers]))];
    case 'printData': case 'jobs': return null;
    default: return null;
  }
}

/** Wie die Daten aufgebaut sind: Beispiel, Format und die gelesenen Werte. */
export function formatSection(state) {
  const values = h('div', { 'aria-live': 'polite' });
  const raw = h('div');
  let el;
  const own = () => state.definition.format;
  async function paste() {
    const area = h('textarea', { class: 'input mono', rows: 10, spellcheck: 'false', 'aria-label': t('automation.sample.paste') });
    const text = await dialog({ title: t('automation.sample.paste'), icon: 'edit', size: 'wide', body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('automation.sample.pasteHelp')), area), isDirty: () => !!area.value, actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.apply', kind: 'primary', submit: true, onClick: () => area.value || false }] }).closed;
    if (text) await state.setSample(t('automation.sample.name'), new TextEncoder().encode(text));
  }
  /** Der Text des Beispiels; aus einer Markierung wird ein Feld. */
  function drawRaw() {
    const text = state.preview?.text;
    if (!text) { replace(raw); return; }
    const area = h('textarea', { class: 'input mono sample-text', readonly: true, rows: Math.min(12, text.split('\n').length + 1), 'aria-label': t('automation.sample.text'), wrap: 'off', spellcheck: 'false' });
    area.value = text;
    const pick = ['text', 'fixed'].includes(own().kind) ? button({ label: 'automation.sample.toField', icon: 'plus', size: 'small', onClick: () => {
      if (!addMarked(own(), area.value, area.selectionStart, area.selectionEnd)) { toast(t('automation.sample.markFirst'), 'warning'); return; }
      state.changed();
      el.draw();
      /** @type {HTMLElement} */ (el.querySelector('.entry-row:last-child input'))?.focus();
    } }) : null;
    const open = raw.querySelector('details')?.open ?? !!pick;
    replace(raw, h('details', { class: 'more-fields', open }, h('summary', {}, t('automation.sample.text')), pick ? h('p', { class: 'small' }, t('automation.sample.markHelp')) : null, h('div', { class: 'stack' }, area, pick ? h('div', { class: 'row' }, pick) : null, splitWarning(text))));
  }
  /** Ein Gerät, dessen Sendung aus mehreren Zeilen besteht, darf nicht mit dem Zeilenende enden: Sonst käme jede Zeile einzeln an. */
  function splitWarning(text) {
    const { kind, tcp } = state.definition.source;
    if (kind !== 'tcp' || tcp.end !== 'text' || !/^(<CR>)?<LF>$|^<CR>$/i.test(tcp.endText || '') || own().kind !== 'text' || own().split !== 'whole' || text.trim().split('\n').length < 2) return null;
    return notice('warning', t('automation.tcp.linesSplit'), { label: 'automation.tcp.useIdle', onClick: () => { tcp.end = 'idle'; for (const x of state.sections) if (x !== el) x.draw(); state.changed(); drawRaw(); } });
  }
  function drawValues() {
    const p = state.preview;
    drawRaw();
    if (state.previewError) { replace(values, notice('error', errorText(state.previewError))); return; }
    if (!p) { replace(values); return; }
    const whole = p.errors.find(e => e.record == null);
    if (own().kind === 'none') { replace(values); return; }
    if (whole && !p.records.length) { replace(values, notice(own().kind === 'text' && !own().fields.length ? 'info' : 'error', own().kind === 'text' && !own().fields.length ? t('automation.values.noFields') : errorLines({ error: whole.error, fields: whole.fields }))); return; }
    replace(values, h('h3', { class: 'section-label' }, t('automation.values.title', { count: p.recordCount })), p.records.length ? table({
      label: t('automation.values.title', { count: p.recordCount }), filter: false, maxHeight: '300px', className: 'tbl-data', rows: p.records.map((r, id) => ({ id, r })), virtual: false,
      columns: p.fields.map((name, i) => ({ key: 'c' + i, text: name, value: (x) => x.r[name], render: (x) => x.r[name] || h('span', { class: 'muted' }, t('automation.values.empty')), width: 150, sortable: false })),
    }) : notice('warning', t('automation.values.none')));
  }
  el = section(state, (s) => {
    const fixed = fixedFormat(state.definition);
    const f = own();
    const drop = fixed ? null : fileDrop({ compact: true, maxBytes: MAX_SAMPLE, text: t('automation.sample.drop'), onFiles: async ([file]) => { try { await state.setSample(file.name, new Uint8Array(await file.arrayBuffer())); } catch (e) { toast(e); } } });
    const name = state.sample?.name || (state.runId ? t('automation.sample.fromRun') : state.automation?.sampleName);
    const fromSource = state.definition.source.kind === 'http' ? null : button({ label: 'automation.sample.fetch', icon: 'download', size: 'small', onClick: async (e) => { const b = e.currentTarget; const out = h('div'); const r = await testSource(state, b, out); if (r?.ok && r.sample) await state.setSample(r.sampleName || t('automation.sample.name'), Uint8Array.from(atob(r.sample), c => c.charCodeAt(0))); else if (r?.ok) toast(t('automation.sample.nothing'), 'info'); else if (r) toast(errorText(r.error), 'error'); } });
    queueMicrotask(drawValues);
    if (fixed === 'none') return h('p', { class: 'muted' }, t('automation.format.noneText'));
    return [
      h('div', { class: 'part' }, h('div', { class: 'part-head' }, h('h3', {}, t('automation.sample.title')), name ? statusDot('good', name) : h('span', { class: 'muted small' }, t('automation.sample.help'))), h('div', { class: 'stack' }, drop,
        h('div', { class: 'row' }, fromSource, fixed ? null : button({ label: 'automation.sample.paste', icon: 'edit', size: 'small', onClick: paste }), !fixed && name ? button({ label: 'automation.sample.detect', icon: 'refresh', size: 'small', onClick: async () => { await state.detect(true); await state.load(); } }) : null))),
      fixed ? h('p', { class: 'muted' }, t('automation.format.rows')) : form({ values: { kind: f.kind }, fields: [{ name: 'kind', type: 'select', label: 'automation.format', options: KINDS.filter(k => k !== 'none').map(value => ({ value, label: 'automation.format.' + value })), helpText: t(`automation.format.${f.kind}.help`) }], onChange: (_, v) => { f.kind = v.kind; state.changed(); s.redraw(); } }),
      ['text', 'fixed'].includes(f.kind) && !fixed ? [raw, formatFields(s, f)] : [fixed ? null : formatFields(s, f), raw], values,
    ];
  });
  el.sampled = () => el.draw();
  state.formatChanged = () => el.draw();
  state.ctx.onDispose(state.watch(drawValues));
  return el;
}

// ---------- Rückmeldung ----------

const REPLY = {
  file: (o) => ({ on: 'always', root: o.folders[0] || '', path: '', name: '{$run}.json', content: null }),
  database: () => ({ on: 'always', connectionId: '', table: '', keyColumn: null, keyValue: null, values: {} }),
  webhook: (o) => ({ on: 'always', webhookId: o.webhooks[0]?.id || '' }),
  log: () => ({ on: 'failure', text: '', details: null }),
};

/** Text mit Platzhaltern und dem Knopf, der sie einsetzt. */
const textInput = (state, rows = 1) => ({ id, value, changed, describedBy, disabled }) => {
  const input = /** @type {any} */ (rows > 1 ? h('textarea', { class: 'input mono', id, rows, maxlength: 4000, 'aria-describedby': describedBy, disabled }) : h('input', { type: 'text', class: 'input', id, maxlength: 4000, autocomplete: 'off', 'aria-describedby': describedBy, disabled }));
  input.value = value ?? '';
  input.addEventListener('input', changed);
  const box = /** @type {any} */ (h('div', { class: 'input-with' }, input, insertButton(state, () => input, () => 'text', state.options.outcomeFields)));
  box.getValue = () => input.value;
  box.setValue = (v) => { input.value = v ?? ''; };
  return box;
};

/** Spalten einer Datenbankzeile mit ihren Werten. */
function columnValues(s, names) {
  const { state } = s;
  const reply = () => state.definition.reply.database;
  let rows = Object.entries(reply().values);
  const box = h('div', { class: 'entry-rows' });
  const write = () => { reply().values = Object.fromEntries(rows.filter(([k]) => k.trim()).map(([k, v]) => [k.trim(), v])); state.changed(false); };
  const draw = () => replace(box, rows.map((row, i) => {
    const column = suggestInput(() => names.columns(reply().connectionId, reply().table))({ id: uniqueId('col'), value: row[0], changed: () => { row[0] = column.getValue(); write(); } });
    const value = textInput(state)({ id: uniqueId('val'), value: row[1], changed: () => { row[1] = value.getValue(); write(); } });
    column.querySelector('input').setAttribute('aria-label', t('automation.reply.column'));
    value.querySelector('input').setAttribute('aria-label', t('automation.reply.value'));
    return h('div', { class: 'entry-row' }, h('div', { class: 'entry-cell' }, column), h('div', { class: 'entry-cell is-wide' }, s.control('reply.database.values.' + row[0], row[0] || t('automation.reply.column'), value)), button({ icon: 'trash', title: 'ui.common.remove', kind: 'ghost', size: 'small', className: 'entry-remove', onClick: () => { rows.splice(i, 1); draw(); write(); } }));
  }));
  draw();
  return h('div', { class: 'field field-wide' }, h('div', { class: 'field-label' }, t('automation.reply.values')), box, s.control('reply.database.values', t('automation.reply.values'), button({ label: 'automation.reply.addValue', icon: 'plus', size: 'small', onClick: () => { rows = [...rows, ['', '']]; draw(); } })));
}

/** Was nach dem Druck geschieht: Antwort an den Absender und weitere Meldungen. */
export function replySection(state) {
  const el = section(state, (s) => {
    const { source, reply } = state.definition;
    const names = tableNames(state);
    const answers = source.kind === 'http' || (source.kind === 'tcp' && source.tcp.answer);
    const on = (kind) => ({ name: `reply.${kind}.on`, type: 'select', fixed: true, label: 'automation.reply.on', options: enums(['always', 'success', 'failure'], 'automation.reply.on.') });
    const block = (kind, content) => {
      const open = !!reply[kind];
      const toggle = form({ values: { on: open }, fields: [{ name: 'on', type: 'bool', label: 'automation.reply.' + kind, help: `automation.reply.${kind}.help` }], onChange: (_, v) => { reply[kind] = v.on ? REPLY[kind](state.options) : null; state.changed(false); s.redraw(); } });
      return h('div', { class: 'part' }, toggle, open ? h('div', { class: 'part-body' }, content()) : null);
    };
    return [
      answers ? h('div', { class: 'part' }, h('div', { class: 'part-head' }, h('h3', {}, t('automation.reply.answer'))), s.form([
        { name: 'reply.answer', type: 'radio', label: 'automation.reply.when', options: enums(['accepted', 'printed'], 'automation.reply.when.', true), wide: true },
        { name: 'reply.timeoutSeconds', type: 'int', label: 'automation.reply.timeout', min: 1, max: 300, unit: seconds(), width: 'short', visibleIf: (v) => v['reply.answer'] === 'printed', help: 'automation.reply.timeoutHelp' },
        { name: '_text', type: 'bool', value: !!reply.text, label: 'automation.reply.ownText', help: 'automation.reply.ownTextHelp', wide: true },
        reply.text ? { name: 'reply.text.success', type: 'custom', label: 'automation.reply.success', control: textInput(state, 2), wide: true } : null, reply.text ? { name: 'reply.text.failure', type: 'custom', label: 'automation.reply.failure', control: textInput(state, 2), wide: true } : null,
      ], (name, v) => { if (name === '_text') { reply.text = v._text ? { success: 'OK', failure: '{$error}' } : null; state.changed(false); s.redraw(); } }))
        : h('p', { class: 'muted' }, t('automation.reply.noAnswer.' + source.kind)),
      block('log', () => s.form([on('log'), { name: 'reply.log.text', type: 'custom', label: 'automation.reply.logText', control: textInput(state), wide: true }, { name: 'reply.log.details', type: 'custom', nullable: true, label: 'automation.reply.logDetails', control: textInput(state, 2), wide: true }])),
      block('file', () => [state.options.folders.length ? null : access(s, 'folders', (x) => { reply.file.root = x; }), s.form([on('file'), { name: 'reply.file.root', type: 'select', label: 'automation.folder.root', options: folderOptions(state, reply.file.root) }, { name: 'reply.file.path', type: 'text', label: 'automation.folder.path', help: 'automation.folder.pathHelp', maxLength: 500 },
        { name: 'reply.file.name', type: 'custom', label: 'automation.reply.fileName', control: textInput(state) }, { name: 'reply.file.content', type: 'custom', nullable: true, label: 'automation.reply.content', help: 'automation.reply.contentHelp', control: textInput(state, 4), wide: true }])]),
      block('database', () => [s.form([on('database'), { name: 'reply.database.connectionId', type: 'select', label: 'automation.connection', options: connectionOptions(state, reply.database.connectionId, true) }, { name: 'reply.database.table', type: 'custom', label: 'automation.database.table', control: suggestInput(() => names.tables(reply.database.connectionId)) },
        { name: 'reply.database.keyColumn', type: 'custom', nullable: true, label: 'automation.reply.keyColumn', help: 'automation.reply.keyColumnHelp', control: suggestInput(() => names.columns(reply.database.connectionId, reply.database.table)) }, { name: 'reply.database.keyValue', type: 'custom', nullable: true, label: 'automation.reply.keyValue', control: textInput(state) }]), columnValues(s, names)]),
      block('webhook', () => [state.options.webhooks.length ? null : notice('info', t('automation.reply.noWebhooks')), s.form([on('webhook'), { name: 'reply.webhook.webhookId', type: 'select', label: 'automation.reply.webhookTarget', options: [...state.options.webhooks.map(w => ({ value: w.id, text: w.name })), ...(reply.webhook.webhookId && !state.options.webhooks.some(w => w.id === reply.webhook.webhookId) ? [{ value: reply.webhook.webhookId, text: state.names.get(reply.webhook.webhookId) || t('automation.unknown') }] : [])] }])]),
    ];
  });
  state.replyChanged = () => el.draw();
  return el;
}

// ---------- Regeln ----------

/** Wiederholungen, Versuche und das Konto. */
export function rulesSection(state) {
  return section(state, (s) => {
    const { runAs } = state.definition;
    const accounts = state.options.accounts.map(a => ({ value: a.id, text: a.kind === 'apiClient' ? t('automation.accountClient', { name: a.name }) : a.name }));
    if (runAs && !accounts.some(a => a.value === runAs.id)) accounts.push({ value: runAs.id, text: state.automation?.runAsName || t('automation.accountGone') });
    return s.form([
      { name: 'runAs', type: 'select', label: 'automation.runAs', help: 'automation.runAsHelp', value: runAs?.id, options: accounts, wide: true },
      { name: 'repeats', type: 'radio', label: 'automation.repeats', options: enums(['skip', 'print'], 'automation.repeats.', true), wide: true },
      { name: 'repeatHours', type: 'int', label: 'automation.repeatHours', min: 1, max: 2160, unit: t('common.unit.hours'), width: 'short', visibleIf: (v) => v.repeats === 'skip' },
      { name: 'attempts', type: 'int', label: 'automation.attempts', help: 'automation.attemptsHelp', min: 1, max: 20, width: 'short' },
    ], (name) => {
      const id = typeof state.definition.runAs === 'string' ? state.definition.runAs : state.definition.runAs?.id;
      const account = state.options.accounts.find(a => a.id === id);
      state.definition.runAs = account ? { kind: account.kind, id: account.id } : id && id === runAs?.id ? runAs : null;
      if (name === 'runAs') state.changed();
    });
  });
}

/** Abschnitt als Karte mit Nummer und einem erklärenden Satz. */
export const step = (number, id, content) => card({ title: h('span', { class: 'step-title' }, h('span', { class: 'wiz-n', 'aria-hidden': 'true' }, String(number)), t('automation.section.' + id)), body: [h('p', { class: 'muted card-intro' }, t(`automation.section.${id}.help`)), content], id: 'section-' + id });
