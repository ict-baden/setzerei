// SPDX-License-Identifier: MIT
// Tests für ui/webapps-input.js: Scanner, Barcode zum Drucken, Werte aus der Adresse, Vorlagensuche, Maske.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { inputLog, isRepeated, isScan, maskRows, mergeDraft, moved, pairByName, presets, queueScan, templateFor, withoutCode } from '../../src/Setzerei/wwwroot/ui/webapps-input.js';

test('Scanner: vier und mehr Zeichen dicht hintereinander', () => {
  assert.equal(isScan([0, 8, 16, 25, 33]), true);
  assert.equal(isScan([0, 120, 260, 380]), false, 'getippt');
  assert.equal(isScan([0, 5, 10]), false, 'zu kurz, um sicher zu sein');
  assert.equal(isScan([]), false);
});

test('Barcode zum Drucken: allein im Feld, hinter dem Wert, gar nicht', () => {
  assert.equal(withoutCode('DRUCK', '4711', 'DRUCK'), '4711', 'ersetzte den markierten Inhalt');
  assert.equal(withoutCode('4711DRUCK', '4711', 'DRUCK'), '4711');
  assert.equal(withoutCode('4711', '', 'DRUCK'), null);
  assert.equal(withoutCode('4711', '', null), null);
  assert.equal(withoutCode('4711', '', ''), null);
});

test('Barcode zum Drucken: doppelt gelesen ist ein Auftrag, nach einer Eingabe oder Pause ein neuer', () => {
  assert.equal(isRepeated(null, 1000), false, 'noch nichts gedruckt');
  assert.equal(isRepeated({ at: 1000, changed: false }, 1250), true);
  assert.equal(isRepeated({ at: 1000, changed: true }, 1250), false);
  assert.equal(isRepeated({ at: 1000, changed: false }, 4000), false);
  assert.equal(isRepeated({ at: 1000, changed: false }, 1900, 800), false);
});

test('Scans während des Druckens: der Druckcode zählt nur nach einem anderen Scan', () => {
  const queue = [];
  assert.equal(queueScan(queue, 'DRUCK', 'DRUCK'), false);
  assert.equal(queueScan(queue, 'A-1', 'DRUCK'), true);
  assert.equal(queueScan(queue, 'DRUCK', 'DRUCK'), true);
  assert.equal(queueScan(queue, 'DRUCK', 'DRUCK'), false);
  assert.deepEqual(queue, ['A-1', 'DRUCK']);
  assert.equal(queueScan(queue, 'DRUCK', null), true, 'ohne Druckcode ist es ein gewöhnlicher Wert');
});

test('Wer ein Feld bestimmt: der gewählte Eintrag, bis jemand selbst etwas eingibt', () => {
  const log = inputLog();
  // Vorgabe des Artikels: ihr Eintrag füllt aus, das Feld selbst wartet noch auf eine Eingabe
  assert.deepEqual(log.fill('Artikel', ['Name', 'Einheit']), ['Name', 'Einheit']);
  assert.equal(log.isOpen('Artikel'), true);
  assert.equal(log.isOpen('Name'), false);
  log.edit('Artikel');
  assert.equal(log.isOpen('Artikel'), false);
  log.edit('Name'); // danach von Hand geändert: Der Eintrag überschreibt es nicht mehr
  assert.deepEqual(log.fill('Artikel', ['Name', 'Einheit']), ['Einheit']);
  assert.equal(log.source('Name'), null);
  assert.equal(log.source('Einheit'), 'Artikel');
  log.edit('Artikel'); // neu gewählt: alles gehört wieder dazu
  assert.deepEqual(log.fill('Artikel', ['Name', 'Einheit']), ['Name', 'Einheit']);
  assert.deepEqual(log.clear('Artikel', ['Name', 'Einheit']), ['Name', 'Einheit']);
  assert.deepEqual(log.clear('Artikel', ['Name', 'Einheit']), [], 'schon geleert');
  log.edit('Artikel');
  log.printed();
  assert.equal(log.isOpen('Artikel'), true);
});

test('Ohne Eintrag verschwinden Vorgaben, die zum alten Wert gehören; Eingegebenes und Unberührtes bleibt', () => {
  const log = inputLog();
  assert.deepEqual(log.clear('Artikel', ['Name']), [], 'niemand hat den Artikel geändert');
  log.edit('Einheit');
  log.edit('Artikel');
  assert.deepEqual(log.clear('Artikel', ['Name', 'Einheit']), ['Name']);
});

test('Werte aus der Adresse füllen nur offene Felder', () => {
  const fields = [{ readOnly: false, field: { name: 'Artikel' } }, { readOnly: true, field: { name: 'Werk' } }];
  assert.deepEqual(presets({ artikel: 'A-1', werk: '2', menge: '500' }, fields), { Artikel: 'A-1' });
});

test('Vorlage zu einem Text', () => {
  const templates = [{ name: 'Palette', folder: 'Versand' }, { name: 'Palette groß', folder: 'Versand' }, { name: 'Prüfplakette', folder: 'Produktion' }];
  assert.equal(templateFor(templates, 'palette')?.name, 'Palette', 'genauer Name vor Teiltreffer');
  assert.equal(templateFor(templates, 'pruf')?.name, 'Prüfplakette');
  assert.equal(templateFor(templates, 'versand gro')?.name, 'Palette groß');
  assert.equal(templateFor(templates, 'versand'), null, 'mehrdeutig');
  assert.equal(templateFor(templates, '  '), null);
});

test('Spalten und Felder gleichen Namens', () => {
  assert.deepEqual(pairByName(['ArtikelNr', 'Bezeichnung', 'Preis'], [{ name: 'VAR1', label: 'Artikel-Nr.' }, { name: 'bezeichnung' }, { name: 'Lager' }]),
    [{ column: 'ArtikelNr', field: 'VAR1' }, { column: 'Bezeichnung', field: 'bezeichnung' }]);
});

test('Maske: eingerichtete Felder zuerst, übrige danach, verwaiste bleiben sichtbar', () => {
  const rows = maskRows([{ name: 'ort' }, { name: 'Alt' }], [{ name: 'Name' }, { name: 'Ort' }]);
  assert.deepEqual(rows.map(r => [r.name, !!r.setup, !!r.variable]), [['ort', true, true], ['Alt', true, false], ['Name', false, true]]);
});

test('Verschieben lässt die alte Liste stehen', () => {
  const list = ['a', 'b', 'c'];
  assert.deepEqual(moved(list, 2, 0), ['c', 'a', 'b']);
  assert.deepEqual(moved(list, 0, 3), list);
  assert.deepEqual(list, ['a', 'b', 'c']);
});

test('Eigene Änderungen auf einem neueren Stand', () => {
  const base = { sources: [1], fields: ['a'], drafts: false };
  assert.deepEqual(mergeDraft(base, { sources: [1, 2], fields: ['a'], drafts: false }, { sources: [1], fields: ['b'], drafts: true }), { sources: [1, 2], fields: ['b'], drafts: true });
});
