// SPDX-License-Identifier: MIT
// Programme am Arbeitsplatz in der Demo: Gerät verbinden, über das Netzlaufwerk speichern, Abgelehntes, Einchecken mit Kommentar, Beobachten,
// gezielte Suche, Bericht. Das Laufwerk spricht der Test selbst; verbunden wird auf diesem Rechner nichts.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import http from 'node:http';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, greta, admin, key, saved;

const go = async (route, p) => { await p.evaluate(r => { location.hash = '#/' + r; }, route); await p.settled(); };
const dialog = (p) => p.getByRole('dialog');
const said = (p, text) => p.locator('.toast-text', { hasText: text }).first();
const row = (p, name) => p.locator('.list tbody tr', { hasText: name });
const card = (p, title) => p.locator('.card', { hasText: title }).first();

/** Dieselbe Anfrage mit dem eingebauten fetch, wie Skripte auf Node.js sie stellen. */
const fetched = (method, path, body) => fetch(server.url + '/dav/' + path.split('/').map(encodeURIComponent).join('/'), { method, body, headers: { Authorization: 'Basic ' + Buffer.from('greta:' + key).toString('base64') } });

/** Eine Anfrage an das Netzlaufwerk, wie sie ein Programm stellt. */
const drive = (method, path, body, headers = {}) => new Promise((done, failed) => {
  const request = http.request(server.url + '/dav/' + path.split('/').map(encodeURIComponent).join('/'),
    { method, headers: { Authorization: 'Basic ' + Buffer.from('greta:' + key).toString('base64'), ...(body ? { 'Content-Length': Buffer.byteLength(body) } : {}), ...headers } }, answer => {
      const parts = [];
      answer.on('data', x => parts.push(x));
      answer.on('end', () => done({ status: answer.statusCode, text: Buffer.concat(parts).toString() }));
    });
  request.on('error', failed);
  request.end(body);
});

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  browser = await openBrowser(server.url);
  greta = await browser.page();
  await browser.signIn(greta, 'greta', server.password());
  await greta.locator('.app').waitFor();
  admin = await browser.page();
  await browser.signIn(admin, 'admin', server.password());
  await admin.locator('.app').waitFor();
});
after(async () => { await browser?.close(); await server?.stop(); });

test('Gerät verbinden, speichern und die neue Fassung sehen', { skip, timeout: 90_000 }, async () => {
  await go('verbinden', greta);
  await greta.locator('[name=name]').fill('Werkbank');
  await greta.getByRole('button', { name: 'Zugang anlegen' }).click();
  await greta.getByText('Zugang für „Werkbank“ ist angelegt').waitFor();
  assert.equal(await greta.locator('[data-secret=device-user]').innerText(), 'greta');
  key = await greta.locator('[data-secret=device]').innerText();
  assert.match(key, /^[^\s]{20,}$/);
  await greta.getByRole('row', { name: /Werkbank/ }).getByText('noch nie').waitFor();
  await greta.getByRole('button', { name: 'Weiteren Zugang anlegen' }).click();
  assert.equal(await greta.evaluate(() => document.activeElement?.getAttribute('name')), 'name'); // gleich weiterschreiben
  for (const [tab, address] of [['Windows', server.url + '/dav'], ['macOS', server.url + '/dav'], ['Linux', server.url.replace('http:', 'dav:') + '/dav/']]) {
    await greta.getByRole('tab', { name: tab }).click();
    assert.equal(await greta.locator('[data-secret=drive-address]').innerText(), address);
  }

  const before = await drive('GET', 'Lager/Lagerplatz.plakette');
  assert.equal(before.status, 200);
  saved = before.text;
  await go('vorlagen?folder=root&q=Lagerplatz', admin);
  const number = (await row(admin, 'Lagerplatz.plakette').innerText()).match(/\d+\.\d+/)[0];
  assert.equal((await fetched('GET', 'Lager/Lagerplatz.plakette')).status, 200);
  assert.equal((await fetched('PUT', 'Lager/Lagerplatz.plakette', saved + '\n')).status, 204);
  await row(admin, 'Lagerplatz.plakette').getByText(number.split('.')[0] + '.' + (Number(number.split('.')[1]) + 1)).waitFor(); // ohne Neuladen
});

