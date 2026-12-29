// SPDX-License-Identifier: MIT
// Eingaben der Druckseiten ohne Oberfläche: Etikettenauswahl „1-3, 5“, Datum im Format der Vorlage, Prüfung eines Felds.
// Tests: tests/ui/printing.test.mjs.

/**
 * Liest eine Auswahl von Etiketten wie „1-3, 5“.
 * @param {string} text
 * @param {number} max höchste Nummer
 * @returns {number[]|null} aufsteigend ohne Doppelte; null, wenn etwas nicht passt
 */
export function parseLabels(text, max) {
  const found = new Set();
  const parts = String(text ?? '').replace(/\s*[-–]\s*/g, '-').split(/[,;，、\s]+/).filter(Boolean);
  for (const part of parts) {
    const m = /^(\d{1,9})(?:-(\d{1,9}))?$/.exec(part);
    if (!m) return null;
    const from = Number(m[1]);
    const to = Number(m[2] ?? m[1]);
    if (from < 1 || to < from || to > max) return null;
    for (let i = from; i <= to; i++) found.add(i);
  }
  return found.size ? [...found].sort((a, b) => a - b) : null;
}

const DAY_TOKENS = /dd|d|MM|M|yyyy|yy/g;

/** Besteht ein Datumsformat nur aus Tag, Monat, Jahr als Zahl und Trennzeichen? Dann passt der Datumswähler des Browsers. */
export function isPlainDay(pattern) {
  if (!pattern) return false;
  const tokens = pattern.match(DAY_TOKENS) || [];
  const kinds = tokens.map(x => x[0]).sort().join('');
  return kinds === 'Mdy' && /^[./\- ]*$/.test(pattern.replace(DAY_TOKENS, ''));
}

/**
 * Tag „2026-12-23“ im Format der Vorlage, z. B. „23.12.2026“.
 * @param {string} iso
 * @param {string} pattern
 */
export function formatDay(iso, pattern) {
  const [y, m, d] = iso.split('-');
  const parts = { dd: d, d: String(Number(d)), MM: m, M: String(Number(m)), yyyy: y, yy: y.slice(-2) };
  return pattern.replace(DAY_TOKENS, x => parts[x]);
}

/**
 * Umkehrung von formatDay().
 * @returns {string|null} null, wenn der Text kein Tag in diesem Format ist
 */
export function readDay(text, pattern) {
  const order = [];
  const source = pattern.replace(/[.*+?^${}()|[\]\\/]/g, '\\$&').replace(DAY_TOKENS, (x) => { order.push(x[0]); return x === 'yyyy' ? '(\\d{4})' : x === 'yy' ? '(\\d{2})' : '(\\d{1,2})'; });
  const m = new RegExp('^' + source + '$').exec(String(text ?? '').trim());
  if (!m) return null;
  const v = Object.fromEntries(order.map((k, i) => [k, Number(m[i + 1])]));
  const year = v.y < 100 ? 2000 + v.y : v.y;
  const day = new Date(Date.UTC(year, v.M - 1, v.d));
  if (day.getUTCMonth() !== v.M - 1 || day.getUTCDate() !== v.d) return null;
  return day.toISOString().slice(0, 10);
}

/**
 * Zählt das Feld? Ein Zähler über Buchstaben ist ein Textfeld; dass er zählt, sagt nextNumber: Die Vorgabe ist dann die nächste freie Nummer.
 * @param {{type: string, nextNumber?: boolean}} f
 */
export const isCounter = (f) => f.type === 'counter' || !!f.nextNumber;

/**
 * Startwerte von Zählern auf einer Druckseite. Was niemand geändert hat, geht nicht mit: Der Server nimmt seine nächste freie Nummer, auch wenn
 * inzwischen jemand anderes gedruckt hat. Eine eingegebene Nummer eines Zählers, der sich seinen Stand merkt, gilt für einen Druck.
 * @param {Array<{name: string, type: string, nextNumber?: boolean, default: string}>} fields
 */
export function counterStarts(fields) {
  const counters = fields.filter(isCounter);
  const shown = new Map(counters.map(x => [x.name, x.default]));
  return {
    /** Werte für den Druck, ohne unveränderte Zähler. @param {Record<string, any>} values */
    wanted: (values) => Object.fromEntries(Object.entries(values).filter(([n, v]) => !shown.has(n) || v !== shown.get(n))),
    /**
     * Gedruckt mit den Werten sent: Welche Felder zeigen wieder, was der Server vorgibt? Eine seither geänderte Eingabe bleibt.
     * @param {Record<string, any>} sent @param {Record<string, any>} current
     * @returns {Record<string, string>}
     */
    printed: (sent, current) => Object.fromEntries(counters.filter(x => x.nextNumber && x.name in sent && current[x.name] === sent[x.name]).map(x => [x.name, shown.get(x.name)])),
    /**
     * Neue Vorgaben des Servers. Liefert die Felder, die sie zeigen sollen; eine Eingabe bleibt stehen.
     * @param {Array<{name: string, default: string}>} fresh @param {Record<string, any>} current
     * @returns {Record<string, string>}
     */
    refresh(fresh, current) {
      const next = {};
      for (const x of counters) {
        const now = fresh.find(y => y.name === x.name)?.default;
        if (now == null || now === shown.get(x.name)) continue;
        if (current[x.name] === shown.get(x.name)) next[x.name] = now;
        shown.set(x.name, now);
      }
      return next;
    },
    /** Was die Zähler zeigen, wenn niemand etwas eingibt. */
    defaults: () => Object.fromEntries(shown),
  };
}

