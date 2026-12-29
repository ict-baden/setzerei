// SPDX-License-Identifier: MIT
// Variablen, Datenverbindungen und Ersetzungen in der Demo: anlegen, ändern, zählen, Austausch mit Plakette, Probe.
import { test, before, beforeEach, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  browser = await openBrowser(server.url);
  page = await browser.page({ path: '#/uebersicht' });
  page.on('dialog', d => d.accept());
  await browser.signIn(page, 'admin', server.password());
  await page.locator('.app').waitFor();
});
beforeEach(async () => {
  if (skip) return;
  await page.goto('about:blank');
  await page.goto(server.url + '/#/uebersicht');
  await page.settled();
});
after(async () => { await browser?.close(); await server?.stop(); });

const go = async (route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const dialog = () => page.locator('dialog[open]').last();
const button = (name) => page.getByRole('button', { name, exact: true });
const field = (name) => page.locator(`.page [name=${name}]`).first();
const heading = (name) => page.getByRole('heading', { name, exact: true, level: 1 }).waitFor();
const saved = () => page.locator('.savebar').first().waitFor({ state: 'hidden' });
const call = (method, path, body) => page.evaluate(async ([m, p, b]) => {
  const r = await fetch('/api/v1' + p, { method: m, headers: { 'X-Setzerei': '1', 'Content-Type': 'application/json' }, body: b ? JSON.stringify(b) : undefined });
  if (!r.ok) throw new Error(`${m} ${p}: ${r.status} ${await r.text()}`);
  return r.status === 204 ? null : r.json();
}, [method, path, body]);

test('Zähler: anlegen, Regeln, Wert setzen, Verlauf, Nummern anderer erscheinen von selbst', { skip, timeout: 120_000 }, async () => {
  await go('daten/variablen');
  await button('Neue Variable').click();
  await dialog().locator('[name=name]').fill('Karton');
  await dialog().locator('[name=value]').fill('41');
  await dialog().getByRole('button', { name: 'Anlegen' }).click();
  await heading('Karton');

  await field('prefix').fill('K-');
  await field('maximum').fill('45');
  await button('Speichern').click();
  await saved();
  await page.locator('.stat').filter({ hasText: 'K-41' }).waitFor();

  await button('Wert setzen').click();
  await dialog().locator('input').first().fill('43');
  await dialog().getByRole('button', { name: 'Wert setzen' }).click();
  await page.locator('.stat').filter({ hasText: 'K-43' }).waitFor();

  // Offene Eingaben bleiben, wenn anderswo gedruckt wird; der Stand läuft trotzdem mit.
  await field('description').fill('noch nicht gespeichert');
  const drawn = await call('POST', '/variables/draw', { variables: ['Karton'], count: 3 });
  assert.deepEqual(drawn.items[0].values, ['K-43', 'K-44', 'K-45']);
  await page.getByText('Aufgebraucht', { exact: true }).or(page.getByText('Die letzte Nummer ist vergeben', { exact: false })).first().waitFor();
  assert.equal(await field('description').inputValue(), 'noch nicht gespeichert');
  await button('Speichern').click();
  await saved();

  await page.getByRole('tab', { name: 'Verlauf der Werte' }).click();
  await page.getByText('3 Nummern gezogen').waitFor();
  await page.getByText('Von Hand gesetzt').waitFor();
  // Der Reiter bleibt in der Adresse, auch wenn die Liste ihren Zustand hineinschreibt.
  await page.getByRole('searchbox').last().fill('43');
  await page.waitForURL(/q=43/);
  assert.match(page.url(), /tab=history/);
  page.assertClean([401]);
});

test('Austausch mit Plakette: Vorschau, dann übernehmen', { skip, timeout: 60_000 }, async () => {
  const file = await page.evaluate(async () => (await fetch('/api/v1/variables/export')).text());
  assert.match(file, /Seriennummer/);
  const changed = file.replaceAll('Seriennummer', 'Seriennummer_Linie2');
  await go('daten/variablen');
  await button('Austausch mit Plakette').click();
  await page.getByRole('menuitem', { name: 'Aus Plakette importieren' }).click();
  await dialog().locator('input[type=file]').setInputFiles({ name: 'global-variables.json', mimeType: 'application/json', buffer: Buffer.from(changed) });
  await dialog().getByText('Wird angelegt').first().waitFor();
  await dialog().getByRole('button', { name: 'Importieren', exact: true }).click();
  await page.getByRole('cell', { name: /Seriennummer_Linie2/ }).first().waitFor();
  page.assertClean([401]);
});

test('Datenverbindung: Probe vor dem Speichern, Ziel je Umgebung, Kennwort bleibt verborgen', { skip, timeout: 120_000 }, async () => {
  await go('daten/verbindungen');
  await button('Neue Datenverbindung').click();
  await dialog().getByRole('radio', { name: /PostgreSQL/ }).check();
  await dialog().getByRole('button', { name: 'Weiter' }).click();
  await field('name').fill('Lager');
  await button('Speichern').click();
  await page.locator('.field-error:visible').first().waitFor();
  await field('server').fill('127.0.0.1');
  await field('port').fill('1');
  await field('database').fill('lager');
  await field('userName').fill('leser');
  await field('password').fill('geheim-geheim-1');
  // Auf Port 1 antwortet niemand: Die Probe sagt es, gespeichert wird nichts.
  await button('Prüfen').click();
  await page.locator('.outcome .notice-error').waitFor({ timeout: 40_000 });
  assert.equal((await call('GET', '/connections?q=Lager')).items.length, 0);
  await button('Speichern').click();
  await heading('Lager');
  assert.equal(await field('password').inputValue(), '');

  await button('Ziel für andere Umgebung').click();
  await page.getByRole('menuitem', { name: 'Test', exact: true }).click();
  const part = page.getByRole('region', { name: 'Test', exact: true });
  assert.equal(await part.locator('[name=server]').inputValue(), '127.0.0.1');
  await part.locator('[name=database]').fill('lager_test');
  await part.locator('[name=password]').fill('geheim-geheim-2');
  await button('Speichern').click();
  await saved();
  await part.getByText('gilt auf diesem Server').waitFor();
  const { items: [saved_] } = await call('GET', '/connections?q=Lager');
  assert.match(saved_.target, /lager_test/);
  assert.ok(!JSON.stringify(saved_).includes('geheim'), 'kein Kennwort in der Antwort');
  page.assertClean([401, 422]);
});

test('Ersetzungen: Zeilen aus einer Tabelle einfügen, ausprobieren', { skip, timeout: 60_000 }, async () => {
  await go('daten/ersetzungen');
  await button('Neue Ersetzungstabelle').click();
  await dialog().locator('[name=name]').fill('Länder');
  await dialog().getByRole('button', { name: 'Anlegen' }).click();
  await heading('Länder');
  const cell = page.locator('.entry-table input').first();
  await cell.waitFor();
  await cell.evaluate((input) => {
    const data = new DataTransfer();
    data.setData('text/plain', 'DE\tDeutschland\nAT\tÖsterreich\nCH\tSchweiz');
    input.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
  });
  assert.equal(await page.locator('.entry-table tbody tr').count(), 3);
  await button('Speichern').click();
  await saved();
  await field('value').fill('AT');
  await button('Ausprobieren').click();
  await page.getByText('Österreich', { exact: true }).waitFor();
  page.assertClean([401]);
});
