// SPDX-License-Identifier: MIT
// Der Weg zum ersten Etikett auf einem frischen Server: Liste der ersten Schritte, Drucker von Hand, Testetikett, Beispielvorlage, Ordner für eine
// Automatik im Assistenten, Konto ohne Rolle, Einstellungen finden.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { tmpdir } from 'node:os';
import { missing, openBrowser, setUp, startPrinter, startServer } from './support.mjs';

const CODE = 'ABCD-EFGH-JKLM';
const PASSWORD = 'orange-traktor-41';
const skip = await missing();
let server, browser, page, printer;

before(async () => {
  if (skip) return;
  [server, printer] = await Promise.all([startServer({ setupCode: CODE }), startPrinter()]);
  browser = await openBrowser(server.url);
  page = await browser.page();
  await setUp(page, { code: CODE, password: PASSWORD });
});
after(async () => { await browser?.close(); await server?.stop(); await printer?.stop(); });

const go = async (route, p = page) => { await p.evaluate(r => { location.hash = '#/' + r; }, route); await p.settled(); };
const dialog = () => page.getByRole('dialog');
const button = (name, scope = page) => scope.getByRole('button', { name, exact: true });
const step = (name) => page.locator('.start-steps li').filter({ hasText: name });
const until = async (what, check) => { for (let i = 0; !await check(); i++) { if (i > 100) throw new Error('Wartet vergeblich: ' + what); await page.waitForTimeout(100); } };

test('Erste Schritte stehen auf der Übersicht; ohne Vorlagen und Netze führt jede leere Seite weiter', { skip, timeout: 60_000 }, async () => {
  await go('uebersicht');
  assert.deepEqual(await page.locator('.start-name').allInnerTexts(), ['Drucker hinzufügen', 'Vorlage hochladen', 'Erstes Etikett drucken', 'Benutzer anlegen', 'Sicherung einrichten']);
  assert.match(await page.locator('[data-tile="server.info"]').innerText(), /noch keine/);
  await go('vorlagen');
  await button('Beispiel anlegen').waitFor();
  await page.getByRole('link', { name: /Plakette/ }).waitFor();
  await go('druck');
  await page.getByText('Keine druckbaren Vorlagen').waitFor();
  await button('Zur Ablage').click();
  await page.getByText('Vorlagen entstehen mit Plakette').waitFor();
  await button('Beispiel anlegen').waitFor();
  await go('drucker/hinzufuegen');
  assert.equal(await page.locator('[data-way=hand]').getAttribute('aria-pressed'), 'true');
});

test('Ein Netz lässt sich auf der Suchseite eintragen, gesucht wird dabei nicht', { skip, timeout: 60_000 }, async () => {
  const searches = [];
  page.on('request', r => { if (r.method() === 'POST' && r.url().endsWith('/printers/discover')) searches.push(r.url()); });
  await go('drucker/hinzufuegen?weg=suche');
  await button('Netz eintragen').click();
  await dialog().getByLabel('Netz', { exact: true }).fill('kein Netz');
  await button('Speichern', dialog()).click();
  await dialog().locator('[aria-invalid=true]').waitFor();
  await dialog().getByLabel('Netz', { exact: true }).fill('127.0.0.0/30');
  await button('Speichern', dialog()).click();
  await page.locator('#search-network option').filter({ hasText: '127.0.0.0/30' }).waitFor({ state: 'attached' });
  assert.deepEqual(searches, []);
  await go('drucker/hinzufuegen');
  assert.equal(await page.locator('[data-way=suche]').getAttribute('aria-pressed'), 'true');
});

test('Drucker eintragen und gleich ein Testetikett drucken', { skip, timeout: 90_000 }, async () => {
  await go('drucker/hinzufuegen?weg=hand');
  await page.locator('[name=address]').fill(printer.address);
  await button('Weiter').click();
  await page.locator('[name=name]').fill('Tor 1');
  await button('Drucker hinzufügen').click();
  await page.getByText('Ein Testetikett zeigt, ob er druckt.').waitFor();
  await page.locator('.notice').getByRole('button', { name: 'Testetikett drucken' }).click();
  await dialog().getByLabel('Höhe des Etiketts').fill('5');
  await button('Testetikett drucken', dialog()).click();
  await dialog().locator('[aria-invalid=true]').waitFor();
  assert.equal(printer.jobs.length, 0);
  await dialog().getByLabel('Höhe des Etiketts').fill('30');
  await button('Testetikett drucken', dialog()).click();
  await page.locator('.toast-text').filter({ hasText: 'Testetikett an Tor 1 geschickt' }).waitFor();
  await until('Testetikett', () => printer.jobs.some(j => j.text.includes('^XZ')));
  assert.match(printer.jobs[0].text, /\^PW400/);
  assert.equal(await page.getByText('Ein Testetikett zeigt, ob er druckt.').count(), 0);
  // auch über die Suche, unter einem Namen, der nirgends steht
  await page.keyboard.press('Control+k');
  await page.getByRole('combobox', { name: 'Alles durchsuchen' }).fill('Testdruck');
  await page.getByRole('option', { name: /Testetikett drucken/ }).click();
  await dialog().getByLabel('Breite des Etiketts').waitFor();
  await page.keyboard.press('Escape');
});

