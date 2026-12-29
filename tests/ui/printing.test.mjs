// SPDX-License-Identifier: MIT
// Eingaben der Druckseiten: Etikettenauswahl, Datum im Format der Vorlage, frühe Prüfung.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { byFit, checkField, counterStarts, formatDay, isPlainDay, parseLabels, preselect, readDay, withLabels } from '../../src/Setzerei/wwwroot/ui/printing-input.js';

test('Etikettenauswahl', () => {
  assert.deepEqual(parseLabels('1-3, 5', 10), [1, 2, 3, 5]);
  assert.deepEqual(parseLabels(' 5 ;3–4，1 1', 10), [1, 3, 4, 5]);
  assert.deepEqual(parseLabels('2 - 4', 4), [2, 3, 4]);
  for (const bad of ['', ' ', '0', '3-1', '1-11', 'a', '1,,x', '-3', '1-', '999999999999']) assert.equal(parseLabels(bad, 10), null, bad);
});

test('Datum im Format der Vorlage und zurück', () => {
  for (const [pattern, text] of [['dd.MM.yyyy', '03.09.2026'], ['M/d/yyyy', '9/3/2026'], ['yyyy/M/d', '2026/9/3'], ['yy-MM-dd', '26-09-03'], ['ddMMyyyy', '03092026']]) {
    assert.ok(isPlainDay(pattern), pattern);
    assert.equal(formatDay('2026-09-03', pattern), text);
    assert.equal(readDay(text, pattern), '2026-09-03', pattern);
  }
  for (const pattern of ['', undefined, 'dd. MMMM yyyy', 'dd.MM.', 'KW ww yyyy', 'dd.MM.yyyy HH:mm']) assert.ok(!isPlainDay(pattern), String(pattern));
  assert.equal(readDay('31.02.2026', 'dd.MM.yyyy'), null);
  assert.equal(readDay('morgen', 'dd.MM.yyyy'), null);
  assert.equal(readDay('', 'dd.MM.yyyy'), null);
});

test('frühe Prüfung meldet nur, was sicher falsch ist', () => {
  const text = (rules, value) => checkField({ type: 'text', allowed: 'any', ...rules }, value)?.key ?? null;
  assert.equal(text({ allowed: 'digits' }, '123'), null);
  assert.equal(text({ allowed: 'digits' }, '12a'), 'printing.allowed.digits');
  assert.equal(text({ fixedLength: true, maxLength: 4 }, '123'), 'printing.errExact');
  assert.equal(text({ minLength: 4 }, '123'), 'printing.errAtLeast');
  assert.equal(text({ maxLength: 2 }, '123'), 'common.tooLong');
  assert.equal(text({ allowed: 'code39' }, 'ä'), null, 'Strichcodes prüft der Server');
  assert.equal(checkField({ type: 'integer' }, '1,5')?.key, 'ui.form.errInteger');
  assert.equal(checkField({ type: 'number' }, 'abc'), null, 'Zahlen hängen vom Format der Vorlage ab');
});

test('Meldungen nennen die Beschriftung eines Felds, nicht seine Variable', () => {
  const fields = [{ name: 'VAR_KUNDE_1', label: 'Kunde' }, { name: 'a.b(c)', label: 'Preis $&' }, { name: 'Ort', label: 'Ort' }];
  const said = (key, message) => withLabels({ [key]: [{ key: 'printing.message', args: { message } }] }, fields)[key][0].args.message;
  assert.equal(said('values.VAR_KUNDE_1', 'Bitte einen Wert für „VAR_KUNDE_1“ eingeben.'), 'Bitte einen Wert für „Kunde“ eingeben.');
  assert.equal(said('values.var_kunde_1', 'Enter a value for “VAR_KUNDE_1”.'), 'Enter a value for “Kunde”.');
  assert.equal(said('values.a.b(c)', 'Valeur de « a.b(c) » : trop longue'), 'Valeur de « Preis $& » : trop longue');
  assert.equal(said('values.VAR_KUNDE_1', 'VAR_KUNDE_1 ohne Anführungszeichen'), 'VAR_KUNDE_1 ohne Anführungszeichen');
  assert.equal(said('values.Ort', '„Ort“ ist zu lang'), '„Ort“ ist zu lang');
  assert.equal(said('quantity', '„VAR_KUNDE_1“'), '„VAR_KUNDE_1“', 'andere Felder bleiben');
  const plain = { quantity: [{ key: 'common.required' }], 'values.VAR_KUNDE_1': [{ key: 'common.required' }] };
  assert.deepEqual(withLabels(plain, fields), plain);
  assert.equal(withLabels(undefined, fields), undefined);
});

