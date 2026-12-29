// SPDX-License-Identifier: MIT
// Verweis „In Plakette öffnen“ (ui/plakette.js): nennt nur Server und Datei und gilt nur für Server, die Plakette annimmt.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { plaketteLink } from '../../src/Setzerei/wwwroot/ui/plakette.js';

const id = '01a2a7d2cc007849859720610d0fb991';

test('Verweis nennt Server und Datei', () => {
  assert.equal(plaketteLink('https://druck.example', id), 'plakette:open?server=https%3A%2F%2Fdruck.example&file=' + id);
  assert.equal(plaketteLink('https://druck.example:8443/', id), 'plakette:open?server=https%3A%2F%2Fdruck.example%3A8443&file=' + id);
  assert.equal(plaketteLink('https://firma.example/etiketten/', id), 'plakette:open?server=https%3A%2F%2Ffirma.example%2Fetiketten&file=' + id);
  // So liest ihn das Programm wieder
  const query = new URL(plaketteLink('https://druck.example:8443', 'a&server=https://boese.example')).searchParams;
  assert.deepEqual([...query], [['server', 'https://druck.example:8443'], ['file', 'a&server=https://boese.example']]);
});

test('Unverschlüsselt nur auf dem eigenen Rechner', () => {
  for (const own of ['http://127.0.0.1:9320', 'http://localhost:9320', 'http://[::1]:9320']) assert.match(plaketteLink(own, id), /^plakette:open\?server=http%3A/);
  for (const other of ['http://druck.example', 'http://192.0.2.10:9320', 'http://127.0.0.1.example', 'http://localhost.example', 'ftp://localhost', 'druck.example', '', null]) assert.equal(plaketteLink(other, id), null, String(other));
});

test('Anmeldedaten in der Adresse wandern nicht in den Verweis', () => {
  assert.equal(plaketteLink('https://anna:geheim@druck.example/?x=1#y', id), plaketteLink('https://druck.example', id));
});
