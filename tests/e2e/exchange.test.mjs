// SPDX-License-Identifier: MIT
// Zwei frisch eingerichtete Server im Browser: Zugang anlegen, Quelle hinzufügen, Vorschau und Übernehmen, neue Fassung, Schutz und Herkunft,
// Archiv der Ablage von einem zum anderen und ein Bestand vom Arbeitsplatz mit fehlendem Bild.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { missing, openBrowser, setUp, startServer, template } from './support.mjs';

const CODE = 'ABCD-EFGH-JKLM';
const PASSWORD = 'orange-tractor-41';
const PIXEL = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==', 'base64');
const skip = await missing();
let source, target, browserA, browserB, a, b, key;

const go = async (page, route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const dialog = (page) => page.getByRole('dialog');
const button = (page, name) => page.getByRole('button', { name, exact: true });
const upload = async (page, ...files) => {
  await go(page, 'vorlagen');
  await page.locator('[data-focus=upload]').click();
  await dialog(page).locator('input[type=file]').first().setInputFiles(files);
  await dialog(page).getByRole('button', { name: 'Hochladen', exact: true }).click();
  await dialog(page).getByText(/in der Ablage\./).waitFor();
  await dialog(page).getByRole('button', { name: 'Schließen' }).last().click();
};
/** Beginnt eine Übernahme mit diesen Dateien und wartet auf das Ergebnis der Prüfung. */
const stock = async (page, name, ...files) => {
  await go(page, 'vorlagen/uebernahmen');
  await button(page, 'Übernahme beginnen').first().click();
  await dialog(page).locator('[name=name]').fill(name);
  await dialog(page).getByRole('button', { name: 'Weiter' }).click();
  await page.getByRole('heading', { name }).waitFor();
  await page.locator('.page input[type=file]:not([webkitdirectory])').setInputFiles(files);
  await button(page, 'Prüfen').click();
  await page.locator('.status-text', { hasText: 'Geprüft, wartet auf Sie' }).waitFor();
};

before(async () => {
  if (skip) return;
  [source, target] = [await startServer({ setupCode: CODE }), await startServer({ setupCode: CODE })];
  [browserA, browserB] = [await openBrowser(source.url), await openBrowser(target.url)];
  [a, b] = [await browserA.page(), await browserB.page()];
  await setUp(a, { code: CODE, password: PASSWORD, name: 'Technik' });
  await setUp(b, { code: CODE, password: PASSWORD, name: 'Werk Ost' });
});
after(async () => { await browserA?.close(); await browserB?.close(); await source?.stop(); await target?.stop(); });

test('Umgebung benennen: Farbe und Name stehen auf jeder Seite', { skip, timeout: 60_000 }, async () => {
  await go(a, 'verwaltung/einstellungen/operations.general');
  await a.locator('[name=environmentKind]').selectOption({ label: 'Test' });
  await a.locator('[name=environmentName]').fill('Probebetrieb');
  await button(a, 'Speichern').click();
  await a.locator('.top').getByText('Probebetrieb').waitFor();
  assert.match(await a.title(), /Probebetrieb/);
});

test('Zugang anlegen: Der Schlüssel steht genau einmal da', { skip, timeout: 60_000 }, async () => {
  await upload(a, template('Kiste', ['Erste Fassung']));
  await go(a, 'verwaltung/abgleich');
  await button(a, 'Zugang anlegen').click();
  await dialog(a).locator('[name=name]').fill('Werk Ost');
  await dialog(a).getByRole('button', { name: 'Schlüssel erzeugen' }).click();
  key = await dialog(a).locator('[data-secret=key]').innerText();
  assert.match(key, /^sts_/);
  await dialog(a).locator('.btn-primary').click();
  await a.getByRole('heading', { name: 'Werk Ost' }).waitFor();
  assert.doesNotMatch(await a.locator('.page').innerText(), new RegExp(key));
});

test('Quelle hinzufügen, Vorschau ansehen, übernehmen', { skip, timeout: 90_000 }, async () => {
  await go(b, 'verwaltung/abgleich/quelle-neu');
  await b.locator('[name=url]').fill(source.url);
  await b.locator('[name=key]').fill('sts_falsch');
  await button(b, 'Weiter').click();
  await b.locator('.field-error:visible').first().waitFor();
  b.assertClean([401, 422]); // der falsche Schlüssel
  await b.locator('[name=key]').fill(key);
  await button(b, 'Weiter').click();
  await b.locator('.remote-card').getByText('Technik').waitFor();
  await b.locator('.remote-card').getByText('Probebetrieb').waitFor();
  await button(b, 'Weiter').click();
  await button(b, 'Anlegen und Vorschau zeigen').click();
  await b.getByRole('heading', { name: 'Vorschau: Technik' }).waitFor();
  await b.getByRole('row', { name: /Kiste\.plakette/ }).getByText('Neu', { exact: true }).waitFor();
  await button(b, 'Übernehmen').click();
  await b.getByRole('heading', { name: 'Abgleich mit Technik' }).waitFor();
  await b.getByText('Erledigt', { exact: true }).first().waitFor();
  await b.getByRole('row', { name: /Kiste\.plakette/ }).getByText('Übernommen').waitFor();
});

test('Die Datei ist hier geschützt und nennt ihre Herkunft', { skip, timeout: 60_000 }, async () => {
  await go(b, 'vorlagen');
  await b.getByRole('row', { name: /Kiste/ }).getByText('Kiste.plakette').click();
  await b.getByText(/kommt von „Technik“ und ist hier geschützt/).waitFor();
  assert.equal(await button(b, 'Auschecken').count(), 0);
  await b.getByRole('tab', { name: 'Herkunft' }).click();
  await b.locator('.page').getByText('Clara Chefin').first().waitFor(); // wer es dort veröffentlicht hat
});

test('Neue Fassung an der Quelle: kommt beim nächsten Abgleich', { skip, timeout: 60_000 }, async () => {
  await a.evaluate(async () => {
    const file = (await (await fetch('/api/v1/library/files?q=Kiste')).json()).items[0];
    const old = await (await fetch(`/api/v1/library/files/${file.id}/content`)).text();
    const r = await fetch(`/api/v1/library/files?name=${encodeURIComponent(file.name)}&conflict=revision&comment=Neu`, { method: 'POST', headers: { 'X-Setzerei': '1', 'Content-Type': 'application/octet-stream' }, body: old.replace('Erste Fassung', 'Zweite Fassung') });
    if (!r.ok) throw new Error(r.status + ' ' + await r.text());
  });
  await go(b, 'verwaltung/abgleich');
  await b.getByRole('row', { name: /Technik/ }).getByRole('button').click();
  await b.getByRole('heading', { name: 'Vorschau: Technik' }).waitFor();
  await b.getByRole('row', { name: /Kiste\.plakette/ }).getByText('1.0 → 1.1').waitFor();
  await button(b, 'Übernehmen').click();
  await b.getByRole('row', { name: /Kiste\.plakette/ }).getByText('Übernommen').waitFor();
});

test('Zugang widerrufen: Die Quelle weist ab, und das Ziel sagt es', { skip, timeout: 60_000 }, async () => {
  await go(a, 'verwaltung/abgleich');
  await a.getByRole('link', { name: 'Werk Ost' }).click();
  await button(a, 'Zugang widerrufen').click();
  await dialog(a).getByRole('button', { name: 'Zugang widerrufen' }).click();
  await a.getByRole('heading', { name: 'Abgleich', exact: true }).waitFor();
  await go(b, 'verwaltung/abgleich');
  await b.getByRole('row', { name: /Technik/ }).getByRole('button').click();
  await b.locator('.page').getByText(/Die Quelle nimmt den Schlüssel nicht an/).first().waitFor();
});

test('Archiv der Ablage: exportieren und auf dem anderen Server übernehmen', { skip, timeout: 90_000 }, async () => {
  await upload(a, template('Palette', ['Aus dem Archiv']));
  await go(a, 'vorlagen');
  await a.locator('.page-actions').getByRole('button').last().click();
  await a.getByRole('menuitem', { name: 'Als Archiv exportieren' }).click();
  const [file] = await Promise.all([a.waitForEvent('download'), dialog(a).getByRole('button', { name: 'Herunterladen' }).click()]);
  assert.match(file.suggestedFilename(), /\.zip$/);
  await stock(b, 'Archiv von Technik', { name: 'ablage.zip', mimeType: 'application/zip', buffer: readFileSync(await file.path()) });
  await button(b, 'Übernehmen').click();
  await b.getByText(/^Übernommen/).first().waitFor();
  await go(b, 'vorlagen');
  await b.getByRole('row', { name: /Palette/ }).getByText('Palette.plakette').click();
  await b.getByRole('tab', { name: 'Herkunft' }).click();
  await b.getByText('Laut Archiv, nicht geprüft').first().waitFor(); // was ein Archiv über sich sagt, kann jeder geschrieben haben
});

test('Bestand vom Arbeitsplatz: fehlendes Bild dazulegen, dann ist alles in Ordnung', { skip, timeout: 90_000 }, async () => {
  const label = template('Paket', ['Paket']);
  const content = JSON.parse(label.buffer.toString());
  content.labels[0].pages[0].items.push({ type: 'image', id: 'image-1', name: 'Logo', x: 2, y: 20, width: 10, height: 10, path: 'D:\\Etiketten\\Bilder\\firma.png' });
  await stock(b, 'Rechner im Versand', { ...label, buffer: Buffer.from(JSON.stringify(content)) });
  await b.getByRole('heading', { name: '1 Datei fehlt im Bestand' }).waitFor();
  const [chooser] = await Promise.all([b.waitForEvent('filechooser'), button(b, 'Datei dazulegen').click()]);
  await chooser.setFiles({ name: 'logo-neu.png', mimeType: 'image/png', buffer: PIXEL });
  await b.getByText('Alles ist geprüft und kann übernommen werden.').waitFor();
  await b.getByRole('heading', { name: '1 Datei fehlt im Bestand' }).waitFor({ state: 'detached' });
  await button(b, 'Übernehmen').click();
  await b.getByText('Alles ist übernommen. Die Dateien liegen in der Ablage.').waitFor();
  await button(b, 'Ablage öffnen').click();
  await b.getByRole('row', { name: /Paket\.plakette/ }).waitFor();
});

test('Speicher und Druckernutzung öffnen sich auch ohne Daten', { skip, timeout: 60_000 }, async () => {
  for (const route of ['verwaltung/speicher', 'auswertung/drucker']) await go(b, route);
  await go(b, 'verwaltung/speicher');
  await button(b, 'Zeigen, was wegfiele').click();
  await b.getByText('Mit dieser Regel gibt es nichts aufzuräumen.').waitFor();
});

test('Sicherung von Hand: Die Datei steht in der Liste', { skip, timeout: 60_000 }, async () => {
  await go(b, 'verwaltung/speicher');
  await b.getByText('Noch keine Sicherung', { exact: true }).waitFor();
  await button(b, 'Jetzt sichern').click();
  await b.getByRole('row', { name: /setzerei-.*Von Hand/ }).waitFor({ timeout: 30_000 });
});

test('Die Suche findet Quellen und Übernahmen', { skip, timeout: 60_000 }, async () => {
  for (const [name, place] of [['Technik', /abgleich\/quelle/], ['Rechner im Versand', /vorlagen\/uebernahmen/]]) {
    await b.keyboard.press('Control+k');
    await b.getByRole('dialog').getByRole('combobox').fill(name);
    await b.getByRole('option', { name: new RegExp(name) }).first().click();
    await b.waitForURL(place);
    await b.settled(); // der Wechsel der Seite schließt offene Dialoge, auch eine schon wieder geöffnete Suche
  }
});

test('keine Fehler im Browser', { skip }, () => { a.assertClean([401]); b.assertClean([401, 409, 422, 502]); });
