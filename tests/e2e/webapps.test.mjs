// SPDX-License-Identifier: MIT
// Web-Anwendungen in der Demo: zusammenstellen und veröffentlichen, an der Bedienseite drucken, scannen, Datensätze, Arbeitsplatz mit Ausweis.
// Gedruckt wird auf die simulierten Drucker der Demo auf 127.0.0.1.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
/** Ausweis der Bedienerin in den Beispieldaten. */
const BADGE = 'LENA-2231';
let server, browser, admin, device, password;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  password = server.password();
  browser = await openBrowser(server.url);
  admin = await browser.page({ path: '#/anwendungen' });
  await browser.signIn(admin, 'admin', password);
  await admin.locator('.app').waitFor();
});
after(async () => { await browser?.close(); await server?.stop(); });

const go = async (page, route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const items = (page, path) => page.evaluate(async p => (await (await fetch('/api/v1' + p)).json()).items, path);
const named = async (page, path, name) => (await items(page, path)).find(x => x.name === name).id;
/** Tippt so schnell wie ein Barcodescanner und schließt mit der Eingabetaste ab. */
const scan = async (page, text) => { await page.keyboard.type(text); await page.keyboard.press('Enter'); };
const signedIn = async (user, options) => {
  const page = await browser.page(options);
  await browser.signIn(page, user, password);
  await page.locator('.app').waitFor();
  return page;
};
/** Letzter Auftrag aus einer Web-Anwendung, wie ihn der Verlauf zeigt. */
const newest = async () => (await items(admin, '/print/jobs?limit=20&sort=-createdAt')).find(x => x.job.origin?.kind === 'webapp' || x.origin?.kind === 'webapp');

test('Web-Anwendung anlegen, einrichten, Zugang geben, veröffentlichen und zurückziehen', { skip, timeout: 120_000 }, async () => {
  await go(admin, 'anwendungen');
  await admin.getByRole('button', { name: 'Neue Web-Anwendung' }).click();
  await admin.getByRole('dialog').getByLabel('Name').fill('Musterteile');
  await admin.getByRole('dialog').getByRole('button', { name: 'Anlegen' }).click();
  await admin.getByRole('heading', { name: 'Musterteile' }).waitFor();
  await admin.settled();

  await admin.getByRole('button', { name: 'Vorlage hinzufügen' }).click();
  await admin.getByRole('dialog').getByRole('searchbox').fill('Artikeletikett');
  await admin.getByRole('option', { name: /Artikeletikett\.plakette/ }).click();
  await admin.getByRole('dialog').getByRole('button', { name: /Hinzufügen|Übernehmen|Auswählen/ }).click();
  await admin.getByText('1 Vorlage gefunden').waitFor();
  await admin.getByRole('button', { name: 'Drucker hinzufügen' }).click();
  await admin.getByRole('dialog').getByRole('row', { name: /Wareneingang/ }).getByRole('checkbox').check();
  await admin.getByRole('dialog').getByRole('button', { name: /Hinzufügen|Übernehmen|Auswählen/ }).click();
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await admin.locator('.savebar').waitFor({ state: 'hidden' });

  await admin.getByRole('tab', { name: 'Eingabemaske' }).click();
  await admin.getByRole('button', { name: 'Feld „Einheit“ bearbeiten' }).click();
  await admin.getByRole('dialog').getByText('Nur Anzeige', { exact: true }).click();
  await admin.getByRole('dialog').getByLabel('Wert', { exact: true }).selectOption('Satz');
  await admin.getByRole('dialog').getByRole('button', { name: 'Übernehmen' }).click();
  // Was jemand ändert, während das Speichern noch läuft, geht nicht verloren, auch nicht durch das Live-Ereignis.
  let release, patches = 0;
  const held = new Promise(done => { release = done; });
  await admin.route('**/api/v1/webapps/*', async (route) => { if (route.request().method() === 'PATCH') { patches++; const answer = await route.fetch(); await held; await route.fulfill({ response: answer }); } else await route.fallback(); });
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await admin.getByRole('tab', { name: 'Vorlagen und Drucker' }).click();
  await admin.getByLabel('Beschreibung').fill('Für Muster');
  await admin.getByRole('tab', { name: 'Eingabemaske' }).click();
  await admin.getByRole('button', { name: 'Feld „Bezeichnung“ bearbeiten' }).click();
  await admin.getByRole('dialog').getByLabel('Hinweis unter dem Feld').fill('Steht auf dem Muster');
  await admin.getByRole('dialog').getByRole('button', { name: 'Übernehmen' }).click();
  release();
  await admin.locator('.savebar .is-busy').waitFor({ state: 'detached' });
  await admin.unroute('**/api/v1/webapps/*');
  assert.deepEqual(await admin.locator('.savebar .notice').allInnerTexts(), []);
  assert.equal(patches, 1);
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await admin.locator('.savebar').waitFor({ state: 'hidden' });
  await admin.reload();
  await admin.getByText('Steht auf dem Muster').waitFor();
  await admin.getByRole('tab', { name: 'Vorlagen und Drucker' }).click();
  assert.equal(await admin.getByLabel('Beschreibung').inputValue(), 'Für Muster');
  await admin.getByRole('tab', { name: 'Wer darf' }).click();
  await admin.getByRole('button', { name: 'Zugang geben' }).first().click();
  await admin.getByRole('dialog').getByRole('combobox').fill('Lena');
  await admin.getByRole('option', { name: /Lena Hoffmann/ }).click();
  await admin.getByRole('dialog').getByRole('button', { name: 'Hinzufügen' }).click();
  await admin.getByRole('dialog').waitFor({ state: 'detached' });
  await admin.locator('.app').getByText('Lena Hoffmann', { exact: true }).first().waitFor();

  const lena = await signedIn('lena', { path: '#/drucken' });
  await lena.getByRole('heading', { name: 'Meine Web-Anwendungen' }).waitFor();
  assert.equal(await lena.getByText('Musterteile').count(), 0);
  await admin.getByRole('button', { name: 'Veröffentlichen' }).click();
  await admin.getByText('Veröffentlicht', { exact: true }).first().waitFor();
  await lena.getByText('Musterteile').click();
  await lena.getByLabel('Einheit').waitFor();
  // Wer verwaltet, aber selbst nicht berechtigt ist, erfährt es vor dem Öffnen.
  await admin.getByRole('tab', { name: 'Vorlagen und Drucker' }).click();
  await admin.getByRole('button', { name: 'Öffnen' }).click();
  await admin.getByRole('dialog').getByText('Sie haben hier selbst keinen Zugang').waitFor();
  await admin.getByRole('dialog').getByRole('button', { name: 'Wer darf' }).click();
  await admin.getByRole('tab', { name: 'Wer darf', selected: true }).waitFor();
  assert.deepEqual(await lena.locator('.run-main .field-label > span:first-child').allTextContents().then(x => x.slice(0, 3)), ['Artikelnummer', 'Bezeichnung', 'Einheit']);
  assert.equal(await lena.getByLabel('Einheit').isEnabled() && await lena.getByLabel('Einheit').isEditable(), false);
  await lena.getByLabel('Bezeichnung').fill('Muster 7');
  await lena.getByRole('button', { name: /^Drucken/ }).click();
  await lena.locator('.run-result').getByText('1 Etikett auf Wareneingang').waitFor();

  await admin.getByRole('button', { name: 'Weitere Aktionen' }).click();
  await admin.getByRole('menuitem', { name: 'Zurückziehen' }).click();
  await admin.getByRole('dialog').getByRole('button', { name: 'Zurückziehen' }).click();
  await admin.getByText('Zurückgezogen', { exact: true }).first().waitFor();
  await lena.reload();
  await lena.getByText('Diese Web-Anwendung ist nicht verfügbar').waitFor();
  admin.assertClean();
  lena.assertClean([404, 409]);
});

test('Scanner: Artikel nachschlagen, Felder füllen, durch Scannen drucken, noch einmal drucken', { skip, timeout: 90_000 }, async () => {
  const lena = await signedIn('lena', { path: '#/drucken' });
  await lena.getByText('Artikeletiketten').click();
  const article = lena.getByRole('combobox', { name: 'Artikelnummer' });
  await article.waitFor();
  await lena.settled();
  await article.click();
  await article.fill('');
  await lena.getByRole('option').nth(3).waitFor();
  const wanted = await lena.getByRole('option').nth(3).locator('strong').textContent();
  const label = await lena.getByRole('option').nth(3).locator('.person-detail').textContent();
  await article.fill('');
  await scan(lena, wanted);
  for (let i = 0; i < 50 && await lena.getByLabel('Bezeichnung').inputValue() !== label; i++) await lena.waitForTimeout(100);
  assert.equal(await lena.getByLabel('Bezeichnung').inputValue(), label);

  await scan(lena, 'DRUCKEN');
  await lena.locator('.run-result').getByText('1 Etikett auf', { exact: false }).waitFor();
  assert.equal(await lena.locator('.run-result').count(), 1);
  await lena.getByRole('button', { name: 'Noch einmal' }).first().click();
  await lena.getByRole('dialog').getByRole('button', { name: 'Drucken' }).click();
  await lena.getByRole('dialog').waitFor({ state: 'detached' });

  // ein unbekannter Artikel wird nicht gedruckt
  await article.fill('GIBT-ES-NICHT');
  await lena.getByRole('button', { name: /^Drucken/ }).click();
  await lena.locator('.run [aria-invalid=true]').first().waitFor();
  lena.assertClean([422]);
});

test('Werte aus der Adresse stehen in der Maske, gesperrte bleiben gesperrt', { skip, timeout: 60_000 }, async () => {
  const lena = await signedIn('lena');
  const app = await lena.evaluate(async () => (await (await fetch('/api/v1/webapps/run')).json()).apps.find(x => x.name === 'Typenschilder Montage').id);
  await lena.evaluate(r => { location.hash = '#/drucken/' + r + '?typ=NF-220%20M&baujahr=1999'; }, app);
  await lena.locator('.run-main').waitFor();
  await lena.settled();
  assert.equal(await lena.getByLabel('Typ', { exact: true }).locator('option:checked').textContent(), 'NF-220 M');
  assert.equal(await lena.getByLabel('Baujahr').inputValue(), '2026');
  lena.assertClean();
});

test('Arbeitsplatz verbinden, falscher und richtiger Ausweis, Lieferungen scannen und drucken, abmelden', { skip, timeout: 120_000 }, async () => {
  await go(admin, 'arbeitsplaetze/' + await named(admin, '/webapps/stations', 'Warenausgang Tor 1'));
  await admin.getByRole('button', { name: 'Gerät verbinden' }).click();
  const code = (await admin.locator('.device-code').textContent()).trim();

  device = await browser.page({ width: 820, height: 1100, path: '#/arbeitsplatz' });
  await device.locator('[name=code]').fill('AAAA-0000');
  await device.keyboard.press('Enter');
  await device.getByText('Dieser Code ist falsch oder abgelaufen.', { exact: false }).waitFor();
  await device.locator('[name=code]').fill(code);
  await device.keyboard.press('Enter');
  await device.locator('.station-code').waitFor();
  await admin.getByRole('dialog').waitFor({ state: 'detached' });
  await admin.getByText('Gerät verbunden', { exact: true }).first().waitFor();

  await device.getByRole('button', { name: '4', exact: true }).click();
  await device.getByRole('button', { name: '2', exact: true }).click();
  assert.equal(await device.locator('.station-code').inputValue(), '42');
  await device.getByRole('button', { name: 'Alles löschen' }).click();
  await scan(device, 'FALSCH-99');
  await device.getByText('Nicht erkannt.', { exact: false }).waitFor();
  await scan(device, BADGE);
  await device.getByRole('heading', { name: 'Pakete von heute' }).waitFor();
  await device.settled();

  // nur die Drucker des Platzes, nichts von der Verwaltung
  assert.deepEqual(await device.locator('.run-printer strong').allTextContents(), ['Versand Tor 1', 'Versand Tor 2']);
  assert.deepEqual(await device.evaluate(async () => Promise.all(['/users', '/library/files', '/print/jobs', '/printers', '/history/jobs'].map(async p => (await fetch('/api/v1' + p)).status))), [403, 403, 403, 403, 403]);
  await go(device, 'benutzer');
  assert.equal(await device.getByRole('navigation').isVisible(), false);
  await device.locator('.run').waitFor();

  await device.locator('.run-record-check .check').nth(1).check();
  await scan(device, 'L-48214');
  await device.getByText('2 Einträge ausgewählt, 6 Etiketten').waitFor();
  await device.getByRole('button', { name: /^Drucken/ }).click();
  await device.locator('.run-result').getByText('6 Etiketten auf Versand Tor 1').waitFor();
  await device.getByText('Nichts ausgewählt', { exact: false }).waitFor();

  await device.getByRole('button', { name: 'Abmelden' }).click();
  await device.locator('.station-code').waitFor();
  const job = await newest();
  assert.equal((job.job ?? job).labels, 6);
  device.assertClean([401, 403, 404]);
  admin.assertClean();
});

test('Ohne Bedienung meldet der Arbeitsplatz ab; ein getrenntes Gerät ist wieder ein gewöhnlicher Browser', { skip, timeout: 120_000 }, async () => {
  const id = await named(admin, '/webapps/stations', 'Warenausgang Tor 1');
  await go(admin, 'arbeitsplaetze/' + id);
  await admin.getByLabel('Ohne Bedienung abmelden nach').fill('30');
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await admin.getByRole('button', { name: 'Speichern' }).waitFor({ state: 'hidden' }).catch(() => {});
  await device.locator('.station-code').focus();
  await scan(device, BADGE);
  await device.locator('.run').waitFor();
  await device.getByText('Sind Sie noch da?').waitFor({ timeout: 40_000 });
  await device.getByRole('button', { name: 'Weiterarbeiten' }).click();
  await device.getByText('Sind Sie noch da?').waitFor({ state: 'detached' });
  await device.locator('.station-code').waitFor({ timeout: 45_000 });

  await admin.getByRole('button', { name: 'Trennen' }).click();
  await admin.getByRole('dialog').getByRole('button', { name: 'Trennen' }).click();
  await admin.getByText('Noch kein Gerät').first().waitFor();
  await device.reload();
  await device.locator('[name=userName]').waitFor();
});