test('Abgelehntes steht mit Grund auf der Seite', { skip, timeout: 60_000 }, async () => {
  await go('verbinden', greta);
  assert.equal((await drive('PUT', 'Lager/Kaputt.plakette', 'keine Vorlage')).status, 422);
  const refused = card(greta, 'Vom Server abgelehnt');
  await refused.getByText('Lager/Kaputt.plakette').waitFor();
  await refused.getByText('SET-2013').first().waitFor();
  await refused.locator('.refusal', { hasText: 'Lager/Kaputt.plakette' }).getByText('kein gültiges JSON').waitFor();
  await refused.getByRole('button', { name: 'Erledigt' }).click();
  await refused.waitFor({ state: 'detached' });
});

test('Mit Kommentarpflicht wartet das Gespeicherte auf das Einchecken', { skip, timeout: 90_000 }, async () => {
  await go('verwaltung/einstellungen/library.general', admin);
  const change = (value) => admin.evaluate(async (v) => {
    const now = await (await fetch('/api/v1/settings/library.general')).json();
    return (await fetch('/api/v1/settings/library.general', { method: 'PUT', headers: { 'Content-Type': 'application/json', 'X-Setzerei': '1' }, body: JSON.stringify({ version: now.version, value: { ...now.value, commentRequired: v } }) })).status;
  }, value);
  assert.equal(await change(true), 200);
  try {
    assert.equal((await drive('PUT', 'Lager/Lagerplatz.plakette', saved + '\n\n')).status, 204);
    await go('uebersicht', greta);
    await go('verbinden', greta);
    const waiting = card(greta, 'Wartet auf Ihr Einchecken');
    await waiting.getByText('Lager/Lagerplatz.plakette').waitFor();
    await waiting.getByRole('button', { name: 'Einchecken' }).click();
    await dialog(greta).locator('[name=comment]').fill('Fachnummer größer');
    await dialog(greta).getByRole('button', { name: 'Einchecken', exact: true }).click();
    await waiting.waitFor({ state: 'detached' });
  } finally { await change(false); }
  await go('vorlagen?folder=root&q=Lagerplatz', admin);
  await row(admin, 'Lagerplatz.plakette').click();
  await admin.getByRole('tab', { name: 'Fassungen' }).click();
  await admin.getByText('Fachnummer größer').first().waitFor();
});

test('„In Plakette öffnen“ übergibt Server und Datei, sonst hilft ein Hinweis weiter', { skip, timeout: 90_000 }, async () => {
  // Der Verweis geht an das Betriebssystem; der Test fängt ihn ab, damit auf diesem Rechner nichts startet
  await admin.evaluate(() => {
    globalThis.links = [];
    document.addEventListener('click', (e) => {
      const a = e.target instanceof Element && e.target.closest('a[href^="plakette:"]');
      if (!a) return;
      e.preventDefault();
      globalThis.links.push(a.getAttribute('href'));
      if (globalThis.answers) dispatchEvent(new Event('blur')); // so merkt die Seite, dass ein Programm nach vorn kommt
    }, true);
  });
  const links = () => admin.evaluate(() => globalThis.links);
  await go('vorlagen?folder=root&q=Lagerplatz', admin);
  await row(admin, 'Lagerplatz.plakette').click();
  const id = await admin.evaluate(async () => (await (await fetch('/api/v1/library/files/find?path=Lager/Lagerplatz.plakette')).json()).id);
  const link = 'plakette:open?server=' + encodeURIComponent(server.url) + '&file=' + id;
  await go('vorlagen/datei/' + id, admin);
  const open = admin.getByRole('button', { name: 'In Plakette öffnen' });

  await admin.evaluate(() => { globalThis.answers = true; });
  await open.click();
  await admin.waitForTimeout(3000);
  assert.deepEqual(await links(), [link]);
  assert.equal(await dialog(admin).count(), 0); // das Programm ist da, also stört nichts

  await admin.evaluate(() => { globalThis.answers = false; });
  await open.click();
  await dialog(admin).getByText('Hat sich Plakette nicht geöffnet?').waitFor();
  await dialog(admin).getByRole('button', { name: 'Noch einmal versuchen' }).click();
  await dialog(admin).getByText('Hat sich Plakette nicht geöffnet?').waitFor();
  assert.deepEqual(await links(), [link, link, link]);
  await dialog(admin).getByRole('button', { name: 'Über das Netzlaufwerk öffnen' }).click();
  await dialog(admin).getByText('Adresse am Laufwerk').waitFor();
  await dialog(admin).getByRole('button', { name: 'Schließen' }).last().click();
});

