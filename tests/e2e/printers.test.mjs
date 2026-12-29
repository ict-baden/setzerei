// SPDX-License-Identifier: MIT
// Drucker in der Demo: Übersicht, Filter, Kacheln, Anhalten, Umleiten, Hinzufügen auf drei Wegen, Einstellungen, Gruppen, Druckprofile.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page, password, ids;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  password = server.password();
  browser = await openBrowser(server.url);
  page = await browser.page({ path: '#/uebersicht' });
  await browser.signIn(page, 'admin', password);
  await page.locator('.app').waitFor();
  // Jeder Drucker soll einmal abgefragt sein; nur einer der Demo antwortet nie auf die Statusabfrage.
  for (let i = 0; i < 100 && (await summary()).unknown > 1; i++) await page.waitForTimeout(200);
  ids = Object.fromEntries((await get('/printers')).items.map(p => [p.name, p.id]));
});
after(async () => { await browser?.close(); await server?.stop(); });

const get = (path) => page.evaluate(async (p) => (await fetch('/api/v1' + p)).json(), path);
const summary = () => get('/printers/summary');
const go = async (route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const dialog = () => page.getByRole('dialog');
const button = (name) => page.getByRole('button', { name, exact: true });
const row = (name) => page.getByRole('row').filter({ has: page.getByRole('link', { name, exact: true }) });

test('Übersicht zeigt Zahlen und gestörte Drucker, die Liste stellt Störungen nach oben', { skip, timeout: 60_000 }, async () => {
  await go('uebersicht');
  await page.getByText('Drucker, die Hilfe brauchen').waitFor();
  await page.getByRole('link', { name: 'Versand Tor 3' }).first().waitFor();
  await go('drucker');
  const first = await page.locator('.list tbody tr').first().innerText();
  assert.match(first, /Am Gerät angehalten|Etiketten fehlen|Druckkopf offen/);
  assert.match(await row('Versand Tor 3').innerText(), /Druckkopf offen/);
  assert.match(await row('Hochregal').innerText(), /Umgeleitet zu Wareneingang/);
  assert.match(await row('Mobile Kommissionierung').innerText(), /Stillgelegt/);
});

test('Filter über Zustand und Gruppe, Kacheln bleiben eingestellt', { skip, timeout: 60_000 }, async () => {
  await go('drucker');
  await page.locator('.pill').filter({ hasText: 'Produktion' }).click();
  await page.settled();
  assert.equal(await page.locator('.list tbody tr').count(), 5);
  await page.locator('.pill').filter({ hasText: 'Störung' }).first().click();
  await page.settled();
  assert.equal(await page.locator('.list tbody tr').count(), 1);
  assert.match(page.url(), /health=error/);
  const saved = page.waitForResponse(r => r.request().method() === 'PATCH' && r.url().endsWith('/me'));
  await button('Als Kacheln zeigen').click();
  await page.locator('.printer-tile').first().waitFor();
  await saved; // die Ansicht gehört zum Konto und steht auf dem Server
  assert.equal(await page.locator('.printer-tile').count(), 1);
  await page.reload();
  await page.settled();
  assert.equal(await page.locator('.printer-tile').count(), 1);
  assert.equal(await page.locator('.pill[aria-pressed=true]').count(), 2);
  await button('Als Kacheln zeigen').click();
  await page.locator('.printer-tile').waitFor({ state: 'detached' });
  await go('drucker');
});

test('Anhalten mit Grund und Fortsetzen, Umleiten und Beenden', { skip, timeout: 60_000 }, async () => {
  await go('drucker/' + ids['Versand Tor 1']);
  await button('Anhalten').click();
  await dialog().locator('[name=reason]').fill('Rolle wird gewechselt');
  await dialog().getByRole('button', { name: 'Anhalten', exact: true }).click();
  await page.getByText('Grund: Rolle wird gewechselt').waitFor();
  assert.equal((await get('/printers/' + ids['Versand Tor 1'])).held, true);
  await page.locator('.page-head, .page').getByRole('button', { name: 'Fortsetzen', exact: true }).first().click();
  await button('Anhalten').waitFor();

  await button('Weitere Aktionen').click();
  await page.getByRole('menuitem', { name: 'Umleiten …' }).click();
  // Zur Wahl steht nur, was dieselbe Sprache und Auflösung hat.
  assert.equal(await dialog().getByRole('option', { name: /Prüfplatz/ }).count(), 0);
  await dialog().locator('[name=targetId]').selectOption({ label: await dialog().getByRole('option', { name: /Versand Tor 2/ }).textContent() });
  await dialog().getByRole('button', { name: 'Umleiten', exact: true }).click();
  await page.getByRole('link', { name: 'Umgeleitet zu Versand Tor 2' }).waitFor();
  await button('Umleitung beenden').click();
  await page.getByRole('link', { name: 'Umgeleitet zu Versand Tor 2' }).waitFor({ state: 'detached' });
});

test('Von Hand hinzufügen mit Probe der Verbindung, ändern und löschen', { skip, timeout: 60_000 }, async () => {
  const address = (await get('/printers/' + ids['Wareneingang'])).address;
  await go('drucker/hinzufuegen?weg=hand');
  await page.locator('[name=address]').fill(address);
  await button('Verbindung prüfen').click();
  await page.locator('.test-result').getByText(/Erreichbar, Antwort nach/).waitFor();
  await button('Weiter').click();
  await page.locator('[name=name]').fill('Zweitdrucker');
  await button('Drucker hinzufügen').click();
  // Die Adresse gehört schon einem anderen: Der Assistent geht zu dem Schritt zurück und sagt, wem.
  await page.getByText(/Diese Adresse benutzt schon „Wareneingang“/).first().waitFor();
  await page.locator('[name=address]').fill('127.0.0.1:9');
  await button('Weiter').click();
  await button('Drucker hinzufügen').click();
  await page.getByRole('heading', { name: 'Zweitdrucker' }).waitFor();

  await page.getByRole('tab', { name: 'Einstellungen' }).click();
  await page.locator('[name=location]').fill('Büro');
  await page.getByRole('radio', { name: /Eigene Werte/ }).check();
  await page.locator('[name="settings.darkness"]').fill('17');
  await button('Speichern').click();
  await page.getByText('Gespeichert', { exact: true }).first().waitFor();
  const id = page.url().match(/drucker\/([^?]+)/)[1];
  const saved = await get('/printers/' + id);
  assert.deepEqual([saved.location, saved.settingsSource, saved.settings.darkness, saved.connection, saved.dpi], ['Büro', 'own', 17, 'network', 203]);

  // Das Live-Ereignis kommt vor der Antwort: Die Seite darf den gelöschten Drucker nicht noch einmal laden
  const again = [];
  const watch = r => { if (r.method() === 'GET' && r.url().endsWith('/printers/' + id)) again.push(r.url()); };
  await page.route('**/printers/' + id, async route => {
    if (route.request().method() !== 'DELETE') { await route.continue(); return; }
    page.on('request', watch);
    const response = await route.fetch();
    await page.waitForTimeout(700);
    await route.fulfill({ response });
  });
  await button('Weitere Aktionen').click();
  await page.getByRole('menuitem', { name: 'Löschen' }).click();
  await dialog().getByRole('button', { name: 'Löschen', exact: true }).click();
  await page.getByRole('heading', { name: 'Drucker', exact: true }).waitFor();
  assert.equal((await get('/printers?q=Zweitdrucker')).total, 0);
  page.off('request', watch);
  await page.unroute('**/printers/' + id);
  assert.deepEqual(again, []);
});

test('Suche im freigegebenen Netz übernimmt angekreuzte Geräte', { skip, timeout: 90_000 }, async () => {
  await go('drucker/hinzufuegen');
  await button('Suchen').last().click();
  await page.getByText('3 Drucker gefunden, 3 davon neu').waitFor({ timeout: 60_000 });
  const line = page.locator('.tbl-table tbody tr').first();
  await line.locator('input.input').fill('Büro');
  await line.getByRole('checkbox').check();
  await page.locator('[name=groupId]').selectOption({ label: 'Lager' });
  await button('1 Drucker hinzufügen').click();
  await page.getByRole('heading', { name: 'Drucker', exact: true }).waitFor();
  assert.equal((await get('/printers?q=B%C3%BCro')).items[0].group.name, 'Lager');
});

test('Tabelle einlesen: Vorschau mit Fehlern an der Zelle, Export passt wieder hinein', { skip, timeout: 60_000 }, async () => {
  await go('drucker/hinzufuegen?weg=tabelle');
  const csv = 'Name;Gruppe;Adresse;Druckersprache;Auflösung;Farbe\nLinie 9;Produktion;127.0.0.1:21;zpl;203;rot\nLinie 10;Gibt es nicht;127.0.0.1:22;zpl;300;\nLinie 9;;127.0.0.1:23;zpl;203;\n';
  await page.locator('input[type=file]').setInputFiles({ name: 'drucker.csv', mimeType: 'text/csv', buffer: Buffer.from(csv) });
  await page.getByText('Unbekannte Spalten bleiben unbeachtet: Farbe').waitFor();
  assert.equal(await page.locator('.import-table td.is-bad').count(), 2);
  await button('1 Zeile übernehmen').click();
  await page.getByRole('heading', { name: 'Drucker', exact: true }).waitFor();
  assert.equal((await get('/printers?q=Linie%209')).items[0].group.name, 'Produktion');

  await page.settled();
  const [download] = await Promise.all([page.waitForEvent('download'), (async () => {
    await button('Exportieren').click();
    const csvItem = page.getByRole('menuitem', { name: /CSV/ });
    if (await csvItem.waitFor({ timeout: 2000 }).then(() => true, () => false)) await csvItem.click();
  })()]);
  const text = readFileSync(await download.path(), 'utf8');
  assert.match(text, /Versand Tor 1;Versand;Netzwerk \(TCP\);127\.0\.0\.1:/);
  await go('drucker/hinzufuegen?weg=tabelle');
  await page.locator('input[type=file]').setInputFiles({ name: 'export.csv', mimeType: 'text/csv', buffer: Buffer.from(text) });
  await page.locator('.import-table').waitFor();
  await page.locator('.switch-row').filter({ hasText: 'Vorhandene Drucker ändern' }).getByRole('switch').check();
  await page.getByText('Wird geändert').nth(1).waitFor();
  assert.equal(await page.locator('.import-table td.is-bad').count(), 0);
  await go('drucker');
  await dialog().getByRole('button', { name: 'Verwerfen' }).click();
  await page.getByRole('heading', { name: 'Drucker', exact: true }).waitFor();
});

test('Mehrere Drucker auf einmal ändern', { skip, timeout: 60_000 }, async () => {
  await go('drucker');
  for (const name of ['Versand Tor 1', 'Versand Tor 2']) await row(name).getByRole('checkbox').check();
  await button('Ändern …').click();
  await dialog().locator('[name=action]').selectOption({ label: 'Schlagwörter hinzufügen' });
  await dialog().locator('.field:not([hidden]) input[type=text], .field:not([hidden]) .chips-input input').last().fill('Inventur');
  await page.keyboard.press('Enter');
  await dialog().getByRole('button', { name: 'Übernehmen' }).click();
  await dialog().waitFor({ state: 'detached' });
  assert.deepEqual((await get('/printers?filter.tag=Inventur')).items.map(p => p.name), ['Versand Tor 1', 'Versand Tor 2']);
});

test('Gruppen anlegen und löschen, Druckprofil anlegen und ändern', { skip, timeout: 60_000 }, async () => {
  await go('drucker/gruppen');
  await button('Neue Druckergruppe').click();
  await dialog().locator('[name=name]').fill('Außenlager');
  await dialog().getByRole('button', { name: 'Anlegen' }).click();
  await page.getByText('Noch kein Drucker in dieser Gruppe.').waitFor();
  await button('Druckergruppe löschen').click();
  await dialog().getByRole('button', { name: 'Löschen', exact: true }).click();
  await page.getByRole('treeitem', { name: /Außenlager/ }).waitFor({ state: 'detached' });

  await go('drucker/profile');
  await button('Neues Druckprofil').click();
  await dialog().locator('[name=name]').fill('Fragile Etiketten');
  await dialog().getByRole('button', { name: 'Anlegen' }).click();
  await page.getByRole('heading', { name: 'Fragile Etiketten' }).waitFor();
  await page.locator('[name="settings.speedIps"]').fill('2');
  await button('Speichern').click();
  await page.getByText('Gespeichert', { exact: true }).first().waitFor();
  const id = page.url().match(/profile\/([^?]+)/)[1];
  assert.equal((await get('/printer-profiles/' + id)).settings.speedIps, 2);
});

test('Wer nur zusieht, bekommt keine Knöpfe zum Ändern', { skip, timeout: 60_000 }, async () => {
  const viewer = await browser.page();
  await browser.signIn(viewer, 'viktor', password);
  await viewer.locator('.app').waitFor();
  await viewer.evaluate(() => { location.hash = '#/drucker'; });
  await viewer.settled();
  assert.equal(await viewer.getByRole('button', { name: 'Drucker hinzufügen' }).count(), 0);
  await viewer.evaluate(id => { location.hash = '#/drucker/' + id; }, ids['Versand Tor 1']);
  await viewer.settled();
  assert.equal(await viewer.getByRole('tab', { name: 'Einstellungen' }).count(), 0);
  assert.equal(await viewer.getByRole('button', { name: 'Anhalten', exact: true }).count(), 0);
  viewer.assertClean([401]);
});

test('Keine Fehler im Browser', { skip }, () => page.assertClean([401, 409, 422]));
