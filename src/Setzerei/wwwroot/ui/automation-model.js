// SPDX-License-Identifier: MIT
// Automatiken ohne Oberfläche: Vorlagen des Assistenten, Vorgaben je Quelle, Zugriff auf Angaben über ihren Weg, passende Felder.
// Rein und ohne DOM, getestet in tests/ui/automation.test.mjs.

/** Arten von Quellen mit ihrem Symbol. */
export const SOURCES = { folder: 'folder', http: 'globe', tcp: 'network', database: 'layers', schedule: 'clock', mail: 'mail' };

/** Vorgaben je Quelle; sie entsprechen denen des Servers. */
const SOURCE_DEFAULTS = {
  folder: { root: '', path: '', pattern: '*.*', order: 'time', settleSeconds: 2, pollSeconds: 5, afterwards: 'move', doneFolder: 'done', errorFolder: 'failed' },
  http: { networks: [] },
  tcp: { port: 0, end: 'close', endText: '<CR><LF>', length: 1, idleMilliseconds: 500, networks: [], answer: true },
  database: { connectionId: '', table: '', selection: 'flag', keyColumn: '', skipExisting: true, flagColumn: '', flagNew: '0', flagDone: '1', flagFailed: '9', pollSeconds: 10 },
  schedule: { kind: 'times', minutes: 60, times: [], days: [], catchUp: false, connectionId: null, table: null },
  mail: { host: '', port: 993, security: 'tls', userName: '', folder: 'INBOX', senders: [], subject: null, content: 'attachments', pattern: '*.*', afterwards: 'seen', moveTo: null, pollSeconds: 60 },
};

const FORMAT = { kind: 'csv', encoding: 'auto', delimiter: ';', qualifier: '"', headerRow: true, startRow: 1, columns: [], recordPath: null, split: 'whole', splitText: null, fields: [], numbers: 'auto' };

/** Häufige Fälle für den Assistenten: Quelle, Aufbau der Daten und was sonst vom Üblichen abweicht. */
export const PRESETS = [
  { id: 'csvFolder', icon: 'folder', source: 'folder', folder: { pattern: '*.csv' }, format: { kind: 'csv' } },
  { id: 'http', icon: 'globe', source: 'http', format: { kind: 'json' }, reply: { answer: 'printed' } },
  { id: 'database', icon: 'layers', source: 'database', format: { kind: 'json' }, repeats: 'print' },
  { id: 'schedule', icon: 'clock', source: 'schedule', format: { kind: 'none' }, repeats: 'print' },
  { id: 'mail', icon: 'mail', source: 'mail', mail: { pattern: '*.csv' }, format: { kind: 'csv' } },
  { id: 'device', icon: 'network', source: 'tcp', tcp: { end: 'text', answer: false }, format: { kind: 'text', split: 'whole' }, repeats: 'print' },
  { id: 'printData', icon: 'print', source: 'tcp', tcp: { end: 'close', answer: false }, format: { kind: 'printData' }, repeats: 'print' },
  { id: 'jobFolder', icon: 'file', source: 'folder', folder: { pattern: '*.job' }, format: { kind: 'jobs' } },
  { id: 'xmlFolder', icon: 'tree', source: 'folder', folder: { pattern: '*.xml' }, format: { kind: 'xml' } },
];

const copy = (x) => (x === undefined ? undefined : JSON.parse(JSON.stringify(x)));

/** Ein Text, in dem geschweifte Klammern keine Felder sind. */
export const literal = (text) => ({ kind: 'text', source: String(text).replace(/[{}]/g, '$&$&') });
/** Gegenstück zu literal: der Text, wenn er keine Felder enthält, sonst null. */
export function plain(rule) {
  if (!rule || rule.kind !== 'text') return null;
  const text = rule.source.replace(/\{\{|\}\}/g, '');
  return /[{}]/.test(text) ? null : rule.source.replace(/\{\{/g, '{').replace(/\}\}/g, '}');
}
export const fromField = (name) => ({ kind: 'field', source: name });

/** Eine leere Quelle dieser Art mit allen Vorgaben. */
export function sourceOf(kind, options = {}, own = {}) {
  const s = { ...copy(SOURCE_DEFAULTS[kind]), ...copy(own) };
  if (kind === 'folder' && options.folders?.length === 1) s.root = options.folders[0];
  if (kind === 'mail' && options.mailServers?.length === 1) setMailServer(s, options.mailServers[0]);
  if (kind === 'tcp') s.port = options.freePort || options.tcpFrom || 0;
  return s;
}

/** Ein leerer Druck. */
export const newStep = () => ({ name: null, conditions: [], anyCondition: false, template: literal(''), printer: null, quantity: null, copies: null, jobName: null, values: {}, matchNames: true, cutValues: false, combine: true });

