// SPDX-License-Identifier: MIT
// Änderungen an einer Vorlage so sagen, dass man sie ohne Kenntnis des Dateiformats versteht. Ohne DOM; getestet in tests/ui/label-change.test.mjs.

import { has, t } from './i18n.js';

const field = (json, name) => {
  const m = new RegExp('"' + name + '":("(?:[^"\\\\]|\\\\.)*"|-?[\\d.]+)').exec(json);
  if (!m) return new RegExp('"' + name + '":"([^"]+…)$').exec(json)?.[1] ?? null; // gekürzter Text
  try { return JSON.parse(m[1]); } catch { return null; }
};

/** Stelle der Änderung: ohne die einzige Seite, die Eigenschaft in der Sprache der Person. */
export function changePlace(path) {
  return path.split(' › ').filter(x => x !== 'pages[1]').map((x, i, all) => (i === all.length - 1 && i > 0 && has('library.prop.' + x) ? t('library.prop.' + x) : x)).join(' › ');
}

/** Wert vorher oder nachher. Ein ganzes Objekt steht im Dateiformat da; zu sehen ist davon, woran man es erkennt: Inhalt, Vorgabe, Bilddatei oder Größe. */
export function changeValue(value) {
  if (value == null) return '';
  if (value === 'true' || value === 'false') return t(value === 'true' ? 'ui.common.yes' : 'ui.common.no');
  if (!value.startsWith('{')) return value;
  for (const name of ['content', 'defaultValue', 'path', 'expression']) {
    const found = field(value, name);
    if (found != null && found !== '') return String(found);
  }
  const [width, height, length] = ['widthMm', 'heightMm', 'lengthMm'].map(x => field(value, x));
  if (width != null && height != null) return `${width} × ${height} mm`;
  if (length != null) return `${length} mm`;
  return field(value, 'prompt') || field(value, 'name') || value;
}
