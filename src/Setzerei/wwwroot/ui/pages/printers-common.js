// SPDX-License-Identifier: MIT
// Gemeinsames der Druckerseiten: Zustand und Gründe als Text, Auswahllisten, Eingriffe in die Warteschlange, Felder der Formulare.

import { t, h, has, api, seg, can, fmt, getLanguage, icon, form, dialog, toast, statusDot, chip, button, replace, isAbort, setBusy } from '../kit.js';
import { confirmDelete } from '../usage.js';
import { throwRest } from './security-users.js';

/** Zustände in der Reihenfolge ihrer Dringlichkeit. */
export const HEALTHS = ['error', 'offline', 'warning', 'unknown', 'ready'];
const TONES = { ready: 'good', warning: 'warning', error: 'critical', offline: 'critical', unknown: 'unknown' };

/** Wege zum Gerät. */
export const CONNECTIONS = ['network', 'tls', 'lpr', 'system', 'file', 'group'];

/** Adresse der Detailseite. */
export const printerPath = (id) => '#/drucker/' + seg(id);

/** Grund als Text; ein unbekannter bleibt als Schlüssel stehen. */
export const reasonText = (key) => (has(key) ? t(key) : key);

/** Farbe eines Zustands für Punkte und Kacheln. */
export const healthTone = (health) => TONES[health] || 'unknown';

/** Farbe eines Druckers: Stillgelegte zählen nicht als Störung. */
export const printerTone = (p) => (p.enabled ? healthTone(p.status.health) : 'off');

/**
 * Zustand eines Druckers als Punkt mit Text. Bei allem außer „Bereit“ steht der wichtigste Grund da, der Rest im Hinweis.
 * @param {{enabled: boolean, status: {health: string, reasons: string[]}}} p
 */
export function printerStatus(p) {
  if (!p.enabled) return statusDot('off', t('printers.health.disabled'));
  const { health, reasons } = p.status;
  const texts = reasons.map(reasonText);
  const label = t('printers.health.' + health);
  const text = health === 'ready' || !texts.length ? label : texts[0] + (texts.length > 1 ? ' +' + (texts.length - 1) : '');
  return statusDot(healthTone(health), text, { title: [label, ...texts].join(' · ') });
}

/** Wohin die Aufträge gehen; ohne Namen, wenn der andere Drucker nicht sichtbar ist. */
export const redirectText = (p) => (p.redirectTo ? t('printers.redirectedTo', { name: p.redirectTo.name }) : t('printers.redirectedElsewhere'));

/** Was außer dem Zustand gilt: angehalten, umgeleitet, für Automatik gesperrt. */
export function queueChips(p) {
  const chips = [
    p.held && chip(t('printers.held'), { color: 'warning', icon: 'pause' }),
    p.redirected && chip(redirectText(p), { color: 'accent', icon: 'arrowRight' }),
    p.blockedForAutomation && chip(t('printers.blocked'), { icon: 'block' }),
  ].filter(Boolean);
  return chips.length ? h('span', { class: 'chips chips-tight' }, chips) : null;
}

/** Adresse mit der Art der Verbindung; bei einem Verbund die Zahl der Mitglieder. */
export function connectionText(p) {
  return p.connection === 'group' ? t('printers.poolOf', { count: p.memberCount }) : p.address;
}

/** Hersteller und Modell. */
export const deviceText = (p) => [p.manufacturer, p.model].filter(Boolean).join(' ');

const optionsByLanguage = new Map();

/** Druckersprachen, Gerätefamilien und Auflösungen in der Sprache der Oberfläche. */
export function printerOptions() {
  const lang = getLanguage();
  if (!optionsByLanguage.has(lang)) {
    const load = api.get('/printers/options', { query: { language: lang } });
    optionsByLanguage.set(lang, load);
    load.catch(() => optionsByLanguage.delete(lang));
  }
  return optionsByLanguage.get(lang);
}

/** Name einer Druckersprache. */
export const languageName = (options, id) => options.languages.find(l => l.id === id)?.name || id;

/** Alle sichtbaren Druckergruppen, geordnet nach ihrem Weg. */
export const printerGroups = async (signal) => (await api.get('/printer-groups', { signal })).items;

