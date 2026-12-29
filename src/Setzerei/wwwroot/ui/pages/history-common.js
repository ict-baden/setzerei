// SPDX-License-Identifier: MIT
// Was die Seiten von Verlauf, Alarmen, Auswertung und Übersicht gemeinsam haben: Zustände, Meldungstexte, Filter.

import { t, h, has, api, can, fmt, formatPicks, hashFor, seg, statusDot, person, errorText } from '../kit.js';

export { JOB_STATES, SOURCES as PRINT_SOURCES, jobName, jobState, templateName } from './printing-common.js';

const SEVERITY_TONE = { info: 'unknown', warning: 'warning', error: 'critical', critical: 'critical' };

/** Schweregrade, der schwerste zuerst. */
export const SEVERITIES = ['critical', 'error', 'warning', 'info'];
/** Woher Meldungen kommen. */
export const EVENT_SOURCES = ['printing', 'printers', 'automation', 'variables', 'webapps', 'operations', 'client'];

/** Text zu einem Schlüssel oder der Wert selbst, wenn es keinen gibt. */
export const named = (prefix, value) => (has(prefix + value) ? t(prefix + value) : String(value ?? ''));

/** Auswahl für Filter aus einer Liste fester Werte. */
export const choices = (list, prefix) => list.map(value => ({ value, text: named(prefix, value) }));

/** Schweregrad einer Meldung. */
export const severity = (e) => statusDot(SEVERITY_TONE[e.severity] || 'unknown', named('history.severity.', e.severity));

/** Bearbeitung einer Meldung. */
export const eventStatus = (e) => statusDot({ open: 'warning', resolved: 'good' }[e.status] || 'off', named('history.status.', e.status));

/** Text aus Schlüssel und Angaben, wie ihn der Server in Alarmen liefert. */
export const textOf = (ref) => (has(ref.key) ? t(ref.key, ref.args) : ref.key);

/** Meldung als Satz in der Sprache der Oberfläche. */
export function eventText(e) {
  if (e.message) return e.message;
  return has('event.' + e.type) ? t('event.' + e.type, e.args) : e.type;
}

/** Gründe, die ein Drucker genannt hat, z. B. „Kopf offen“. */
export const eventReasons = (e) => (Array.isArray(e.args?.reasons) ? e.args.reasons.map(textOf) : []);

/** Bezeichnung eines Fehlers nach seinem Schlüssel. */
export const errorName = (key) => (has(key) ? t(key) : named('event.', key));

/** Fehler eines Auftrags oder einer Meldung. */
export const errorOf = (x) => (x.error ? errorText(x.error) : null);

/** Person eines Eintrags; wer Namen nicht sehen darf, sieht das statt einer Lücke. */
export const personOf = (x, who = x.createdBy) => (x.personHidden ? h('span', { class: 'muted' }, t('history.personHidden')) : who?.name ? person(who) : null);

/**
 * Was einen Auftrag oder eine Meldung ausgelöst hat, als Verweis dorthin: Web-Anwendung oder Automatik. Andere Auslöser und wer den
 * Bereich nicht sehen darf, bekommen nur den Namen.
 * @param {{kind?: string, id?: string, name: string}|null|undefined} origin
 * @param {string} [source] Quelle einer Meldung; bei ihr fehlt die Art
 */
export function originLink(origin, source) {
  if (!origin?.name) return null;
  const kind = origin.kind || { webapps: 'webapp', automation: 'trigger' }[source];
  const to = kind === 'webapp' && can('webapps.view') ? '#/anwendungen/' : kind === 'trigger' && can('automation.view') ? '#/automatisierung/' : null;
  return to && origin.id ? h('a', { href: to + seg(origin.id) }, origin.name) : origin.name;
}

/** Druckaufträge dieses Auslösers im Verlauf, als Eintrag für ein Menü; null, wenn man dort nicht alle sieht. */
export const originJobs = (origin, ctx) => (can('history.viewAll') ? { label: 'history.job.ofOrigin', icon: 'print', onClick: () => ctx.navigate(hashFor('/verlauf/auftraege', { origin: formatPicks([{ value: origin.id, label: origin.name }]) })) } : null);

/** Größe des Materials, z. B. „100 × 150 mm“. */
export function material(m) {
  if (!m) return null;
  const size = m.heightMm ? fmt.number(m.widthMm) + ' × ' + fmt.number(m.heightMm) + ' mm' : t('history.material.endless', { width: fmt.number(m.widthMm) + ' mm' });
  return m.stockNumber ? size + ' (' + m.stockNumber + ')' : size;
}

/** Material aus seinem Schlüssel „100x150|Lagernummer“ (Millimeter, „?“ = endlos) oder der Schlüssel selbst. */
export function materialName(key) {
  const m = /^([\d.]+)x([\d.]+|\?)(?:\|(.*))?$/.exec(key || '');
  return m ? material({ widthMm: Number(m[1]), heightMm: m[2] === '?' ? null : Number(m[2]), stockNumber: m[3] || null }) : key;
}

/**
 * Filter mit Werten, die im Verlauf vorkommen.
 * @param {string} path z. B. „/history/jobs“
 * @param {string} name Feld
 * @param {string} label Sprachschlüssel
 * @param {object} [more] weitere Angaben des Filters, etwa pinned oder text
 */
export function facet(path, name, label, more = {}) {
  return {
    name, label, type: 'pick', ...more,
    load: async (q, query, signal) => (await api.get(path + '/facets/' + name, { query: { ...query, sort: null, q }, signal, background: true })).items
      .filter(x => x.value !== '').map(x => ({ value: x.value, label: x.label, count: x.count })),
  };
}

