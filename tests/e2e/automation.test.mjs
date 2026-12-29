// SPDX-License-Identifier: MIT
// Automatiken in der Demo: Assistent bis zum ersten Etikett, Eingang per HTTP, Ausführung ansehen und wiederholen, Aufbau ändern, Felder aus
// einer Markierung, Rechte.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page, password, inbound;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  password = server.password();
  browser = await openBrowser(server.url);
  page = await browser.page({ path: '#/uebersicht' });
  await browser.signIn(page, 'admin', password);
  await page.locator('.app').waitFor();
});
after(async () => { await browser?.close(); await server?.stop(); });

const get = (path) => page.evaluate(async (p) => (await fetch('/api/v1' + p)).json(), path);
const go = async (route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const button = (name, on = page) => on.getByRole('button', { name, exact: true });
const next = (title) => button('Weiter').click().then(() => page.locator('.wiz-title').filter({ hasText: title }).waitFor());
const sample = async (text) => {
  await button('Text einfügen').click();
  await page.getByRole('dialog').getByRole('textbox').fill(text);
  await button('Übernehmen', page.getByRole('dialog')).click();
};
const send = (body) => fetch(server.url + inbound.path, { method: 'POST', headers: { Authorization: 'Bearer ' + inbound.key, 'Content-Type': 'application/json' }, body: JSON.stringify(body) });

test('Assistent: ein Programm sendet Aufträge, vom Beispiel bis zum Schlüssel', { skip, timeout: 90_000 }, async () => {
  await go('automatisierung');
  await page.getByRole('row').filter({ hasText: 'Ordner Linie 3' }).getByText('Läuft', { exact: true }).waitFor();
  await page.getByRole('link', { name: 'Neue Automatik' }).or(button('Neue Automatik')).first().click();
  await page.locator('[data-preset=http]').click();
  await page.locator('[name=name]').fill('Lagerverwaltung');
  await next('Daten');
  await sample('{"auftrag":"A-1","positionen":[{"artikel":"FM-1","bezeichnung":"Schraube","menge":2},{"artikel":"FM-2","bezeichnung":"Mutter","menge":1}]}');
  await page.getByText('Das liest Setzerei: 2 Datensätze').waitFor();
  await next('Druck');
  await button('Vorlage wählen').click();
  await page.getByRole('dialog').getByPlaceholder('Suchen').fill('Artikeletikett');
  await page.getByRole('dialog').getByText(/^Artikeletikett(\.plakette)?$/).first().click();
  await button('OK', page.getByRole('dialog')).click();
  await page.getByText('Die Vorlage nennt keinen Drucker. Bitte einen wählen.').waitFor();
  await page.getByRole('combobox', { name: 'Drucker' }).selectOption({ label: 'Linie 3 Karton' });
  await page.getByRole('combobox', { name: 'Anzahl Etiketten je Datensatz' }).selectOption({ label: 'positionen.menge' });
  await page.getByText('2 Datensätze, 2 Druckaufträge, 3 Etiketten').waitFor();
  await page.locator('.pv-stage img, .pv img').first().waitFor();
  await next('Start');
  await page.getByRole('radio', { name: /Gleich drucken/ }).check();
  await button('Fertigstellen').click();
  const dialog = page.getByRole('dialog');
  await dialog.getByText('Schlüssel für „Lagerverwaltung“').waitFor();
  const text = await dialog.innerText();
  inbound = { key: /sta_[\w-]+/.exec(text)[0], path: /\/api\/v1\/inputs\/\w+/.exec(text)[0] };
  await button('Ich habe den Schlüssel gespeichert', dialog).click();
  await page.getByRole('heading', { name: 'Lagerverwaltung' }).waitFor();
  await page.getByText('Keine Ausführungen').waitFor();
  page.assertClean();
});

test('Eingang per HTTP: Antwort nach dem Druck, dieselbe Eingabe nur einmal, Fehler verständlich', { skip, timeout: 90_000 }, async () => {
  const order = { auftrag: 'A-7', positionen: [{ artikel: 'FM-7', bezeichnung: 'Scheibe', menge: 2 }] };
  const first = await send(order);
  assert.equal(first.status, 200, await first.clone().text());
  const done = await first.json();
  assert.equal(done.state, 'done', JSON.stringify(done));
  await page.locator('tbody').getByText('Gedruckt', { exact: true }).waitFor(); // ohne Neuladen
  assert.equal((await send(order)).status, 200);
  assert.equal((await get('/automation-runs?filter.state=done&filter.automation=' + inbound.path.split('/').pop())).items.length, 1, 'dieselbe Eingabe druckt nur einmal');
  const bad = await send({ auftrag: 'A-8', positionen: [{ artikel: '', bezeichnung: 'ohne Nummer', menge: 1 }] });
  assert.equal(bad.status, 422);
  await page.locator('tbody').getByText('Gescheitert', { exact: true }).click();
  await page.getByText('Datensatz 1: Die Werte passen nicht zur Vorlage.').waitFor();
  await page.getByText('„Artikel“ braucht eine Eingabe.').waitFor();
  await page.getByText('Nicht gedruckt', { exact: true }).waitFor();
  await page.getByText('ohne Nummer').first().waitFor();
  page.assertClean();
});

test('Gescheiterte Eingabe als Beispiel: Aufbau ändern, aktivieren, noch einmal verarbeiten', { skip, timeout: 90_000 }, async () => {
  const run = page.url();
  await page.getByText('Als Beispiel im Aufbau').click();
  await page.settled();
  await page.locator('#section-print').waitFor();
  await page.getByRole('combobox', { name: 'Artikelnummer' }).selectOption({ label: 'positionen.bezeichnung' });
  await page.getByText('1 Datensatz, 1 Druckauftrag, 1 Etikett').waitFor();
  await button('Speichern').click();
  await page.getByText('Der Aufbau ist geändert, aber noch nicht aktiv.').waitFor();
  await button('Aktivieren').click();
  const activate = page.getByRole('dialog');
  await activate.locator('button.btn-primary').click();
  await activate.waitFor({ state: 'detached' });
  await page.getByRole('tab', { name: 'Stände' }).click();
  await page.getByText('Stand 2').first().waitFor();
  await page.goto(run);
  await page.settled();
  await button('Noch einmal verarbeiten').first().click();
  const dialog = page.getByRole('dialog');
  if (await dialog.count()) await dialog.locator('button.btn-primary').click();
  const id = inbound.path.split('/').pop();
  for (let i = 0; i < 50 && (await get('/automation-runs?filter.state=done&filter.automation=' + id)).items.length < 2; i++) await page.waitForTimeout(200);
  assert.equal((await get('/automation-runs?filter.state=done&filter.automation=' + id)).items.length, 2);
  page.assertClean([422]); // Vorschau des Etiketts, solange das Beispiel noch scheitert
});

test('Schlüssel wechseln: beide gelten in der Übergangszeit, danach zeigt die Seite, wer noch den alten benutzt', { skip, timeout: 60_000 }, async () => {
  await go('automatisierung/' + inbound.path.split('/').pop() + '?tab=build');
  await button('Neuen Schlüssel erzeugen').click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('spinbutton').or(dialog.locator('input')).first().fill('48');
  await button('Neuen Schlüssel erzeugen', dialog).click();
  await dialog.getByText('Schlüssel für „Lagerverwaltung“').waitFor();
  const key = /sta_[\w-]+/.exec(await dialog.innerText())[0];
  await button('Ich habe den Schlüssel gespeichert', dialog).click();
  await page.getByText('Der vorherige Schlüssel').waitFor();
  for (const x of [inbound.key, key]) {
    const answer = await fetch(server.url + inbound.path, { method: 'POST', headers: { Authorization: 'Bearer ' + x, 'Content-Type': 'application/json' }, body: JSON.stringify({ auftrag: x.slice(-6), positionen: [] }) });
    assert.notEqual(answer.status, 401);
  }
  const fresh = await get('/automations/' + inbound.path.split('/').pop());
  assert.ok(fresh.keyUsedAt && fresh.oldKey.usedAt);
  page.assertClean([422]);
});

test('Postfach: nur freigegebene Mailserver zur Wahl', { skip, timeout: 60_000 }, async () => {
  await go('automatisierung-neu');
  await page.locator('[data-preset=mail]').click();
  const choice = page.getByRole('combobox', { name: 'Mailserver' });
  await choice.waitFor();
  assert.equal(await choice.evaluate(x => x.selectedOptions[0].textContent), 'imap.example.com:993');
  assert.equal(await choice.locator('option').count(), 2); // samt „Bitte wählen“
  await page.goto(server.url + '/#/automatisierung');
  await page.reload();
  await page.settled();
});

test('Gerät: Felder aus einer Markierung, am Handy', { skip, timeout: 90_000 }, async () => {
  const phone = await browser.page({ width: 360, height: 780, colorScheme: 'dark' });
  await browser.signIn(phone, 'admin', password);
  await phone.locator('.app').waitFor();
  await phone.evaluate(() => { location.hash = '#/automatisierung-neu'; });
  await phone.locator('[data-preset=device]').click();
  await button('Weiter', phone).click();
  await button('Text einfügen', phone).click();
  await phone.getByRole('dialog').getByRole('textbox').fill('ID:4711\nLF:Stahlkontor Weser\nNET:  250,5 kg\n');
  await button('Übernehmen', phone.getByRole('dialog')).click();
  for (const word of ['4711', 'Stahlkontor Weser', '250,5']) {
    await phone.locator('.sample-text').evaluate((x, w) => { const i = x.value.indexOf(w); x.focus(); x.setSelectionRange(i, i + w.length); }, word);
    await button('Feld daraus machen', phone).click();
    await phone.settled();
  }
  await phone.getByText('Das liest Setzerei: 1 Datensatz').waitFor();
  await phone.getByRole('cell', { name: '250,5' }).waitFor();
  await button('Auf eine Pause warten', phone).click();
  await button('Auf eine Pause warten', phone).waitFor({ state: 'detached' });
  assert.equal(await phone.evaluate(() => document.documentElement.scrollWidth - innerWidth), 0);
  phone.assertClean();
});

test('Ohne das Recht zum Verwalten gibt es weder Knopf noch Eingaben zu sehen', { skip, timeout: 60_000 }, async () => {
  const guest = await browser.page();
  await browser.signIn(guest, 'viktor', password);
  await guest.locator('.app').waitFor();
  await guest.evaluate(() => { location.hash = '#/automatisierung-neu'; });
  await guest.getByText('Kein Zugriff auf diese Seite').waitFor();
  assert.equal(await guest.evaluate(async () => (await fetch('/api/v1/automations', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' })).status), 403);
  guest.assertClean([403]);
});