/** Voller Weg einer Gruppe: „Werk Süd / Versand“. */
export const groupPath = (g) => g.path.join(' / ');

/** Druckergruppen als Auswahl. right: nötiges Recht. */
export const groupOptions = (groups, right) => groups.filter(g => !right || g.rights.includes(right)).map(g => ({ value: g.id, text: groupPath(g) }));

/** Druckergruppe, für Auswahlfelder mit „Ohne Gruppe“. */
export const groupField = (groups, right, extra = {}) => ({ name: 'groupId', type: 'select', label: 'printers.field.group', optional: true, hideOptional: true, emptyLabel: 'printers.noGroup', options: groupOptions(groups, right), ...extra });

// ---------- Eingriffe in die Warteschlange ----------

const control = (p, body) => api.post('/printers/' + seg(p.id) + '/control', body);

/** Wer eine Warteschlange wann und warum angehalten oder umgeleitet hat; leer, wenn nichts davon bekannt ist. c: { by, at, comment } */
export const controlText = (c) => [c.by ? t('printers.controlledBy', { name: c.by.name, at: fmt.dateTime(c.at) }) : null, c.comment ? t('printers.controlReason', { reason: c.comment }) : null].filter(Boolean).join(' ');

/**
 * Fragt vor dem Anhalten einer Warteschlange nach dem Grund.
 * @param {{id: string, name: string}} p
 * @param {(values: {reason?: string}) => Promise<any>} [send] hält an; ohne Angabe über die Druckerverwaltung
 * @returns {Promise<any>} Antwort darauf oder null bei Abbruch
 */
