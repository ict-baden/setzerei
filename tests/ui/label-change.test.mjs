// SPDX-License-Identifier: MIT
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { changePlace, changeValue } from '../../src/Setzerei/wwwroot/ui/label-change.js';

test('Stelle: ohne die einzige Seite, unbekannte Eigenschaften bleiben stehen', () => {
  assert.equal(changePlace('Etikett „A“ › pages[1] › Objekt „Text 9“'), 'Etikett „A“ › Objekt „Text 9“');
  assert.equal(changePlace('Etikett „A“ › setup › gapMm'), 'Etikett „A“ › setup › gapMm');
  assert.equal(changePlace('version'), 'version');
});

test('Wert: ein Objekt zeigt, woran man es erkennt, auch wenn der Text gekürzt ist', () => {
  assert.equal(changeValue('{"type":"text","id":"item-9","name":"Text 9","x":26,"content":"Hergestellt \\"hier\\"","fontHeightMm":2.4}'), 'Hergestellt "hier"');
  assert.equal(changeValue('{"type":"rectangle","id":"r","name":"Rahmen","widthMm":98,"heightMm":58.5}'), '98 × 58.5 mm');
  assert.equal(changeValue('{"type":"line","lengthMm":100}'), '100 mm');
  assert.equal(changeValue('{"kind":"prompt","name":"Charge","prompt":"Chargennummer","defaultValue":""}'), 'Chargennummer');
  assert.equal(changeValue('{"type":"text","content":"' + 'a'.repeat(200) + '…'), 'a'.repeat(200) + '…');
  assert.equal(changeValue('26'), '26');
  assert.equal(changeValue(null), '');
});