test('Zu einem unverschlüsselten Server führt kein Verweis', { skip, timeout: 60_000 }, async () => {
  const address = (value) => admin.evaluate(async (v) => {
    const now = await (await fetch('/api/v1/settings/operations.general')).json();
    return [(await fetch('/api/v1/settings/operations.general', { method: 'PUT', headers: { 'Content-Type': 'application/json', 'X-Setzerei': '1' }, body: JSON.stringify({ version: now.version, value: { publicUrl: v } }) })).status, now.value.publicUrl];
  }, value);
  const [status, before] = await address('http://druck.example/');
  assert.equal(status, 200);
  try {
    await admin.evaluate(() => { globalThis.links = []; });
    await admin.getByRole('button', { name: 'In Plakette öffnen' }).click();
    await dialog(admin).getByText('nur verschlüsselt').waitFor();
    assert.equal(await dialog(admin).getByRole('button', { name: 'Noch einmal versuchen' }).count(), 0);
    await dialog(admin).getByRole('button', { name: 'Schließen' }).last().click();
    assert.deepEqual(await admin.evaluate(() => globalThis.links), []);
    await go('uebersicht', greta);
    await go('verbinden', greta);
    assert.equal(await greta.locator('[data-secret=server-address]').innerText(), 'http://druck.example');
  } finally { await address(before); }
});

test('Adresse einer Vorlage, Beobachten und Neuigkeiten', { skip, timeout: 90_000 }, async () => {
  await go('vorlagen?folder=root&q=Lagerplatz', admin);
  await row(admin, 'Lagerplatz.plakette').click({ button: 'right' });
  await admin.getByRole('menuitem', { name: 'Über das Netzlaufwerk öffnen' }).click();
  await dialog(admin).getByRole('tab', { name: 'macOS' }).click();
  await dialog(admin).getByText('/Volumes/dav/Lager/Lagerplatz.plakette').waitFor();
  await dialog(admin).getByRole('button', { name: 'Schließen' }).last().click();

  await row(admin, 'Lagerplatz.plakette').click({ button: 'right' });
  await admin.getByRole('menuitem', { name: 'Beobachten' }).click();
  await dialog(admin).getByRole('button', { name: 'Beobachten', exact: true }).click();
  await said(admin, 'Lagerplatz.plakette wird beobachtet').waitFor();
  await go('beobachtet', admin);
  const seen = admin.getByRole('button', { name: 'Als gelesen markieren' });
  if (await seen.isEnabled()) await seen.click();
  assert.equal((await drive('MOVE', 'Lager/Lagerplatz.plakette', null, { Destination: server.url + '/dav/Lager/Regalplatz.plakette' })).status, 201);
  await admin.locator('.feed', { hasText: 'Regalplatz.plakette' }).first().waitFor();
  await admin.getByText('Neuigkeit').first().waitFor();
});

test('Gezielt suchen und einen Bericht herunterladen', { skip, timeout: 60_000 }, async () => {
  await go('vorlagen?folder=root', admin);
  await admin.getByRole('searchbox', { name: 'Dateien suchen' }).fill('text:Artikel width:>=10');
  await admin.getByText('Gezielt geht es z. B. mit').waitFor();
  await row(admin, 'Artikeletikett.plakette').waitFor();
  await row(admin, 'Regalplatz.plakette').waitFor({ state: 'detached' });
  await row(admin, 'Artikeletikett.plakette').click({ button: 'right' });
  await admin.getByRole('menuitem', { name: 'Bericht erstellen' }).click();
  await dialog(admin).getByText('JSON mit allen Einzelheiten').click();
  const arriving = admin.waitForEvent('download');
  await dialog(admin).getByRole('button', { name: 'Bericht erstellen' }).click();
  const report = JSON.parse(await readFile(await (await arriving).path(), 'utf8'));
  assert.match(report.templates[0].name, /^Artikeletikett/);
  assert.ok(report.templates[0].labels[0].texts.length > 0);
});

test('Ein Verwalter entzieht dem Gerät den Zugang', { skip, timeout: 60_000 }, async () => {
  await go('benutzer/geraete', admin);
  await row(admin, 'Werkbank').getByRole('checkbox').check();
  await admin.getByRole('button', { name: 'Zugang entziehen' }).first().click();
  await dialog(admin).getByRole('button', { name: 'Zugang entziehen' }).click();
  await row(admin, 'Werkbank').waitFor({ state: 'detached' });
  assert.equal((await drive('GET', 'Lager/Regalplatz.plakette')).status, 401);
});

test('Keine Fehler im Browser', { skip }, () => { greta.assertClean([401]); admin.assertClean([401]); });