export async function holdDialog(p, send = (values) => control(p, { action: 'hold', ...values })) {
  const f = form({ fields: [{ name: 'reason', type: 'text', label: 'printers.control.reason', maxLength: 300, optional: true, help: 'printers.control.reasonHelp' }] });
  return dialog({
    title: t('printers.control.holdTitle', { name: p.name }), icon: 'pause', size: 'small', body: [h('p', { class: 'dlg-text' }, t('printers.control.holdText')), f],
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'printers.control.hold', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await send(v.values) ?? true; } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
}

async function redirectDialog(p) {
  const all = await api.all('/printers', { query: { 'filter.language': p.language, 'filter.dpi': String(p.dpi), 'filter.enabled': 'true', sort: 'name' } });
  const targets = all.filter(x => x.id !== p.id && x.connection !== 'group' && !x.redirected && x.rights.includes('control'));
  if (!targets.length) {
    await dialog({ title: t('printers.control.redirectTitle', { name: p.name }), icon: 'arrowRight', size: 'small', body: h('p', { class: 'dlg-text' }, t('printers.control.noTarget')), actions: [{ label: 'ui.common.close', kind: 'primary', value: null }] }).closed;
    return null;
  }
  const f = form({ fields: [
    { name: 'targetId', type: 'select', label: 'printers.control.target', options: targets.map(x => ({ value: x.id, text: [x.name, x.group?.name, x.enabled && x.status.health !== 'ready' ? t('printers.health.' + x.status.health) : null].filter(Boolean).join(' · ') })) },
    { name: 'reason', type: 'text', label: 'printers.control.reason', maxLength: 300, optional: true, help: 'printers.control.reasonHelp' },
  ] });
  return dialog({
    title: t('printers.control.redirectTitle', { name: p.name }), icon: 'arrowRight', size: 'small', body: [h('p', { class: 'dlg-text' }, t('printers.control.redirectText')), f],
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'printers.control.redirect', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await control(p, { action: 'redirect', ...v.values }); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
}

/**
 * Eingriffe, die an diesem Drucker gerade möglich sind, für Menüs und Knöpfe.
 * @param {object} p Drucker aus Liste oder Detail
 * @param {(p: object) => void} onDone bekommt den neuen Stand
 */
export function printerControls(p, onDone) {
  const run = (work) => async () => {
    try { const r = await work(); if (r) onDone(r); } catch (e) { if (!isAbort(e)) toast(e); }
  };
  const simple = (action) => run(() => control(p, { action }));
  const queue = p.rights.includes('control') && p.connection !== 'group';
  return [
    queue && (p.held ? { id: 'resume', label: 'printers.control.resume', icon: 'play', onClick: simple('resume') } : { id: 'hold', label: 'printers.control.hold', icon: 'pause', onClick: run(() => holdDialog(p)) }),
    queue && (p.redirected ? { id: 'endRedirect', label: 'printers.control.endRedirect', icon: 'undo', onClick: simple('endRedirect') } : { id: 'redirect', label: 'printers.control.redirectMenu', icon: 'arrowRight', onClick: run(() => redirectDialog(p)) }),
    p.rights.includes('control') && (p.blockedForAutomation ? { id: 'allowAutomation', label: 'printers.control.allowAutomation', icon: 'check', onClick: simple('allowAutomation') }
      : { id: 'blockAutomation', label: 'printers.control.blockAutomation', icon: 'block', onClick: simple('blockAutomation') }),
  ].filter(Boolean);
}

/** Fragt den Zustand sofort ab und meldet das Ergebnis. */
export async function checkNow(p) {
  const r = await api.post('/printers/' + seg(p.id) + '/check');
  const text = t('printers.checked', { name: r.name, state: r.enabled ? t('printers.health.' + r.status.health) : t('printers.health.disabled') });
  toast(text, r.status.health === 'ready' ? 'success' : r.status.health === 'unknown' ? 'info' : 'warning');
  return r;
}

/** Fragt nach und löscht. true, wenn er weg ist. */
export async function deletePrinter(p) {
  if (!await confirmDelete('/printers', [p.id], t('printers.delete'), t('printers.deleteNamed', { name: p.name }))) return false;
  await api.del('/printers/' + seg(p.id), { version: p.version });
  toast(t('printers.deleted', { name: p.name }), 'success');
  return true;
}

// ---------- Felder ----------

/** Baut aus Namen mit Punkt („settings.darkness“) wieder verschachtelte Werte für die API. */
export function nested(values) {
  const out = {};
  for (const [name, v] of Object.entries(values)) {
    const dot = name.indexOf('.');
    if (dot < 0) { out[name] = v; continue; }
    (out[name.slice(0, dot)] ??= {})[name.slice(dot + 1)] = v;
  }
  return out;
}

/** Gegenstück zu nested(): verschachtelte Werte als flache Felder mit Vorsatz. */
export const flat = (prefix, values) => Object.fromEntries(Object.entries(values || {}).map(([k, v]) => [prefix + '.' + k, v]));

/** Felder der Druckeinstellungen; leer heißt „Wert des Etiketts“. visible: Bedingung über die Werte des Formulars. */
export function settingsFields(visible) {
  const own = (name, f) => ({ name: 'settings.' + name, label: 'printers.settings.' + name, optional: true, hideOptional: true, visibleIf: visible, ...f });
  const fromLabel = { placeholder: 'printers.settings.fromLabel' };
  return [
    own('darkness', { type: 'int', min: 0, max: 30, ...fromLabel, help: 'printers.settings.darknessHelp' }),
    own('speedIps', { type: 'int', min: 1, max: 14, unit: t('printers.unit.ips'), ...fromLabel }),
    own('printMode', { type: 'select', emptyLabel: 'printers.settings.fromLabel', options: ['tearOff', 'peelOff', 'cutter', 'delayedCut', 'rewind', 'applicator', 'kiosk'].map(x => ({ value: x, label: 'printers.printMode.' + x })) }),
    own('media', { type: 'select', emptyLabel: 'printers.settings.fromLabel', options: ['gap', 'blackMark', 'continuous'].map(x => ({ value: x, label: 'printers.media.' + x })) }),
    own('topShiftMm', { type: 'number', min: -15, max: 15, unit: 'mm', ...fromLabel, help: 'printers.settings.topShiftHelp' }),
    own('leftShiftMm', { type: 'number', min: -15, max: 15, unit: 'mm', ...fromLabel, help: 'printers.settings.leftShiftHelp' }),
    own('rotate180', { type: 'select', emptyLabel: 'printers.settings.fromLabel', options: [{ value: true, label: 'ui.common.yes' }, { value: false, label: 'ui.common.no' }] }),
  ];
}

/** Druckeinstellungen als Zeilen für kv(); nur gesetzte Werte. */
export function settingsRows(s) {
  return [
    s.darkness != null && [t('printers.settings.darkness'), fmt.integer(s.darkness)],
    s.speedIps != null && [t('printers.settings.speedIps'), fmt.integer(s.speedIps) + ' ' + t('printers.unit.ips')],
    s.printMode && [t('printers.settings.printMode'), t('printers.printMode.' + s.printMode)],
    s.media && [t('printers.settings.media'), t('printers.media.' + s.media)],
    s.topShiftMm != null && [t('printers.settings.topShiftMm'), fmt.number(s.topShiftMm) + ' mm'],
    s.leftShiftMm != null && [t('printers.settings.leftShiftMm'), fmt.number(s.leftShiftMm) + ' mm'],
    s.rotate180 != null && [t('printers.settings.rotate180'), t(s.rotate180 ? 'ui.common.yes' : 'ui.common.no')],
  ].filter(Boolean);
}

/** Eingelegtes Material als ein Satz: „100 × 150 mm · mit Lücke · Thermodirekt“. */
export function mediaText(m) {
  if (!m) return null;
  const size = m.media === 'continuous' ? (m.widthMm ? t('printers.media.endless', { width: fmt.number(m.widthMm) }) : null)
    : m.widthMm || m.lengthMm ? (m.widthMm ? fmt.number(m.widthMm) : '?') + ' × ' + (m.lengthMm ? fmt.number(m.lengthMm) : '?') + ' mm' : null;
  return [m.name, size, m.media && t('printers.media.' + m.media), m.method && t('printers.method.' + m.method)].filter(Boolean).join(' · ');
}

/** Felder für das eingelegte Material. */
export function mediaFields(extra = {}) {
  const own = (name, f) => ({ name: 'loadedMedia.' + name, label: 'printers.loaded.' + name, optional: true, hideOptional: true, ...f, ...extra });
  return [
    own('name', { type: 'text', maxLength: 100, wide: true, help: 'printers.loaded.nameHelp' }),
    own('widthMm', { type: 'number', min: 1, max: 1000, unit: 'mm' }),
    own('lengthMm', { type: 'number', min: 1, max: 1000, unit: 'mm', visibleIf: (v) => v['loadedMedia.media'] !== 'continuous' }),
    own('media', { type: 'select', emptyLabel: 'printers.unknownValue', options: ['gap', 'blackMark', 'continuous'].map(x => ({ value: x, label: 'printers.media.' + x })) }),
    own('method', { type: 'select', emptyLabel: 'printers.unknownValue', options: ['directThermal', 'thermalTransfer'].map(x => ({ value: x, label: 'printers.method.' + x })) }),
  ];
}

/** Material aus den Feldern; null, wenn nichts eingetragen ist. */
export const mediaOf = (values) => (values && Object.values(values).some(v => v != null) ? values : null);

/** Auswahlfeld, dessen Einträge sich nach anderen Feldern richten. entries(): [{value, text}]. */
function changingSelect(entries, convert = (v) => v) {
  return ({ id, value, changed, describedBy, disabled }) => {
    const el = /** @type {any} */ (h('select', { class: 'input', id, 'aria-describedby': describedBy, disabled }));
    let wanted = value ?? null;
    el.refill = () => {
      const list = entries();
      replace(el, list.map(x => h('option', { value: x.value == null ? '' : String(x.value) }, x.text)));
      if (!list.some(x => x.value === wanted)) wanted = list[0]?.value ?? null;
      el.value = wanted == null ? '' : String(wanted);
    };
    el.getValue = () => wanted;
    el.setValue = (v) => { wanted = v ?? null; el.refill(); };
    el.addEventListener('change', () => { wanted = el.value === '' ? null : convert(el.value); changed(); });
    return el;
  };
}

/** Computer, über die der Benutzer Drucker einrichten darf; keep: der jetzige, auch wenn er nicht dazugehört. */
export async function carrierComputers(signal, keep) {
  const list = (await api.all('/computers', { query: { sort: 'name' }, signal })).filter(c => c.canAddPrinters && c.state !== 'blocked').map(c => ({ id: c.id, name: c.name, site: c.site?.name, connected: c.state === 'connected' }));
  return keep && !list.some(c => c.id === keep.id) ? [{ id: keep.id, name: keep.name, connected: true }, ...list] : list;
}

/** Name eines Computers in Auswahllisten. */
export const carrierText = (c) => [c.name, c.site, c.connected ? null : t('computers.state.disconnected')].filter(Boolean).join(' · ');

/**
 * Felder für Verbindung und Gerät. Gerätefamilie und Auflösung richten sich nach der Sprache, Hinweise nach der Verbindung.
 * @param {{options: object, connections: string[], computers?: object[], locked?: boolean}} o computers: Auswahl aus carrierComputers()
 * @returns {{fields: object[], attach: (f: any) => (keep?: boolean) => void}} attach verbindet die Felder nach dem Bau des Formulars und
 *   liefert, was nach jeder Änderung aufzurufen ist; keep: Der Stand kam vom Server, die Gerätefamilie bleibt
 */
export function connectionFields(o) {
  const { options } = o;
  let f = null;
  const raw = () => f?.raw() || {};
  const isDevice = (v) => v.connection !== 'group';
  const profile = () => options.deviceProfiles.find(p => p.id === raw().deviceProfile);
  const families = () => [{ value: null, text: t('printers.anyFamily') }, ...options.deviceProfiles.filter(p => p.language === raw().language).map(p => ({ value: p.id, text: p.name }))];
  const resolutions = () => (profile()?.resolutions.length ? profile().resolutions : options.resolutions).map(d => ({ value: d, text: t('printers.dpi', { dpi: d }) }));
  const lock = { locked: o.locked };
  const fields = [
    { name: 'connection', type: 'select', label: 'printers.field.connection', options: o.connections.map(c => ({ value: c, label: 'printers.connection.' + c })), wide: true, ...lock, locked: o.locked || o.connections.length < 2 },
    ...(o.computers?.length ? [{ name: 'computerId', type: 'select', label: 'printers.field.via', optional: true, hideOptional: true, emptyLabel: 'printers.via.server', help: 'printers.via.help', wide: true, options: o.computers.map(c => ({ value: c.id, text: carrierText(c) })),
      visibleIf: (v) => isDevice(v) && v.connection !== 'file', ...lock }] : []),
    { name: 'address', type: 'text', label: 'printers.field.address', maxLength: 300, mono: true, wide: true, help: 'printers.addressHelp.network', visibleIf: isDevice, ...lock },
    { name: 'certificateSha256', type: 'text', label: 'printers.field.certificate', maxLength: 100, mono: true, wide: true, help: 'printers.certificateHelp', visibleIf: (v) => v.connection === 'tls', ...lock },
    { name: 'language', type: 'select', label: 'printers.field.language', options: options.languages.map(l => ({ value: l.id, text: l.name })), visibleIf: isDevice, ...lock },
    // die Familie vor der Auflösung: Beim Setzen der Werte richtet sich die Auflösung nach ihr
    { name: 'deviceProfile', type: 'custom', label: 'printers.field.deviceProfile', control: changingSelect(families), optional: true, hideOptional: true, visibleIf: isDevice, ...lock },
    { name: 'dpi', type: 'custom', label: 'printers.field.dpi', control: changingSelect(resolutions, Number), visibleIf: isDevice, ...lock },
  ];
  /** Nach einer Änderung: Einträge und Hinweise nachziehen. */
  function attach(built) {
    f = built;
    const address = /** @type {HTMLInputElement} */ (f.input('address'));
    const help = address.closest('.field').querySelector('.field-help');
    const hint = h('div', { class: 'field-help printer-hint', 'aria-live': 'polite' });
    f.input('deviceProfile').closest('.field').append(hint);
    let language = f.raw().language;
    let connection = null;
    let via = null;
    const sync = (keep = false) => {
      const now = f.raw();
      if (now.connection !== connection || (now.computerId || null) !== via) {
        connection = now.connection;
        via = now.computerId || null;
        if (connection !== 'group') {
          help.textContent = t('printers.addressHelp.' + connection + (via && connection === 'system' ? 'Computer' : ''));
          address.placeholder = { network: '192.0.2.10', tls: '192.0.2.10:9143', lpr: '192.0.2.10/labels', system: 'Etiketten_1', file: 'probe.zpl' }[connection] || '';
        }
      }
      if (now.language !== language) {
        language = now.language;
        if (keep) f.input('deviceProfile').refill();
        else f.input('deviceProfile').setValue(options.languages.find(l => l.id === language)?.defaultDeviceProfile ?? null);
      } else f.input('deviceProfile').refill();
      f.input('dpi').refill();
      const p = profile();
      const width = p?.maxPrintWidthMm ? t('printers.familyWidth', { width: fmt.number(p.maxPrintWidthMm) }) : null;
      const silent = !(p ? p.reportsStatus : options.languages.find(l => l.id === language)?.reportsStatus) ? t('printers.familySilent') : null;
      replace(hint, [width, p?.hint, silent].filter(Boolean).map(x => h('div', {}, x)));
    };
    sync();
    return sync;
  }
  return { fields, attach };
}

/** Selten gebrauchte Angaben zum Gerät. */
export function deviceFields(locked) {
  const isDevice = (v) => v.connection !== 'group';
  return [
    { name: 'manufacturer', type: 'text', label: 'printers.field.manufacturer', maxLength: 100, optional: true, visibleIf: isDevice, locked },
    { name: 'model', type: 'text', label: 'printers.field.model', maxLength: 100, optional: true, visibleIf: isDevice, locked },
    { name: 'heads', type: 'int', label: 'printers.field.heads', min: 1, max: 8, help: 'printers.headsHelp', visibleIf: isDevice, locked },
    { name: 'headWidthMm', type: 'number', label: 'printers.field.headWidth', min: 10, max: 500, unit: 'mm', visibleIf: (v) => isDevice(v) && Number(v.heads) > 1, locked },
    { name: 'fonts', type: 'chips', label: 'printers.field.fonts', optional: true, hideOptional: true, wide: true, help: 'printers.fontsHelp', visibleIf: isDevice, locked },
  ];
}

/** Schlagwörter. */
export const tagsField = (extra = {}) => ({ name: 'tags', type: 'chips', label: 'printers.field.tags', max: 20, optional: true, hideOptional: true, help: 'printers.tagsHelp', wide: true, ...extra });

/**
 * Felder eines Verbunds: Mitglieder in ihrer Reihenfolge und wie sie genutzt werden.
 * @param {object[]} printers Drucker zur Auswahl (Liste der API)
 * @param {{id?: string, locked?: boolean}} [o] id: der Verbund selbst
 */
export function poolFields(printers, o = {}) {
  const isPool = (v) => v.connection === 'group';
  return [
    { name: 'groupMode', type: 'radio', cards: true, wide: true, label: 'printers.field.groupMode', visibleIf: isPool, locked: o.locked, options: ['failover', 'roundRobin'].map(x => ({ value: x, label: 'printers.groupMode.' + x, help: 'printers.groupMode.' + x + 'Help' })) },
    { name: 'memberIds', type: 'custom', wide: true, label: 'printers.field.members', help: 'printers.membersHelp', visibleIf: isPool, locked: o.locked, control: memberPicker(printers.filter(p => p.connection !== 'group' && p.id !== o.id)) },
  ];
}

function memberPicker(printers) {
  return ({ id, value, changed, disabled }) => {
    let ids = [...(value || [])];
    const list = h('ol', { class: 'member-list' });
    const add = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', id }));
    const root = /** @type {any} */ (h('div', { class: 'members' }, list, add));
    const byId = new Map(printers.map(p => [p.id, p]));
    const set = (next, focus) => { ids = next; draw(); changed(); if (focus) /** @type {HTMLElement} */ (root.querySelector('[data-focus="' + CSS.escape(focus) + '"]') || add).focus(); };
    const move = (i, d) => { const next = [...ids]; [next[i], next[i + d]] = [next[i + d], next[i]]; set(next, ids[i] + ':' + d); };
    function draw() {
      const first = byId.get(ids[0]);
      const left = printers.filter(p => !ids.includes(p.id) && (!first || (p.language === first.language && p.dpi === first.dpi)));
      replace(list, ids.map((x, i) => {
        const p = byId.get(x);
        const name = p?.name || x;
        const act = (icon_, key, d, off) => button({ icon: icon_, size: 'small', kind: 'ghost', disabled: disabled || off, focus: x + ':' + d, attrs: { 'aria-label': t(key, { name }), title: t(key, { name }) }, onClick: () => (d ? move(i, d) : set(ids.filter(y => y !== x))) });
        return h('li', {}, icon('printer', { size: 15 }), h('span', { class: 'grow' }, name), p ? printerStatus(p) : null,
          act('chevronUp', 'ui.list.moveUp', -1, i === 0), act('chevronDown', 'ui.list.moveDown', 1, i === ids.length - 1), act('close', 'ui.common.removeNamed', 0, false));
      }));
      list.hidden = !ids.length;
      replace(add, h('option', { value: '' }, t(left.length ? 'printers.memberAdd' : 'printers.memberNone')), left.map(p => h('option', { value: p.id }, [p.name, p.group?.name].filter(Boolean).join(' · '))));
      add.disabled = disabled || !left.length;
    }
    add.addEventListener('change', () => { if (add.value) set([...ids, add.value], null); });
    root.getValue = () => [...ids];
    root.setValue = (v) => { ids = [...(v || [])]; draw(); };
    root.setDisabled = (b) => { disabled = b; draw(); };
    draw();
    return root;
  };
}

/** Herkunft der Druckeinstellungen, Profil und eigene Werte. */
export function sourceFields(profiles) {
  return [
    { name: 'settingsSource', type: 'radio', cards: true, wide: true, label: 'printers.source.from', options: ['label', 'profile', 'own'].map(x => ({ value: x, label: 'printers.source.' + x, help: 'printers.source.' + x + 'Help' })) },
    { name: 'printProfileId', type: 'select', wide: true, label: 'printers.field.printProfile', visibleIf: (v) => v.settingsSource === 'profile', options: profiles.map(p => ({ value: p.id, text: p.name })) },
    ...settingsFields((v) => v.settingsSource === 'own'),
  ];
}

/**
 * Probe der Verbindung: Knopf und Ergebnis. Es wird nur der Zustand abgefragt, nie gedruckt.
 * @param {any} f Formular mit den Feldern von connectionFields()
 */
export function connectionTest(f) {
  const result = h('div', { class: 'test-result', 'aria-live': 'polite' });
  const run = button({ label: 'printers.test.run', icon: 'network', kind: 'quiet', onClick: async () => {
    const v = f.raw();
    setBusy(run, true);
    replace(result, h('span', { class: 'muted' }, t('printers.test.running')));
    try {
      const r = await api.post('/printers/test', { connection: v.connection, address: v.address, certificateSha256: v.connection === 'tls' && v.certificateSha256 ? v.certificateSha256 : null, language: v.language, deviceProfile: v.deviceProfile, computerId: v.connection !== 'file' && v.computerId ? v.computerId : null });
      const reasons = r.reasons.map(reasonText).join(' · ');
      replace(result, statusDot(r.reachable ? (r.health === 'unknown' ? 'good' : healthTone(r.health)) : 'critical', r.reachable ? t('printers.test.reachable', { ms: r.milliseconds }) : t('printers.test.unreachable')),
        h('span', { class: 'muted small' }, [r.health !== 'unknown' && r.reachable && r.health !== 'ready' ? t('printers.health.' + r.health) : null, reasons, r.detail].filter(Boolean).join(' · ')),
        v.connection === 'tls' && r.certificateSha256 && r.certificateSha256.toLowerCase() !== String(v.certificateSha256 || '').replaceAll(':', '').toLowerCase()
          ? h('div', { class: 'test-certificate' }, h('span', { class: 'small' }, t('printers.test.certificate')), h('code', { class: 'mono hash' }, r.certificateSha256),
            button({ label: 'printers.test.useCertificate', size: 'small', onClick: () => { f.setValues({ certificateSha256: r.certificateSha256 }); f.input('certificateSha256').dispatchEvent(new Event('input', { bubbles: true })); } })) : null);
    } catch (e) {
      replace(result);
      if (!isAbort(e)) { try { throwRest(f, e); } catch (rest) { toast(rest); } }
    } finally { setBusy(run, false); }
  } });
  return h('div', { class: 'printer-test' }, run, h('span', { class: 'muted small' }, t('printers.test.note')), result);
}

/** Darf Drucker anlegen. */
export const mayAdd = () => can('printers.manage');