/** Zeichenvorräte, die der Browser selbst prüfen kann. Strichcode-Vorräte prüft der Server. */
const ALLOWED = {
  digits: /^[0-9]*$/, alphanumeric: /^[\p{L}\p{Nd}]*$/u, letters: /^\p{L}*$/u, hexadecimal: /^[0-9A-Fa-f]*$/, digitsAndUppercase: /^[0-9A-Z]*$/,
};

/** Hat dieser Zeichenvorrat einen eigenen Hinweis? */
export const isKnownSet = (allowed) => Object.hasOwn(ALLOWED, allowed);

/**
 * Prüft einen eingegebenen Text gegen die Regeln des Felds. Maßgeblich ist der Server; dies meldet nur früh, was sicher falsch ist.
 * @param {{type: string, minLength?: number, maxLength?: number, fixedLength?: boolean, allowed?: string}} f
 * @param {string} text nicht leer
 * @returns {{key: string, args?: object}|null}
 */
export function checkField(f, text) {
  if (f.type === 'integer' || f.type === 'counter') return /^[+-]?\d+$/.test(text) ? null : { key: 'ui.form.errInteger' };
  if (f.type !== 'text') return null;
  const length = text.length;
  if (f.fixedLength && f.maxLength && length !== f.maxLength) return { key: 'printing.errExact', args: { count: f.maxLength } };
  if (f.minLength && length < f.minLength) return { key: 'printing.errAtLeast', args: { count: f.minLength } };
  if (f.maxLength && length > f.maxLength) return { key: 'common.tooLong', args: { max: f.maxLength } };
  if (isKnownSet(f.allowed) && !ALLOWED[f.allowed].test(text)) return { key: 'printing.allowed.' + f.allowed };
  return null;
}

/**
 * Feldfehler einer Vorlage mit der Beschriftung des Felds statt des Namens der Variablen, den am Bildschirm niemand sieht: „Kunde“ statt
 * „VAR_KUNDE_1“. Die Meldungen kommen fertig vom Server, der Name steht darin in Anführungszeichen.
 * @param {Record<string, Array<{key: string, args?: object}>>|undefined} errors aus der Antwort, z. B. unter „values.Kunde“
 * @param {Array<{name: string, label: string}>} fields
 */
export function withLabels(errors, fields) {
  if (!errors) return errors;
  return Object.fromEntries(Object.entries(errors).map(([key, list]) => {
    const name = /^(?:values|counterStarts|records\[\d+\])\.(.+)$/s.exec(key)?.[1];
    const field = name && fields.find(x => x.name.toLowerCase() === name.toLowerCase());
    if (!field?.label || field.label === field.name) return [key, list];
    const quoted = new RegExp('([„“«"]\\s?)' + field.name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + '(?=\\s?[“”»"])', 'i');
    const fix = (text) => (typeof text === 'string' ? text.replace(quoted, (_all, quote) => quote + field.label) : text);
    return [key, list.map(x => (x.args ? { ...x, args: { ...x.args, message: fix(x.args.message), detail: fix(x.args.detail) } } : x))];
  }));
}

/**
 * Drucker in der Reihenfolge der Auswahl: zuerst die, in denen passendes Material liegt, dann die ohne Angabe, zuletzt die mit anderem.
 * @template {{fits?: boolean|null}} T
 * @param {T[]} targets nach Name
 * @returns {T[]}
 */
export function byFit(targets) {
  const rank = (p) => (p.fits === true ? 0 : p.fits === false ? 2 : 1);
  return targets.map((p, i) => ({ p, i })).sort((a, b) => rank(a.p) - rank(b.p) || a.i - b.i).map(x => x.p);
}

/**
 * Drucker, der für eine Vorlage vorgewählt ist: der verlangte, der in ihr hinterlegte, der zuletzt für sie benutzte, sonst ein bereiter mit
 * passendem Material. Einer mit falschem Material kommt nur vor, wenn ihn jemand ausdrücklich festgelegt hat oder nichts anderes da ist.
 * @param {Array<{id: string, held: boolean, fits?: boolean|null, status?: {health: string}}>} targets
 * @param {{wanted?: string|null, stored?: string|null, last?: string|null}} o
 * @returns {string|undefined}
 */
export function preselect(targets, o) {
  const known = (id) => targets.find(p => p.id === id);
  const fixed = known(o.wanted) || known(o.stored);
  if (fixed) return fixed.id;
  const last = known(o.last);
  if (last && last.fits !== false) return last.id;
  const list = byFit(targets);
  const ready = (some, health) => some.find(p => !p.held && p.status?.health === health);
  for (const some of [list.filter(p => p.fits === true), list.filter(p => p.fits == null), list]) {
    const found = ready(some, 'ready') || ready(some, 'warning');
    if (found) return found.id;
  }
  return list[0]?.id;
}
