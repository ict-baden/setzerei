// SPDX-License-Identifier: MIT
// Ablage in der Demo: Ordner, Hochladen mit Konflikt, Auschecken, Fassungen, Vergleich, Ziehen, Tastatur, Papierkorb, Vorschau mit Werten, Ordnerrechte.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page, folders, files;

const get = (path, p = page) => p.evaluate(async (x) => (await fetch('/api/v1/' + x)).json(), path);
const refresh = async () => { folders = (await get('library/folders')).items; files = (await get('library/files?deep=true&limit=200')).items; };
const folder = (path) => folders.find(f => f.path === path).id;
const file = (path) => files.find(f => f.path === path);
const go = async (route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const open = async (path) => { await refresh(); await go('vorlagen?folder=' + (path ? folder(path) : 'root')); };
const dialog = () => page.getByRole('dialog');
const button = (name) => page.getByRole('button', { name, exact: true });
const row = (name) => page.locator('.list tbody tr', { hasText: name });
const node = (name) => page.getByRole('treeitem', { name, exact: true }).locator('.tree-text').first();
const said = (text) => page.locator('.toast-text', { hasText: text }).first();
const gone = (locator) => locator.first().waitFor({ state: 'detached' });

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  browser = await openBrowser(server.url);
  page = await browser.page({ path: '#/vorlagen' });
  await browser.signIn(page, 'admin', server.password());
  await page.locator('.app').waitFor();
  await refresh();
});
after(async () => { await browser?.close(); await server?.stop(); });

test('Ordner anlegen, hochladen, bei gleichem Namen entscheiden', { skip, timeout: 60_000 }, async () => {
  await open('Lager');
  await button('Neuer Ordner').click();
  await dialog().locator('[name=name]').fill('Halle 3');
  await dialog().locator('button[type=submit]').click();
  await page.getByRole('heading', { name: 'Halle 3' }).waitFor();
  const upload = async (list) => {
    await page.locator('[data-focus=upload]').click();
    await dialog().locator('input[type=file]').first().setInputFiles(list);
    await dialog().getByRole('button', { name: 'Hochladen', exact: true }).click();
  };
  const csv = (text) => ({ name: 'Regale.csv', mimeType: 'text/csv', buffer: Buffer.from(text) });
  await upload([csv('Regal;Fach\nA;1'), { name: 'Notiz.txt', mimeType: 'text/plain', buffer: Buffer.from('Test') }]);
  await dialog().getByText('2 Dateien liegen in der Ablage.').waitFor();
  await dialog().getByRole('button', { name: 'Schließen' }).last().click();
  // Die Liste lädt schon nach der ersten Datei neu, die zweite kommt mit der nächsten Meldung
  await row('Regale.csv').waitFor();
  await row('Notiz.txt').waitFor();
  assert.equal(await page.locator('.list tbody tr').count(), 2);

  await upload([csv('Regal;Fach\nA;2')]);
  await dialog().getByRole('button', { name: 'Neue Fassung' }).first().click();
  await dialog().getByText('Fassung 1.1').waitFor();
  await dialog().getByRole('button', { name: 'Schließen' }).last().click();
  await row('Regale.csv').getByText('1.1').waitFor();
});

test('Auschecken, einchecken, Fassungen, zurücksetzen, vergleichen', { skip, timeout: 90_000 }, async () => {
  await open('Versand');
  await row('Adressaufkleber').click();
  const detail = page.locator('.detail');
  await detail.getByRole('button', { name: 'Auschecken' }).click();
  await detail.getByText('Von Ihnen in Arbeit').waitFor();
  await row('Adressaufkleber').getByText('Von Ihnen in Arbeit').or(row('Adressaufkleber').getByText('vor')).first().waitFor();

  // Andere Vorlage als bearbeitete Fassung einchecken
  const other = file('Versand/Palettenetikett.plakette').id;
  const bytes = Buffer.from(await page.evaluate(async (id) => [...new Uint8Array(await (await fetch('/api/v1/library/files/' + id + '/content')).arrayBuffer())], other));
  await detail.getByRole('button', { name: 'Einchecken' }).click();
  await dialog().locator('input[type=file]').setInputFiles([{ name: 'bearbeitet.plakette', mimeType: 'application/octet-stream', buffer: bytes }]);
  await dialog().locator('textarea').fill('Größer für Paletten');
  await dialog().getByRole('button', { name: 'Einchecken', exact: true }).click();
  await detail.getByText('Fassung 1.1').waitFor();
  await detail.getByRole('tab', { name: 'Fassungen' }).click();
  await detail.getByText('Größer für Paletten').waitFor();
  assert.equal(await detail.locator('.revisions li').count(), 2);

  await detail.getByRole('button', { name: 'Die letzten beiden vergleichen' }).click();
  await page.getByRole('heading', { name: 'Vergleich', exact: true }).waitFor();
  await page.locator('.compare-both .pv-img').nth(1).waitFor();
  await button('Unterschied').click();
  await page.getByText(/neue Punkte/).waitFor();
  assert.ok(await page.locator('.compare .tbl-table tbody tr').count() > 0);

  await go('vorlagen/datei/' + file('Versand/Adressaufkleber.plakette').id + '?tab=revisions');
  await page.locator('.revisions li').nth(1).getByRole('button').click();
  await page.getByRole('menuitem', { name: 'Auf diese Fassung zurücksetzen' }).click();
  await dialog().locator('button[type=submit]').click();
  await page.locator('.revision-number', { hasText: '1.2' }).waitFor();
  await page.getByText('zurückgesetzt auf 1.0').waitFor();
});

