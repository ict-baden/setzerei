// SPDX-License-Identifier: MIT
// Tests für das Zurechtlegen hochgeladener Dateien (ui/exchange-files.js).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { asArchive } from '../../src/Setzerei/wwwroot/ui/exchange-files.js';

const files = (...paths) => paths.map(path => ({ path, file: null }));
const paths = (list) => list.map(x => x.path);

test('Entpacktes Archiv verliert den Namen seines Ordners', () => {
  const list = files('ablage/Voll/a.txt', 'ablage/.setzerei/archiv.json', 'ablage/.setzerei/fassungen/x.txt');
  assert.equal(asArchive(list), list[1]);
  assert.deepEqual(paths(list), ['Voll/a.txt', '.setzerei/archiv.json', '.setzerei/fassungen/x.txt']);
});

test('Ohne Verzeichnis oder mit fremden Dateien daneben bleibt jeder Pfad', () => {
  for (const list of [files('ablage/a.txt', 'ablage/b.txt'), files('ablage/.setzerei/archiv.json', 'anderes/b.txt'), files('x/ablage/.setzerei/archiv.json', 'x/ablage/a.txt'), []]) {
    const before = paths(list);
    assert.equal(asArchive(list), null);
    assert.deepEqual(paths(list), before);
  }
});

test('Das Verzeichnis eines schon ausgepackt gewählten Archivs wird gefunden', () => {
  const list = files('a.txt', '.setzerei/archiv.json');
  assert.equal(asArchive(list), list[1]);
});
