// SPDX-License-Identifier: MIT
// Web-Anwendungen ohne Oberfläche: Scannereingaben erkennen, Werte aus der Adresse, Vorlage zu einem Text, Maske ordnen.
// Tests: tests/ui/webapps.test.mjs.

import { fold } from './util.js';

/** Größter mittlerer Abstand zweier Zeichen eines Scanners in ms. Niemand tippt vier Zeichen so schnell. */
const SCAN_GAP = 35;

/**
 * Kamen diese Zeichen von einem Scanner?
 * @param {number[]} times Zeitpunkte der Tastendrücke in ms
 */
export function isScan(times) {
  return times.length >= 4 && (times.at(-1) - times[0]) / (times.length - 1) <= SCAN_GAP;
}

/**
 * Steht am Ende eines Felds der Barcode zum Drucken?
 * @param {string} value Inhalt des Felds bei der Eingabetaste
 * @param {string} before Inhalt, bevor die letzte Eingabe begann
 * @param {string|null|undefined} code
 * @returns {string|null} was ohne ihn im Feld steht; null, wenn er nicht dort steht
 */
export function withoutCode(value, before, code) {
  if (!code || !value.endsWith(code)) return null;
  return value === code ? before : value.slice(0, -code.length);
}

/**
 * Werte aus der Adresse für die offenen Felder der Maske. Groß- und Kleinschreibung der Namen ist egal.
 * @param {Record<string, string>} query
 * @param {Array<{readOnly: boolean, field: {name: string}}>} fields
 * @returns {Record<string, string>} Name in der Schreibweise der Vorlage → Wert
 */
export function presets(query, fields) {
  const wanted = new Map(Object.entries(query).map(([k, v]) => [k.toLowerCase(), v]));
  return Object.fromEntries(fields.filter(f => !f.readOnly && wanted.has(f.field.name.toLowerCase())).map(f => [f.field.name, wanted.get(f.field.name.toLowerCase())]));
}

/**
 * Vorlage zu einem gescannten oder getippten Text: die mit genau diesem Namen, sonst die einzige, die passt.
 * @template {{name: string, folder: string}} T
 * @param {T[]} templates
 * @param {string} text
 * @returns {T|null}
 */
export function templateFor(templates, text) {
  const wanted = fold(text.trim());
  if (!wanted) return null;
  const exact = templates.filter(x => fold(x.name) === wanted);
  if (exact.length) return exact.length === 1 ? exact[0] : null;
  const words = wanted.split(/\s+/);
  const found = templates.filter(x => words.every(w => fold(x.folder + ' ' + x.name).includes(w)));
  return found.length === 1 ? found[0] : null;
}

/** Zeichen, die in Spalten- und Feldnamen nichts bedeuten. */
const plain = (s) => fold(s).replace(/[^\p{L}\p{Nd}]/gu, '');

/**
 * Ordnet Spalten und Felder gleichen Namens einander zu; „Artikel-Nr.“ passt zu „artikelnr“.
 * @param {string[]} columns
 * @param {Array<{name: string, label?: string}>} fields
 * @returns {Array<{column: string, field: string}>}
 */
export function pairByName(columns, fields) {
  const pairs = [];
  for (const f of fields) {
    const names = [f.name, f.label || ''].map(plain).filter(Boolean);
    const column = columns.find(c => names.includes(plain(c)));
    if (column) pairs.push({ column, field: f.name });
  }
  return pairs;
}

/**
 * Felder der Maske in ihrer Reihenfolge: zuerst die eingerichteten, dann die übrigen der Vorlagen.
 * @param {object[]} configured Einträge der Anwendung
 * @param {Array<{name: string}>} variables Felder der Vorlagen
 * @returns {Array<{name: string, setup: object|null, variable: object|null}>} setup fehlt: wie in der Vorlage; variable fehlt: in keiner Vorlage
 */
export function maskRows(configured, variables) {
  const same = (a, b) => a.toLowerCase() === b.toLowerCase();
  return [
    ...configured.map(setup => ({ name: setup.name, setup, variable: variables.find(v => same(v.name, setup.name)) || null })),
    ...variables.filter(v => !configured.some(c => same(c.name, v.name))).map(variable => ({ name: variable.name, setup: null, variable })),
  ];
}

/**
 * Verschiebt einen Eintrag; die Liste selbst bleibt, wie sie ist.
 * @template T
 * @param {T[]} list
 * @param {number} from
 * @param {number} to
 * @returns {T[]}
 */