test('Vorschau folgt den eingegebenen Werten und nennt falsche', { skip, timeout: 60_000 }, async () => {
  await go('vorlagen/datei/' + file('Lager/Lagerplatz.plakette').id);
  await page.locator('.pv-img[src^=blob]').waitFor();
  const before = await page.locator('.pv-img').getAttribute('src');
  const answer = page.waitForResponse(r => r.url().includes('/preview') && r.request().method() === 'POST');
  await page.getByLabel('Lagerplatz', { exact: true }).fill('C-11-09');
  assert.equal((await answer).status(), 200);
  await page.waitForTimeout(300);
  assert.notEqual(await page.locator('.pv-img').getAttribute('src'), before);
});

test('Ziehen auf einen Ordner verschiebt, rückgängig geht auch', { skip, timeout: 60_000 }, async () => {
  await open('Lager');
  await row('Lagerplatz').dragTo(node('Produktion'));
  await said('1 Eintrag verschoben').waitFor();
  await gone(row('Lagerplatz'));
  await button('Rückgängig').click();
  await row('Lagerplatz').waitFor();
});

test('Tastatur: ausschneiden und einfügen, umbenennen, löschen; der Papierkorb gibt es zurück', { skip, timeout: 90_000 }, async () => {
  await open('Kennzeichnung');
  await row('Regalpreis').click();
  await page.keyboard.press('Control+x');
  await said(/ausgeschnitten/).waitFor();
  await open('Lager');
  await row('Lagerplatz').click();
  await page.keyboard.press('Control+v');
  await row('Regalpreis').waitFor();
  await row('Regalpreis').click();
  await page.keyboard.press('F2');
  await dialog().locator('[name=name]').fill('Preisschild');
  await dialog().locator('button[type=submit]').click();
  await row('Preisschild').waitFor();
  await row('Preisschild').click();
  await page.keyboard.press('Delete');
  await dialog().getByRole('button', { name: 'Löschen', exact: true }).click();
  await gone(row('Preisschild'));

  await go('vorlagen/papierkorb');
  await row('Preisschild').getByRole('button').last().click();
  await page.getByRole('menuitem', { name: 'Zurückholen' }).click();
  await gone(row('Preisschild'));
  await open('Lager');
  await row('Preisschild').waitFor();
});

test('Kacheln, Mehrfachauswahl, Suche in Vorlagen, Zurück im Verlauf', { skip, timeout: 60_000 }, async () => {
  await open('Versand');
  await button('Als Kacheln zeigen').click();
  assert.ok(await page.locator('.list-tile').count() >= 3);
  await page.locator('.list-tile .check').first().check();
  await page.locator('.list-bulk-n', { hasText: '1 ausgewählt' }).waitFor();
  await page.keyboard.press('Escape');
  await button('Als Kacheln zeigen').click();
  await page.locator('.folder-card', { hasText: 'International' }).click();
  await page.getByRole('heading', { name: 'International' }).waitFor();
  await page.goBack();
  await page.getByRole('heading', { name: 'Versand', exact: true }).waitFor();
  await go('vorlagen?folder=root');
  await page.locator('.list input[type=search]').fill('Zolltarif');
  await page.getByText('Gesucht wird in der ganzen Ablage').waitFor();
  await page.getByLabel('Auch in den Vorlagen suchen').check();
  await row('Ausfuhretikett').waitFor();
});

test('Ordnerrechte: Ausnahme sperrt eine Rolle aus, Verweis zeigt dann nichts', { skip, timeout: 60_000 }, async () => {
  await open('Produktion');
  await page.locator('[data-focus=folder-more]').click();
  await page.getByRole('menuitem', { name: 'Rechte' }).click();
  const viewer = dialog().getByRole('row', { name: /Betrachter/ });
  await viewer.getByRole('checkbox').first().uncheck();
  await viewer.getByText('hier festgelegt').waitFor();
  await dialog().getByRole('button', { name: 'Speichern' }).click();
  await said('Gespeichert').waitFor();
  const guest = await browser.page({ path: '#/vorlagen/datei/' + file('Produktion/Typenschild.plakette').id });
  await browser.signIn(guest, 'viktor', server.password());
  await guest.locator('.app').waitFor();
  const visible = (await get('library/folders', guest)).items.map(f => f.path);
  assert.ok(visible.includes('Lager') && !visible.some(p => p.startsWith('Produktion')));
  await guest.getByText('Diesen Eintrag gibt es nicht').first().waitFor();
  assert.equal(await guest.locator('.pv-img').count(), 0);
  guest.assertClean([401, 404]);
});

test('keine Fehler im Browser', { skip }, async () => { page.assertClean([401, 409]); });
