// SPDX-License-Identifier: MIT
// Drucken in der Demo: Formular mit Prüfung und Vorschau, Ergebnis, Auftrag, unklarer Ausgang, Nachdruck, Warteschlangen, Rechte.
// Gedruckt wird auf die simulierten Drucker der Demo auf 127.0.0.1.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page, password;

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

const go = async (route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const dialog = () => page.getByRole('dialog');
const button = (name) => page.getByRole('button', { name, exact: true });
const items = (path) => page.evaluate(async p => (await (await fetch('/api/v1' + p)).json()).items, path);
const template = async (name) => (await items('/print/templates')).find(x => x.name === name).id;
const jobIn = async (state) => (await items('/print/jobs?limit=100')).find(x => x.job.state === state).job.id;
/** Etiketten eines Auftrags aus der Adresse der offenen Seite. */
const open = () => page.evaluate(async () => (await (await fetch('/api/v1/print/jobs/' + location.hash.split('/')[2])).json()));

test('Vorlage suchen, Eingaben prüfen, Vorschau, drucken, Auftrag öffnen', { skip, timeout: 60_000 }, async () => {
  await go('druck');
  await page.getByRole('row', { name: /Versandetikett/ }).click();
  await page.getByRole('heading', { name: 'Versandetikett' }).waitFor();
  await page.locator('.aside-sticky img').waitFor();

  await page.getByLabel('Firma oder Name').fill('');
  await page.getByLabel('Sendungsnummer').fill('12a');
  await button('Drucken').last().click();
  await page.getByText('Bitte ausfüllen', { exact: true }).waitFor();
  await page.getByText('Bitte die Pflichtfelder ausfüllen.').waitFor();
  assert.equal(await page.locator('.print-result').count(), 0);

  await page.getByLabel('Firma oder Name').fill('Blumen Nordlicht');
  await page.getByLabel('Sendungsnummer').fill('340212345678900017');
  await page.locator('[name=printer]').selectOption({ label: 'Versand Tor 1' });
  await page.locator('[name=quantity]').fill('3');
  await page.getByText('Geprüft: Das ergibt 3 Etiketten.').waitFor();
  await page.getByText('Etikett 1 von 3').waitFor();
  await button('Nächstes Etikett').click();
  await page.getByText('Etikett 2 von 3').waitFor();
  await button('Drucken').last().click();
  await page.locator('.print-result').getByText('3 Etiketten auf Versand Tor 1').waitFor();
  await page.locator('.print-result').getByText(/^(Gesendet|Gedruckt)$/).waitFor();
  await page.locator('.print-result').getByRole('link', { name: 'Auftrag anzeigen' }).click();
  await page.getByText('Blumen Nordlicht').waitFor();
  await page.settled();
  assert.equal((await open()).item.job.labels, 3);
  page.assertClean([422]);
});

test('Gemeinsame Zähler laufen nach dem Druck weiter, Eingaben gehen nicht ohne Nachfrage verloren', { skip, timeout: 60_000 }, async () => {
  const other = await browser.page();
  await browser.signIn(other, 'greta', password);
  await other.locator('.app').waitFor();
  const at = '#/druck/' + await template('Typenschild');
  await other.evaluate(r => { location.hash = r; }, at);
  await other.settled();
  const shared = async () => Number(/= (\d+)/.exec(await other.getByText(/^Gemeinsame Werte/).textContent())[1]);
  const start = await shared();
  await other.locator('[name=printer]').selectOption({ label: 'Linie 1 Typenschild' });
  await other.locator('[name=quantity]').fill('2');
  await other.getByLabel('Baujahr').fill('2024');
  await other.getByRole('button', { name: 'Drucken', exact: true }).last().click();
  await other.locator('.print-result').waitFor();
  for (let i = 0; i < 50 && await shared() === start; i++) await other.waitForTimeout(100);
  assert.equal(await shared(), start + 2);

  await other.getByLabel('Baujahr').fill('2025');
  const [file] = await Promise.all([other.waitForEvent('download'), other.getByRole('button', { name: 'Als PDF speichern' }).click()]);
  assert.equal(file.suggestedFilename(), 'Typenschild.pdf');
  assert.equal(await shared(), start + 2);
  await other.getByLabel('Baujahr').fill('2027');
  await other.evaluate(() => { location.hash = '#/auftraege'; });
  await other.getByText('Ungespeicherte Änderungen').waitFor();
  await other.getByRole('button', { name: 'Verwerfen' }).click();
  await other.getByRole('heading', { name: 'Offene Aufträge' }).waitFor();
  other.assertClean();
});

test('Nachdruck einzelner Etiketten mit Grund', { skip, timeout: 60_000 }, async () => {
  await button('Nachdrucken').click();
  await dialog().getByText('Nur einzelne').click();
  await dialog().getByLabel('Etiketten', { exact: true }).fill('4');
  await dialog().getByLabel('Grund').fill('Etikett beschädigt');
  await dialog().getByRole('button', { name: 'Nachdrucken' }).click();
  await dialog().getByText(/1 bis 3|1 und 3/).last().waitFor();
  await dialog().getByLabel('Etiketten', { exact: true }).fill('2-3');
  await dialog().getByRole('button', { name: 'Nachdrucken' }).click();
  await page.getByText('Nachdruck von 2 Etiketten geht an Versand Tor 1.').first().waitFor();
  await button('Auftrag anzeigen').click();
  await page.getByText('Etikett beschädigt').first().waitFor();
  await page.settled();
  const job = await open();
  assert.equal(job.item.job.labels, 2);
  assert.ok(job.item.job.reprintOf);
});

test('Unklaren Ausgang eintragen', { skip, timeout: 60_000 }, async () => {
  await go('auftraege/' + await jobIn('unclear'));
  await page.getByText('Wurde dieser Auftrag gedruckt?').waitFor();
  await button('Wurde gedruckt').click();
  await page.getByText('Ergebnis eingetragen von').waitFor();
  assert.equal((await open()).item.job.state, 'printed');
});

test('Vorschau eines Auftrags mit mehreren Datensätzen zählt jedes Etikett einmal', { skip, timeout: 60_000 }, async () => {
  // welcher Auftrag mehrere Datensätze hat, hängt vom Wochentag ab, an dem die Beispieldaten entstehen
  const many = (await items('/print/jobs?limit=100')).filter(x => x.job.name.startsWith('Typenschild') && x.job.labels > 1);
  let found;
  for (const { job } of many) {
    const detail = await page.evaluate(async id => (await fetch('/api/v1/print/jobs/' + id)).json(), job.id);
    if (detail.values?.recordCount > 1) { found = detail; break; }
  }
  assert.ok(found, 'kein Auftrag mit mehreren Datensätzen');
  await go('auftraege/' + found.item.job.id);
  const { quantity } = found;
  await page.getByText(`Etikett 1 von ${quantity}`, { exact: true }).waitFor();
});

test('Auftrag anhalten, freigeben, verschieben und abbrechen', { skip, timeout: 60_000 }, async () => {
  await go('auftraege/' + await jobIn('waiting'));
  await button('Anhalten').click();
  await button('Fortsetzen').waitFor();
  await button('Drucker wechseln').click();
  // hinter dem Namen steht, was vom Normalen abweicht, hier das eingelegte Material
  await dialog().getByRole('combobox').selectOption({ label: await dialog().locator('option', { hasText: 'Versand Tor 2' }).textContent() });
  await dialog().getByRole('button', { name: 'Drucker wechseln' }).click();
  await page.getByRole('link', { name: 'Versand Tor 2' }).waitFor();
  await button('Auftrag abbrechen').click();
  await dialog().getByRole('button', { name: 'Auftrag abbrechen' }).click();
  await page.locator('.page-head').getByText('Abgebrochen').waitFor();
});

test('Warteschlange: live, anhalten und fortsetzen, Reihenfolge, leeren', { skip, timeout: 90_000 }, async () => {
  await go('warteschlangen');
  await page.getByRole('row', { name: /Prüfplatz/ }).click();
  await page.getByRole('heading', { name: 'Prüfplatz' }).waitFor();
  await page.getByRole('row', { name: /Prüfplakette/ }).waitFor();
  await button('Alle Aufträge abbrechen').click();
  await dialog().getByRole('button', { name: 'Alle Aufträge abbrechen' }).click();
  await page.getByText('Hier wartet nichts').waitFor();
  const route = page.url();

  // In einem zweiten Fenster zwei Aufträge anlegen: Sie erscheinen von selbst
  const other = await browser.page();
  await browser.signIn(other, 'admin', password);
  await other.locator('.app').waitFor();
  await other.goto(server.url + '/#/druck/' + await template('Lagerplatz'));
  await other.settled();
  await other.locator('.print-form').getByText('Weitere Angaben').click();
  await other.locator('[name=printer]').selectOption({ label: await other.locator('[name=printer] option', { hasText: 'Prüfplatz' }).textContent() });
  for (const name of ['Regal eins', 'Regal zwei']) {
    await other.getByLabel('Name des Auftrags').fill(name);
    await other.getByRole('button', { name: 'Drucken', exact: true }).last().click();
    await page.getByRole('row', { name: new RegExp(name) }).waitFor();
  }
  assert.equal(page.url(), route);
  const names = () => page.locator('tbody tr').evaluateAll(rows => rows.map(r => /Regal (eins|zwei)/.exec(r.textContent)?.[0]));
  assert.deepEqual(await names(), ['Regal eins', 'Regal zwei']);
  await page.getByRole('row', { name: /Regal zwei/ }).getByRole('button').last().click();
  await page.getByRole('menuitem', { name: 'Ganz nach vorn' }).click();
  for (let i = 0; i < 50 && (await names())[0] !== 'Regal zwei'; i++) await page.waitForTimeout(100);
  assert.deepEqual(await names(), ['Regal zwei', 'Regal eins']);

  await button('Alle Aufträge abbrechen').click();
  await dialog().getByRole('button', { name: 'Alle Aufträge abbrechen' }).click();
  await page.getByText('Hier wartet nichts').waitFor();
  await button('Warteschlange fortsetzen').click();
  await button('Warteschlange anhalten').waitFor();
  other.assertClean([422]);
});

test('Wer nur ansehen darf, hat keine Knöpfe', { skip, timeout: 60_000 }, async () => {
  const viewer = await browser.page();
  await browser.signIn(viewer, 'viktor', password);
  await viewer.locator('.app').waitFor();
  await viewer.goto(server.url + '/#/auftraege');
  await viewer.settled();
  assert.equal(await viewer.getByText('Etiketten drucken').count(), 0);
  assert.equal(await viewer.getByRole('button', { name: /Nachdrucken|abbrechen/ }).count(), 0);
  assert.equal(await viewer.evaluate(async () => (await fetch('/api/v1/print/templates')).status), 403);
});

for (const [locale, width] of [['de-DE', 1360], ['en-US', 360], ['es-ES', 360], ['fr-FR', 1360], ['zh-CN', 360]]) {
  test(`Druckseiten ohne Fehler, fehlende Texte oder Überlauf (${locale}, ${width} px)`, { skip, timeout: 120_000 }, async () => {
    const view = await browser.page({ locale, width });
    await browser.signIn(view, 'admin', password);
    await view.locator('.app').waitFor();
    const [templates, jobs, queues] = [await items('/print/templates'), await items('/print/jobs?limit=100'), await items('/print/queues')];
    const states = [...new Map(jobs.map(x => [x.job.state, x.job.id])).values()];
    const routes = ['uebersicht', 'druck', ...templates.map(x => 'druck/' + x.id), 'auftraege', ...states.map(x => 'auftraege/' + x), 'warteschlangen', ...queues.map(x => 'warteschlangen/' + x.printer.id), 'verwaltung/verlauf'];
    for (const route of routes) {
      await view.evaluate(r => { location.hash = '#/' + r; }, route);
      await view.settled();
      const seen = await view.evaluate(() => ({ missing: document.body.innerText.match(/⟦[^⟧]*⟧/g), overflow: document.documentElement.scrollWidth - innerWidth }));
      assert.deepEqual(seen, { missing: null, overflow: 0 }, route);
    }
    view.assertClean();
  });
}