test('Druckerwahl: passendes Material zuerst, ein falsches nie stillschweigend', () => {
  const p = (id, fits, health = 'ready', held = false) => ({ id, fits, held, status: { health } });
  const ids = (list) => byFit(list).map(x => x.id).join('');
  assert.equal(ids([p('a', false), p('b', null), p('c', true), p('d', true)]), 'cdba');

  const all = [p('a', false), p('b', null), p('c', true, 'error'), p('d', true, 'warning')];
  assert.equal(preselect(all, {}), 'd', 'bereit und passend');
  assert.equal(preselect(all, { last: 'b' }), 'b', 'der letzte für diese Vorlage');
  assert.equal(preselect(all, { last: 'a' }), 'd', 'im letzten liegt jetzt anderes Material');
  assert.equal(preselect(all, { stored: 'a', last: 'b' }), 'a', 'in der Vorlage festgelegt');
  assert.equal(preselect(all, { wanted: 'c', stored: 'a' }), 'c', 'in der Adresse verlangt');
  assert.equal(preselect(all, { wanted: 'weg', last: 'weg' }), 'd');
  assert.equal(preselect([p('a', false), p('b', null)], {}), 'b', 'unbekanntes Material vor falschem');
  assert.equal(preselect([p('a', false), p('c', true, 'ready', true)], {}), 'a', 'sonst der bereite; die Seite warnt');
  assert.equal(preselect([], {}), undefined);
});

test('Zähler: Unverändertes bestimmt der Server, eine eingegebene Nummer gilt einmal', () => {
  const fields = [
    { name: 'Serie', type: 'counter', nextNumber: true, default: '7' }, { name: 'Code', type: 'text', nextNumber: true, default: 'A9' },
    { name: 'Platz', type: 'counter', nextNumber: false, default: '1' }, { name: 'Kunde', type: 'text', default: 'Muster' },
  ];
  const starts = counterStarts(fields);
  const shown = { Serie: '7', Code: 'A9', Platz: '1', Kunde: 'Muster' };
  assert.deepEqual(starts.wanted(shown), { Kunde: 'Muster' }, 'auch ein Zähler über Buchstaben geht unverändert nicht mit');

  const typed = { ...shown, Serie: '3', Code: 'A2', Platz: '17' };
  assert.deepEqual(starts.wanted(typed), typed);
  assert.deepEqual(starts.printed(starts.wanted(typed), typed), { Serie: '7', Code: 'A9' }, 'Platz merkt sich nichts und bleibt stehen');
  assert.deepEqual(starts.printed(starts.wanted(typed), { ...typed, Serie: '4' }), { Code: 'A9' }, 'inzwischen schon die nächste Eingabe');
  assert.deepEqual(starts.printed(starts.wanted(shown), shown), {});

  const fresh = [{ name: 'Serie', default: '9' }, { name: 'Code', default: 'B0' }, { name: 'Platz', default: '1' }];
  assert.deepEqual(starts.refresh(fresh, { ...shown, Serie: '3' }), { Code: 'B0' }, 'eine Eingabe bleibt stehen');
  assert.deepEqual(starts.defaults(), { Serie: '9', Code: 'B0', Platz: '1' });
  assert.deepEqual(starts.wanted({ ...shown, Serie: '9', Code: 'B0' }), { Kunde: 'Muster' });
});
