// SPDX-License-Identifier: MIT
// Adressen des Netzlaufwerks (ui/drive.js): Jedes Betriebssystem schreibt sie anders.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { driveAddress, fileAddress, kdeAddress, systemOf } from '../../src/Setzerei/wwwroot/ui/drive.js';

const secure = { protocol: 'https:', host: 'druck.example', hostname: 'druck.example', port: '' };
const local = { protocol: 'http:', host: '127.0.0.1:9320', hostname: '127.0.0.1', port: '9320' };
const odd = { protocol: 'https:', host: 'druck.example:8443', hostname: 'druck.example', port: '8443' };

test('Adresse zum Verbinden', () => {
  assert.equal(driveAddress('windows', secure), 'https://druck.example/dav');
  assert.equal(driveAddress('mac', odd), 'https://druck.example:8443/dav');
  assert.equal(driveAddress('linux', secure), 'davs://druck.example/dav/');
  assert.equal(driveAddress('linux', local), 'dav://127.0.0.1:9320/dav/');
  assert.equal(kdeAddress(odd), 'webdavs://druck.example:8443/dav/');
  assert.equal(kdeAddress(local), 'webdav://127.0.0.1:9320/dav/');
});

test('Adresse einer Datei', () => {
  const path = 'Versand/Große Pakete/Etikett #1.plakette';
  assert.equal(fileAddress('windows', path, secure), '\\\\druck.example@SSL\\DavWWWRoot\\dav\\Versand\\Große Pakete\\Etikett #1.plakette');
  assert.equal(fileAddress('windows', 'a.csv', odd), '\\\\druck.example@SSL@8443\\DavWWWRoot\\dav\\a.csv');
  assert.equal(fileAddress('windows', 'a.csv', local), '\\\\127.0.0.1@9320\\DavWWWRoot\\dav\\a.csv');
  assert.equal(fileAddress('mac', path, secure), '/Volumes/dav/' + path);
  assert.equal(fileAddress('linux', path, secure), 'davs://druck.example/dav/Versand/Gro%C3%9Fe%20Pakete/Etikett%20%231.plakette');
});

test('Betriebssystem am Browser erkennen', () => {
  assert.equal(systemOf('Mozilla/5.0 (Windows NT 10.0; Win64; x64)'), 'windows');
  assert.equal(systemOf('Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7)'), 'mac');
  assert.equal(systemOf('Mozilla/5.0 (X11; Linux x86_64)'), 'linux');
  assert.equal(systemOf('Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X)'), 'windows');
  assert.equal(systemOf('Mozilla/5.0 (Linux; Android 15)'), 'windows');
});