export function moved(list, from, to) {
  if (to < 0 || to >= list.length || from === to) return list;
  const next = [...list];
  next.splice(to, 0, ...next.splice(from, 1));
  return next;
}

/**
 * Überträgt eigene Änderungen an einer Anwendung auf einen neueren Stand, Abschnitt für Abschnitt.
 * @param {Record<string, any>} base Stand, auf dem die eigenen Eingaben beruhen
 * @param {Record<string, any>} mine
 * @param {Record<string, any>} next neuer Stand
 */
export function mergeDraft(base, mine, next) {
  const text = (v) => JSON.stringify(v ?? null);
  return Object.fromEntries(Object.keys({ ...next, ...mine }).map(k => [k, text(mine[k]) === text(base[k]) ? next[k] : mine[k]]));
}

/**
 * Merkt sich, wer den Inhalt eines Felds bestimmt hat: die Person oder der Eintrag, der in einem anderen Feld gewählt wurde. Daran hängt, was eine
 * neue Wahl überschreiben darf, was beim Drucken der Server aus der Tabelle nimmt und wohin der nächste Scan geht.
 */
export function inputLog() {
  let count = 0;
  const chosen = new Map(); // Feld → laufende Nummer der letzten Eingabe oder Wahl
  const filled = new Map(); // Feld → Feld, dessen Eintrag es ausgefüllt hat
  const done = new Set(); // seit dem letzten Druck selbst ausgefüllt
  const at = (name) => chosen.get(name) ?? 0;
  return {
    /** Die Person hat das Feld ausgefüllt, auch durch Scannen oder über die Adresse. */
    edit(name) { chosen.set(name, ++count); filled.delete(name); done.add(name); },
    /** Zu dem Feld gehört jetzt ein anderer Eintrag, ohne dass jemand es angefasst hat. */
    choose(name) { chosen.set(name, ++count); },
    /** Ein Eintrag von source füllt diese Felder. Liefert die, die er überschreiben darf: Was jemand danach selbst eingegeben hat, bleibt. */
    fill(source, names) {
      const free = names.filter(n => at(n) <= at(source));
      for (const n of free) { chosen.delete(n); filled.set(n, source); done.delete(n); }
      return free;
    },
    /** Zu source gibt es keinen Eintrag. Liefert die Felder, deren Inhalt zum vorigen gehört und deshalb weg muss. */
    clear(source, names) {
      const stale = names.filter(n => filled.get(n) === source || (at(source) > 0 && !chosen.has(n) && !filled.has(n)));
      for (const n of stale) { filled.delete(n); chosen.set(n, 0); }
      return stale;
    },
    /** Welches Feld hat es ausgefüllt? */
    source: (name) => filled.get(name) ?? null,
    /** Wartet das Feld noch auf eine Eingabe? Vorgaben zählen nicht als Eingabe. */
    isOpen: (name) => !done.has(name) && !filled.has(name),
    /** Nach dem Drucken mit stehenden Eingaben: Der nächste Scan beginnt wieder vorn. */
    printed() { done.clear(); },
    /** Wieder die Vorgaben. */
    reset() { chosen.clear(); filled.clear(); done.clear(); },
  };
}

/** So lange nach einem Druck wirkt der Barcode zum Drucken nur, wenn sich eine Eingabe geändert hat: Scanner lesen gern doppelt. */
export const PRINT_AGAIN_AFTER = 3000;

/**
 * Wäre das derselbe Druck noch einmal, aus Versehen?
 * @param {{at: number, changed: boolean}|null} last letzter Druck: Zeitpunkt in ms, und ob sich seitdem eine Eingabe geändert hat
 * @param {number} now
 * @param {number} [pause]
 */
export function isRepeated(last, now, pause = PRINT_AGAIN_AFTER) {
  return !!last && !last.changed && now - last.at < pause;
}

/**
 * Hebt einen Scan auf, der während des Druckens kommt. Der Barcode zum Drucken zählt nur, wenn davor etwas anderes gescannt wurde: Allein wäre er der
 * laufende Druck noch einmal.
 * @param {string[]} queue
 * @param {string} text
 * @param {string|null|undefined} printCode
 * @returns {boolean} false: verworfen
 */
export function queueScan(queue, text, printCode) {
  if (printCode && text === printCode && (!queue.length || queue.at(-1) === printCode)) return false;
  queue.push(text);
  return true;
}