/** Entwurf nach einer Vorlage des Assistenten. */
export function draftOf(preset, options = {}) {
  const me = options.accounts?.[0];
  return {
    source: { kind: preset.source, [preset.source]: sourceOf(preset.source, options, preset[preset.source]) },
    format: { ...copy(FORMAT), ...preset.format }, steps: [newStep()], allSteps: false, skipUnmatched: false, repeats: preset.repeats || 'skip', repeatHours: 24, attempts: 5,
    reply: { answer: 'accepted', timeoutSeconds: 30, text: null, file: null, database: null, webhook: null, log: null, ...preset.reply }, runAs: me ? { kind: me.kind, id: me.id } : null,
  };
}

/** Entwurf vom Server mit allen Vorgaben, damit jedes Formular einen Wert findet. */
export function complete(definition, options = {}) {
  const d = copy(definition);
  const kind = d.source.kind;
  d.source[kind] = { ...sourceOf(kind, options), ...d.source[kind] };
  d.format = { ...copy(FORMAT), ...d.format };
  d.steps = d.steps.map(s => ({ ...newStep(), ...s }));
  return d;
}

/** Diese Quellen und Einstellungen bestimmen das Format selbst. */
export function fixedFormat(definition) {
  const { kind } = definition.source;
  if (kind === 'database') return 'json';
  return kind === 'schedule' ? (definition.source.schedule?.connectionId ? 'json' : 'none') : null;
}

const parts = (path) => path.split('.').flatMap(p => { const m = /^(\w+)\[(\d+)\]$/.exec(p); return m ? [m[1], Number(m[2])] : [p]; });

/** Wert an einem Weg wie „source.folder.path“ oder „steps[0].quantity“. */
export const getPath = (o, path) => parts(path).reduce((x, k) => x?.[k], o);

/** Setzt einen Wert; fehlende Stufen entstehen dabei. */
export function setPath(o, path, value) {
  const keys = parts(path);
  const last = keys.pop();
  let x = o;
  for (const [i, k] of keys.entries()) x = x[k] ??= typeof keys[i + 1] === 'number' ? [] : {};
  x[last] = value;
}

const clean = (s) => s.toLocaleLowerCase().replace(/[\s_-]+/g, '');

/**
 * Feld der Eingabe zu einem Feld der Vorlage, wie der Server es von selbst findet: gleicher Name ohne Groß und Klein, bei verschachtelten
 * Eingaben genügt der letzte Teil, wenn er nur einmal vorkommt.
 */
export function sameName(name, fields) {
  const low = name.toLowerCase();
  const exact = fields.find(f => f.toLowerCase() === low);
  if (exact) return exact;
  const ends = fields.filter(f => f.length > name.length && '.@'.includes(f.at(-name.length - 1)) && f.toLowerCase().endsWith(low));
  return ends.length === 1 ? ends[0] : null;
}

/** Vorschlag, wenn die Namen sich nur in Leerzeichen, Unterstrichen oder einem Zusatz unterscheiden („Artikel-Nr“ zu „artikel_nr“). */
export function similarName(name, fields) {
  const want = clean(name);
  const last = (f) => clean(f.split(/[.@]/).at(-1));
  const same = fields.filter(f => last(f) === want);
  if (same.length === 1) return same[0];
  if (want.length < 4) return null;
  const near = fields.filter(f => last(f).length >= 4 && (last(f).startsWith(want) || want.startsWith(last(f))));
  return near.length === 1 ? near[0] : null;
}

/** Ordnet Feldern der Vorlage ohne eigene Regel ähnlich benannte der Eingabe zu. Liefert die ergänzten Regeln. */
export function suggestValues(step, templateFields, fields) {
  const values = {};
  for (const f of templateFields) {
    if (Object.keys(step.values).some(k => k.toLowerCase() === f.name.toLowerCase())) continue;
    if (step.matchNames && sameName(f.name, fields)) continue;
    const found = similarName(f.name, fields);
    if (found) values[f.name] = fromField(found);
  }
  return values;
}

/** Fügt Text an der Marke eines Eingabefelds ein: in Texten {Feld}, in Formeln [Feld]. */
export const placeholder = (kind, name) => (kind === 'formula' ? `[${name}]` : `{${name}}`);

/** Beginn eines Feldwegs → Abschnitt des Aufbaus. */
/** Mailserver und Port in einem Text, wie sie in den Einstellungen stehen; IPv6-Adressen in Klammern. */
export const mailServerText = (mail) => (mail.host ? (mail.host.includes(':') ? `[${mail.host}]` : mail.host) + ':' + mail.port : '');