test('Die Beispielvorlage lässt sich mit einem Klick anlegen und drucken, die Liste hakt ab', { skip, timeout: 90_000 }, async () => {
  await go('uebersicht');
  assert.match(await step('Drucker hinzufügen').getAttribute('class'), /is-done/);
  await step('Vorlage hochladen').getByRole('button', { name: 'Beispiel anlegen' }).click();
  await page.getByRole('heading', { name: 'Beispieletikett' }).first().waitFor();
  assert.match(page.url(), /#\/druck\//);
  await page.settled();
  const before = printer.jobs.length;
  await page.locator('.page').getByRole('button', { name: /^Drucken|drucken$/ }).last().click();
  await until('Beispieletikett', () => printer.jobs.length > before && printer.jobs.at(-1).text.includes('^XZ'));
  assert.match(printer.jobs.at(-1).text, /10042/);
  await go('uebersicht');
  await until('Haken am Druck', async () => /is-done/.test(await step('Erstes Etikett drucken').getAttribute('class')));
  assert.match(await step('Benutzer anlegen').getAttribute('class') || '', /is-next/);
});

test('Assistent für Automatiken: den fehlenden Ordner gibt der Verwalter im Schritt selbst frei', { skip, timeout: 60_000 }, async () => {
  await go('automatisierung-neu');
  assert.match(await page.locator('[data-preset=csvFolder]').innerText(), /Den Ordner geben Sie im nächsten Schritt frei/);
  await page.locator('[data-preset=csvFolder]').click();
  await page.locator('[name=name]').fill('Aufträge von Linie 3');
  await button('Ordner freigeben').click();
  await dialog().getByLabel('Ordner', { exact: true }).fill(tmpdir());
  await button('Speichern', dialog()).click();
  await dialog().waitFor({ state: 'detached' });
  await until('Ordner gewählt', async () => (await page.locator('.page select option:checked').allInnerTexts()).includes(tmpdir()));
  assert.equal(await page.locator('[name=name]').inputValue(), 'Aufträge von Linie 3');
  await go('uebersicht').catch(() => {});
  await button('Verwerfen', dialog()).click();
  await page.settled();
});

test('Einstellungen: finden, zum Feld springen, schmal auswählen', { skip, timeout: 60_000 }, async () => {
  const find = async (word, option) => {
    await page.keyboard.press('Control+k');
    await page.getByRole('combobox', { name: 'Alles durchsuchen' }).fill(word);
    await page.getByRole('option', { name: option }).first().click();
    await page.settled();
  };
  await go('uebersicht');
  await find('Papierkorb leeren', /Papierkorb leeren nach/);
  assert.match(page.url(), /library\.general\?feld=trashDays/);
  await until('Fokus im Feld', () => page.evaluate(() => document.activeElement?.getAttribute('name') === 'trashDays'));
  await find('Druckersuche', /^Druckersuche/);
  assert.match(page.url(), /printers\.discovery$/);
  assert.deepEqual(await page.locator('.settings-group h2').allInnerTexts(), ['Server', 'Vorlagen und Daten', 'Drucken und Verlauf', 'Automatiken', 'Anmeldung', 'Programme und Geräte']);
  const phone = await browser.page({ width: 390, height: 800, path: '#/verwaltung/einstellungen/history.retention' });
  await browser.signIn(phone, 'chefin', PASSWORD);
  await phone.settled();
  assert.equal(await phone.locator('.settings-nav').isVisible(), false);
  await phone.getByRole('link', { name: 'Aufbewahrung für den Nachdruck' }).click();
  await phone.getByRole('heading', { name: 'Aufbewahrung für den Nachdruck' }).waitFor();
  await phone.locator('.settings-choice').selectOption('operations.mail');
  await phone.getByRole('heading', { name: 'E-Mail' }).waitFor();
  phone.assertClean([401]);
});

test('Ein Konto ohne Rolle: Hinweis beim Anlegen und auf der Übersicht des Kontos', { skip, timeout: 60_000 }, async () => {
  await go('benutzer');
  await button('Neuer Benutzer').click();
  const lonely = dialog().getByText('Ohne Rolle oder eine Gruppe mit Rolle');
  await lonely.waitFor();
  await dialog().getByText('Druckt freigegebene Vorlagen und sieht die eigenen Druckaufträge.').waitFor();
  await dialog().getByRole('checkbox', { name: /Bediener/ }).check();
  assert.equal(await lonely.isVisible(), false);
  await dialog().getByRole('checkbox', { name: /Bediener/ }).uncheck();
  assert.equal(await lonely.isVisible(), true);
  await dialog().locator('[name=userName]').fill('neuling');
  await dialog().locator('[name=password]').fill(PASSWORD);
  await dialog().getByRole('switch', { name: /Kennwort/ }).click();
  await button('Anlegen', dialog()).click();
  await dialog().waitFor({ state: 'detached' });
  const novice = await browser.page({ path: '#/uebersicht' });
  await browser.signIn(novice, 'neuling', PASSWORD);
  await novice.settled();
  await novice.getByText('Ihrem Konto fehlt noch eine Rolle').first().waitFor();
  assert.equal(await novice.locator('.start-steps').count(), 0);
  novice.assertClean([401]);
});

test('Ausblenden gilt für das Konto; nichts davon hat Fehler hinterlassen', { skip, timeout: 60_000 }, async () => {
  await go('uebersicht');
  await button('Ausblenden').click();
  await page.locator('.start-steps').waitFor({ state: 'detached' });
  await page.reload();
  await page.settled();
  assert.equal(await page.locator('.start-steps').count(), 0);
  page.assertClean([401, 403, 422]);
});
