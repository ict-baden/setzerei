// SPDX-License-Identifier: MIT
// Tests für ui/automation-model.js: Vorlagen des Assistenten, Wege, passende Felder.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  PRESETS, SOURCES, addMarked, complete, draftOf, fieldFromText, fixedFormat, getPath, literal, mailServerText, plain, problemsOf, sameName, sectionOf, setMailServer, setPath, similarName, suggestValues, toBase64,
} from '../../src/Setzerei/wwwroot/ui/automation-model.js';

const options = { folders: ['D:\\austausch'], freePort: 9203, accounts: [{ kind: 'user', id: 'u1', name: 'Anna' }] };

test('jede Vorlage ergibt einen vollständigen Entwurf', () => {
  assert.equal(new Set(PRESETS.map(p => p.id)).size, PRESETS.length);
  for (const p of PRESETS) {
    const d = draftOf(p, options);
    assert.ok(p.source in SOURCES);
    assert.ok(d.source[p.source], p.id);
    assert.equal(d.steps.length, 1);
    assert.deepEqual(d.runAs, { kind: 'user', id: 'u1' });
    assert.deepEqual(complete(d), d, 'complete ändert nichts');
    const fixed = fixedFormat(d);
    if (fixed) assert.equal(d.format.kind, fixed);
  }
  assert.equal(draftOf(PRESETS[0], options).source.folder.root, 'D:\\austausch');
  assert.equal(draftOf(PRESETS.find(p => p.id === 'device'), options).source.tcp.port, 9203);
  assert.notEqual(draftOf(PRESETS[0]).format.columns, draftOf(PRESETS[0]).format.columns, 'keine geteilten Listen');
});

test('Mailserver: Eintrag der Einstellungen hin und zurück', () => {
  for (const [text, host, port, security] of [['imap.example.com:993', 'imap.example.com', 993, 'tls'], ['10.0.0.5:143', '10.0.0.5', 143, 'startTls'], ['[fd00::5]:1993', 'fd00::5', 1993, 'none']]) {
    const mail = { host: '', port: 0, security: 'none' };
    setMailServer(mail, text);
    assert.deepEqual(mail, { host, port, security });
    assert.equal(mailServerText(mail), text);
  }
  assert.equal(mailServerText({ host: '', port: 993 }), '');
  const mail = PRESETS.find(p => p.id === 'mail');
  assert.equal(draftOf(mail, { ...options, mailServers: ['mail.firma.example:993'] }).source.mail.host, 'mail.firma.example');
  assert.equal(draftOf(mail, { ...options, mailServers: ['a:993', 'b:993'] }).source.mail.host, '', 'bei mehreren wählt der Mensch');
});

test('Wege', () => {
  const o = {};
  setPath(o, 'steps[1].values', { A: 1 });
  setPath(o, 'source.folder.path', 'x');
  assert.equal(getPath(o, 'source.folder.path'), 'x');
  assert.deepEqual(getPath(o, 'steps[1].values'), { A: 1 });
  assert.equal(getPath(o, 'steps[7].values.x'), undefined);
});

test('Klammern in festem Text sind keine Felder', () => {
  assert.equal(literal('a{b}').source, 'a{{b}}');
  assert.equal(plain(literal('a{b}')), 'a{b}');
  assert.equal(plain({ kind: 'text', source: '{Artikel}' }), null);
  assert.equal(plain({ kind: 'field', source: 'x' }), null);
});

test('gleiche und ähnliche Namen', () => {
  const fields = ['kopf.name', 'position.artikel', 'position.name', 'Artikel_Nr', 'Menge', '$file'];
  assert.equal(sameName('MENGE', fields), 'Menge');
  assert.equal(sameName('Artikel', fields), 'position.artikel');
  assert.equal(sameName('Name', fields), null, 'zweimal vorhanden');
  assert.equal(similarName('Artikel-Nr', fields), 'Artikel_Nr');
  assert.equal(similarName('Ort', ['Ortsteil']), null, 'zu kurz zum Raten');
  assert.deepEqual(suggestValues({ values: {}, matchNames: true }, [{ name: 'Artikel Nr' }, { name: 'Menge' }, { name: 'Farbe' }], fields), { 'Artikel Nr': { kind: 'field', source: 'Artikel_Nr' } });
  assert.deepEqual(suggestValues({ values: { 'ARTIKEL NR': literal('1') }, matchNames: true }, [{ name: 'Artikel Nr' }], fields), {});
});

test('Meldungen gehören zu einem Abschnitt', () => {
  assert.deepEqual(['source.folder.root', 'password', 'format.columns', 'steps', 'steps[0].values.X', 'reply.file.root', 'runAs', 'attempts'].map(sectionOf), ['source', 'source', 'format', 'print', 'print', 'reply', 'rules', 'rules']);
  assert.deepEqual(problemsOf({ 'source.http': [1], steps: [2] }, ['source']), { 'source.http': [1] });
});

test('Base64 großer Dateien', () => {
  const bytes = new Uint8Array(200_000).map((_, i) => i % 251);
  assert.deepEqual(new Uint8Array(Buffer.from(toBase64(bytes), 'base64')), bytes);
});

test('aus einer Markierung wird ein Feld', () => {
  const text = 'LF:Stahlkontor Weser;NET:  250 kg\n4711      Schraube  12\n';
  const at = (word) => [text.indexOf(word), text.indexOf(word) + word.length];
  const net = fieldFromText('text', text, ...at('250'), { split: 'whole' });
  assert.deepEqual([net.name, net.find, net.after, net.before], ['NET', 'between', 'NET:  ', ' kg']);
  const name = fieldFromText('text', text, ...at('Stahlkontor Weser'), { split: 'whole' });
  assert.deepEqual([name.name, name.after, name.before], ['LF', 'LF:', ';']);
  const number = fieldFromText('text', text, ...at('4711'), { split: 'whole' });
  assert.deepEqual([number.find, number.line, number.from, number.length], ['position', 2, 1, 4]);
  assert.deepEqual(fieldFromText('fixed', text, ...at('Schraube')), { name: '', from: 11, length: 8 });
  assert.equal(fieldFromText('text', text, 5, 5), null);
  assert.equal(fieldFromText('text', text, 5, text.length), null);
});

test('markierte Felder: Zeilen mit eigener Beschriftung gehören zusammen', () => {
  const text = 'ID:4711\nLF:Stahlkontor\nNET:  250,5 kg\n';
  const mark = (format, word) => addMarked(format, text, text.indexOf(word), text.indexOf(word) + word.length);
  const f = { kind: 'text', split: 'lines', fields: [{ name: 'F1', find: 'position', line: 1, from: 1, length: 0 }] };
  assert.ok(mark(f, '4711') && mark(f, 'Stahlkontor') && mark(f, '250,5'));
  assert.equal(f.split, 'whole');
  assert.deepEqual(f.fields.map(x => x.name), ['ID', 'LF', 'NET']);
  const many = 'Nr:1 A\nNr:2 B\n';
  const g = { kind: 'text', split: 'lines', fields: [] };
  assert.ok(addMarked(g, many, 3, 4));
  assert.equal(g.split, 'lines');
  assert.equal(addMarked(g, many, 3, 3), false);
});