/** Übernimmt einen Eintrag der Einstellungen; zum üblichen Port gehört die übliche Verschlüsselung. */
export function setMailServer(mail, text) {
  const at = text.lastIndexOf(':');
  mail.host = at < 0 ? text : text.slice(0, at).replace(/^\[|\]$/g, '');
  mail.port = at < 0 ? 993 : Number(text.slice(at + 1));
  if (mail.port === 993) mail.security = 'tls';
  else if (mail.port === 143) mail.security = 'startTls';
}

export const sectionOf = (path) => (path.startsWith('source') || path === 'password' ? 'source' : path.startsWith('format') ? 'format' : path.startsWith('steps') || ['allSteps', 'skipUnmatched'].includes(path) ? 'print' : path.startsWith('reply') ? 'reply' : 'rules');

/** Meldungen eines Abschnitts. */
export const problemsOf = (problems, sections) => Object.fromEntries(Object.entries(problems || {}).filter(([path]) => sections.includes(sectionOf(path))));

/** Bytes als Base64, stückweise: Ein Aufruf mit allen Bytes sprengt den Stapel. */
export function toBase64(bytes) {
  let text = '';
  for (let i = 0; i < bytes.length; i += 0x8000) text += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(text);
}

/** Aufruf des HTTP-Eingangs für die Eingabeaufforderung. */
export function curlOf(url, key, format) {
  const body = { json: `-H "Content-Type: application/json" -d "{\\"Artikel\\": \\"4711\\"}"`, xml: '--data-binary @daten.xml', form: '-d "Artikel=4711"' }[format] || '--data-binary @daten.csv';
  return `curl -X POST "${url}" -H "Authorization: Bearer ${key}" ${body}`;
}

/** Ein leeres Feld eines Textes. */
export const newField = () => ({ name: '', find: 'between', line: 1, from: 1, length: 0, after: null, before: null, pattern: null, required: true });

/**
 * Macht aus einer Markierung im Beispiel ein Feld: Steht davor auf derselben Zeile eine eindeutige Beschriftung, gilt „zwischen“ ihr und dem
 * nächsten Zeichen, sonst die Stelle. Bei fester Breite zählt nur die Stelle. null: nichts oder mehr als eine Zeile markiert.
 */
export function fieldFromText(kind, text, start, end, format = {}) {
  if (end <= start || text.slice(start, end).includes('\n')) return null;
  const lineStart = text.lastIndexOf('\n', start - 1) + 1;
  const from = start - lineStart + 1;
  const length = end - start;
  if (kind === 'fixed') return { name: '', from, length };
  const line = text.slice(0, start).split('\n').length;
  const lineEnd = text.indexOf('\n', end) < 0 ? text.length : text.indexOf('\n', end);
  const before = text.slice(lineStart, start);
  const label = /[^;,|\t]*$/.exec(before)[0].trimStart();
  const next = text.slice(end, lineEnd);
  // Die Beschriftung muss die erste ihrer Art sein: Gesucht wird von vorn, je Datensatz.
  const scope = format.split === 'lines' ? text.slice(lineStart, lineEnd) : text;
  const at = format.split === 'lines' ? start - lineStart : start;
  if (label.trim().length > 1 && scope.indexOf(label) + label.length === at) {
    const stop = /^\s*(?:\p{L}+|\S)/u.exec(next)?.[0] || null;
    if (!stop || !text.slice(start, end).includes(stop)) return { ...newField(), name: label.replace(/[\s:=#]+$/, '').trim(), after: label, before: stop };
  }
  return { ...newField(), find: 'position', line: format.split === 'lines' ? 1 : line, from, length: next ? length : 0 };
}

/** Feld, das nur die ganze Zeile nennt: der Vorschlag für Text, solange niemand etwas markiert hat. */
const isWholeLine = (f) => f.find === 'position' && f.from === 1 && !f.length && /^F\d+$/.test(f.name);

/**
 * Ergänzt den Aufbau um das markierte Feld und räumt den Vorschlag „ganze Zeile“ weg. Steht die Beschriftung nur auf einer von mehreren Zeilen,
 * gehören die Zeilen zusammen: Dann ist der ganze Text ein Datensatz. false: nichts Brauchbares markiert.
 */
export function addMarked(format, text, start, end) {
  if (format.kind === 'fixed') {
    const column = fieldFromText('fixed', text, start, end);
    if (column) format.columns.push(column);
    return !!column;
  }
  const kept = format.fields.filter(f => !isWholeLine(f));
  let made = fieldFromText('text', text, start, end, format);
  if (!made) return false;
  const lines = text.split('\n').filter(l => l.trim());
  if (format.split === 'lines' && !kept.length && made.after && lines.length > 1 && lines.filter(l => l.includes(made.after)).length === 1) {
    format.split = 'whole';
    made = fieldFromText('text', text, start, end, format);
  }
  format.fields = [...kept, made];
  return true;
}
