// SPDX-License-Identifier: MIT
// Bedienseite unter echten Bedingungen: Scans ohne Fokus, doppelt gelesene Barcodes, festgehaltene Tasten, Neuladen mitten im Druck, mehrdeutige
// Werte, gemeinsames Gerät. Geprüft wird, was wirklich gedruckt wurde. Gedruckt wird auf die simulierten Drucker der Demo auf 127.0.0.1.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, admin, password;
const TABLET = { width: 820, height: 1100, touch: true };

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  password = server.password();
  browser = await openBrowser(server.url);
  admin = await browser.page();
  await browser.signIn(admin, 'admin', password);
  await admin.locator('.app').waitFor();
});
after(async () => { await browser?.close(); await server?.stop(); });

const call = (page, method, path, body, headers = {}) => page.evaluate(async ([m, p, b, h]) => {
  const r = await fetch('/api/v1' + p, { method: m, headers: { 'X-Setzerei': '1', 'Content-Type': 'application/json', ...h }, body: b == null ? undefined : JSON.stringify(b) });
  const text = await r.text();
  if (!r.ok) throw new Error(m + ' ' + p + ': ' + text);
  return text ? JSON.parse(text) : null;
}, [method, path, body, headers]);
/** Tippt so schnell wie ein Barcodescanner und schließt mit der Eingabetaste ab. */
const scan = async (page, text) => { await page.keyboard.type(text); await page.keyboard.press('Enter'); };
const appId = async (name) => (await call(admin, 'GET', '/webapps')).items.find(x => x.name === name).id;
/** Aufträge aus einer Web-Anwendung, der neueste zuerst, mit ihren Werten. */
const jobsOf = async (page, name) => {
  const id = await appId(name);
  const own = (await call(page, 'GET', `/webapps/run/${id}/jobs`)).items;
  return Promise.all(own.map(j => call(admin, 'GET', '/print/jobs/' + j.id)));
};
const valuesOf = (job) => job.values.first ?? job.values.values;
const open = async (user, name, { query = '', ...options } = {}) => {
  const page = await browser.page(options);
  await browser.signIn(page, user, password);
  await page.locator('.app').waitFor();
  await page.evaluate(h => { location.hash = h; }, '#/drucken/' + await appId(name) + query);
  await page.locator('.run-main').waitFor();
  return page;
};
const ready = async (page) => { await page.settled(); await page.waitForTimeout(400); };
const until = async (check, what) => { for (let i = 0; i < 100; i++) { if (await check()) return; await new Promise(r => setTimeout(r, 100)); } assert.fail('Wartet vergeblich: ' + what); };
const go = (page) => page.getByRole('button', { name: /^Drucken/ });

test('Artikel aus der Adresse: Die Felder dazu stimmen, auch wenn sofort gedruckt wird', { skip, timeout: 90_000 }, async () => {
  const lena = await open('lena', 'Artikeletiketten', { query: '?Artikel=FM-10110' });
  await go(lena).click();
  await lena.locator('.run-result').waitFor();
  const [job] = await jobsOf(lena, 'Artikeletiketten');
  assert.deepEqual(valuesOf(job), { Artikel: 'FM-10110', Bezeichnung: 'Distanzhülse Messing', Einheit: 'Satz' });

  // Was ausdrücklich in der Adresse steht, bleibt; der Rest kommt aus der Tabelle.
  await lena.evaluate(() => { location.hash = location.hash.replace(/\?.*/, '') + '?Artikel=FM-10110&Bezeichnung=Muster'; });
  await until(async () => await lena.getByLabel('Bezeichnung').inputValue() === 'Muster', 'Wert aus der Adresse');
  await ready(lena);
  assert.equal(await lena.getByLabel('Einheit').evaluate(x => x.selectedOptions[0].text), 'Satz');
  assert.equal(await lena.getByLabel('Bezeichnung').inputValue(), 'Muster');
  await go(lena).click();
  await until(async () => (await jobsOf(lena, 'Artikeletiketten')).length === 2, 'zweiter Auftrag');
  assert.deepEqual(valuesOf((await jobsOf(lena, 'Artikeletiketten'))[0]), { Artikel: 'FM-10110', Bezeichnung: 'Muster', Einheit: 'Satz' });
  lena.assertClean();
});

test('Tablet ohne Fokus: Der Scan geht in das markierte Feld, füllt den Rest, und nichts landet im falschen', { skip, timeout: 90_000 }, async () => {
  const lena = await open('lena', 'Artikeletiketten', TABLET);
  await ready(lena);
  assert.equal(await lena.evaluate(() => matchMedia('(pointer: fine)').matches), false);
  assert.equal(await lena.locator('.is-scan-target .field-label').first().innerText().then(x => x.includes('Artikelnummer') && x.includes('Nächster Scan')), true);
  const before = (await jobsOf(lena, 'Artikeletiketten')).length;
  await scan(lena, 'FM-10388'); // alle Felder haben Vorgaben
  await until(async () => await lena.getByRole('combobox', { name: 'Artikelnummer' }).inputValue() === 'FM-10388', 'Scan im Artikelfeld');
  await ready(lena);
  const name = await lena.getByLabel('Bezeichnung').inputValue();
  assert.notEqual(name, 'Kugellager 12 mm');
  assert.equal(await lena.locator('.is-scan-target').count(), 0);
  // Ein zweiter Artikel vor dem Drucken: Er darf nicht still in einem anderen Feld verschwinden.
  await scan(lena, 'FM-10110');
  await lena.locator('.toast').getByText('Alle Felder sind schon ausgefüllt', { exact: false }).waitFor();
  assert.equal(await lena.getByRole('combobox', { name: 'Artikelnummer' }).inputValue(), 'FM-10388');
  await scan(lena, 'DRUCKEN');
  await lena.locator('.run-result').waitFor();
  const jobs = await jobsOf(lena, 'Artikeletiketten');
  assert.equal(jobs.length, before + 1);
  assert.deepEqual([valuesOf(jobs[0]).Artikel, valuesOf(jobs[0]).Bezeichnung], ['FM-10388', name]);
  await ready(lena);
  assert.equal(await lena.locator('.is-scan-target').count(), 1);
  // Ein Wert, den es nicht gibt, sperrt das Feld nicht: Der nächste Scan ersetzt ihn.
  await scan(lena, 'FM-99999');
  await lena.locator('.run [aria-invalid=true]').first().waitFor();
  await scan(lena, 'FM-10110');
  await until(async () => await lena.getByLabel('Bezeichnung').inputValue() === 'Distanzhülse Messing', 'neuer Scan');
  lena.assertClean([422]);
});

test('Der Barcode zum Drucken, doppelt gelesen, druckt einmal; schnelle Folgen gehen nicht verloren', { skip, timeout: 120_000 }, async () => {
  const lena = await open('lena', 'Artikeletiketten');
  await ready(lena);
  const count = async () => (await jobsOf(lena, 'Artikeletiketten')).length;
  let expected = await count();
  for (const delay of [0, 600]) {
    if (delay) await lena.route('**/print', async (route) => { await new Promise(r => setTimeout(r, delay)); await route.continue(); });
    await lena.waitForTimeout(3200);
    await scan(lena, 'FM-10388');
    await until(async () => await lena.getByRole('combobox', { name: 'Artikelnummer' }).inputValue() === 'FM-10388', 'Artikel');
    await scan(lena, 'DRUCKEN');
    await lena.waitForTimeout(250);
    await scan(lena, 'DRUCKEN');
    await until(async () => await count() > expected, 'Auftrag');
    await lena.waitForTimeout(1200);
    expected++;
    assert.equal(await count(), expected, `Verzögerung ${delay} ms`);
    assert.equal(valuesOf((await jobsOf(lena, 'Artikeletiketten'))[0]).Artikel, 'FM-10388');
  }
  // Während der erste Druck noch läuft, wird schon der nächste Artikel gescannt und gedruckt.
  for (const code of ['FM-10388', 'DRUCKEN', 'DRUCKEN', 'FM-10110', 'DRUCKEN', 'DRUCKEN']) { await scan(lena, code); await lena.waitForTimeout(code.startsWith('FM') ? 150 : 40); }
  await until(async () => await count() >= expected + 2, 'zwei Aufträge');
  await lena.waitForTimeout(1500);
  const jobs = await jobsOf(lena, 'Artikeletiketten');
  assert.equal(jobs.length, expected + 2);
  assert.deepEqual(jobs.slice(0, 2).map(j => valuesOf(j).Bezeichnung)[0], 'Distanzhülse Messing');
  assert.deepEqual(jobs.slice(0, 2).map(j => valuesOf(j).Artikel), ['FM-10110', 'FM-10388']);
  await lena.unroute('**/print');

  // Ein Doppelklick ist ebenfalls ein Auftrag.
  await lena.waitForTimeout(3200);
  await go(lena).dblclick();
  await lena.waitForTimeout(1500);
  assert.equal(await count(), expected + 3);
});

test('Festgehaltene Eingabetaste druckt einmal', { skip, timeout: 90_000 }, async () => {
  const lena = await open('lena', 'Typenschilder Montage');
  await ready(lena);
  const start = (await jobsOf(lena, 'Typenschilder Montage')).length;
  await go(lena).focus();
  for (let i = 0; i < 40; i++) { await lena.keyboard.down('Enter'); await lena.waitForTimeout(50); }
  await lena.keyboard.up('Enter');
  await lena.locator('.run-result').waitFor();
  assert.equal((await jobsOf(lena, 'Typenschilder Montage')).length, start + 1);

  // Auch in Rückfragen: „Noch einmal“ öffnet sie, die gehaltene Taste bestätigt sie nicht.
  const other = await open('lena', 'Artikeletiketten');
  await ready(other);
  await go(other).click();
  const again = other.getByRole('button', { name: 'Noch einmal' }).first();
  await again.waitFor();
  await other.waitForTimeout(500);
  const before = (await jobsOf(other, 'Artikeletiketten')).length;
  await again.focus();
  for (let i = 0; i < 20; i++) { await other.keyboard.down('Enter'); await other.waitForTimeout(50); }
  await other.keyboard.up('Enter');
  assert.equal(await other.getByRole('dialog').count(), 1);
  assert.equal((await jobsOf(other, 'Artikeletiketten')).length, before);
});

test('Datensätze: Scan im Mengenfeld, Eingabetaste, Teile eines Schlüssels, Suche', { skip, timeout: 90_000 }, async () => {
  const lena = await open('lena', 'Pakete von heute');
  await ready(lena);
  const rows = lena.locator('.run-table tbody tr');
  await rows.nth(0).getByRole('checkbox').check();
  await rows.nth(1).getByRole('textbox').click();
  await lena.keyboard.type('5', { delay: 0 });
  await lena.waitForTimeout(600);
  await scan(lena, 'L-48214');
  await lena.getByText('3 Einträge ausgewählt, 11 Etiketten').waitFor(); // 2 + 5 + 4
  assert.match(await lena.locator('.run-latest').innerText(), /L-48214.*4 Etiketten/s);
  assert.equal(await rows.nth(1).getByRole('textbox').inputValue(), '5');
  assert.equal((await jobsOf(lena, 'Pakete von heute')).length, 0);

  // Von Hand: Die Eingabetaste geht zur nächsten Zeile und druckt nicht.
  await rows.nth(1).getByRole('textbox').click();
  await lena.waitForTimeout(500);
  await lena.keyboard.press('3');
  await lena.waitForTimeout(500);
  await lena.keyboard.press('Enter');
  assert.equal(await rows.nth(2).getByRole('textbox').evaluate(x => x === document.activeElement), true);
  await lena.getByText('3 Einträge ausgewählt, 9 Etiketten').waitFor();
  assert.equal((await jobsOf(lena, 'Pakete von heute')).length, 0);

  await lena.evaluate(() => /** @type {any} */ (document.activeElement).blur());
  await scan(lena, '8214'); // nur ein Teil von L-48214
  await lena.locator('.run-latest.is-bad').getByText('„8214“ steht nicht in der Liste.').waitFor();
  assert.equal(await lena.locator('.run-table .is-latest').count(), 0);
  await lena.getByText('3 Einträge ausgewählt, 9 Etiketten').waitFor();
  // getippt darf es ein Teil sein
  await lena.getByRole('searchbox').click();
  await lena.keyboard.type('Osterm', { delay: 90 });
  await lena.waitForTimeout(500);
  await lena.keyboard.press('Enter');
  await lena.getByText('4 Einträge ausgewählt, 10 Etiketten').waitFor();
  await go(lena).click();
  await lena.locator('.run-result').getByText('10 Etiketten auf').waitFor();
  lena.assertClean();
});

test('Datensätze mit fester Menge und Bedingung: Niemand ändert die Zahl, und andere Zeilen gibt es nicht', { skip, timeout: 90_000 }, async () => {
  const like = await call(admin, 'GET', '/webapps/' + await appId('Pakete von heute'));
  const draft = { ...like.draft, records: { ...like.draft.records, filters: [{ column: 'Empfänger', value: 'Weidner Optik GmbH' }] }, options: { ...like.draft.options, askQuantity: false } };
  let made = await call(admin, 'POST', '/webapps', { name: 'Pakete Weidner', draft });
  made = await call(admin, 'PUT', `/webapps/${made.id}/members`, { members: like.memberList.map(({ kind, id }) => ({ kind, id })) }, { 'If-Match': `"${made.version}"` });
  await call(admin, 'POST', `/webapps/${made.id}/publish`, null, { 'If-Match': `"${made.version}"` });
  const lena = await open('lena', 'Pakete Weidner');
  await ready(lena);
  assert.deepEqual(await lena.locator('.run-table tbody tr td:nth-child(2)').allInnerTexts(), ['L-48211', 'L-48218']);
  assert.equal(await lena.locator('.run-table input[type=text]').count(), 0);
  await scan(lena, 'L-48214'); // Rheintal Pumpen: gehört nicht hierher
  await lena.getByText('„L-48214“ steht nicht in der Liste.').waitFor();
  await scan(lena, 'L-48211');
  await scan(lena, 'L-48211'); // noch einmal gescannt bleibt die Menge
  await lena.getByText('1 Eintrag ausgewählt, 2 Etiketten').waitFor();
  await go(lena).click();
  await lena.locator('.run-result').getByText('2 Etiketten auf').waitFor();
  lena.assertClean();
});

test('Neu geladen mitten im Druck: Der Auftrag ist zu sehen, und derselbe Inhalt druckt nicht noch einmal', { skip, timeout: 90_000 }, async () => {
  const lena = await open('lena', 'Typenschilder Montage');
  await ready(lena);
  const count = async () => (await jobsOf(lena, 'Typenschilder Montage')).length;
  const start = await count();
  // Der Server nimmt den Auftrag an, die Antwort kommt nicht mehr an.
  await lena.route('**/print', async (route) => { await route.fetch(); });
  await go(lena).click();
  await until(async () => await count() === start + 1, 'Auftrag angenommen');
  await lena.unroute('**/print');
  await lena.reload();
  await lena.getByText('Ihr letzter Auftrag ist angekommen:').waitFor();
  await lena.locator('.run-jobs li').first().waitFor();

  // Der Auftrag kam nie an: Das steht da, und erneut Drucken geht.
  await lena.waitForTimeout(1000);
  await lena.route('**/print', () => {});
  await Promise.all([lena.waitForRequest(r => r.method() === 'POST' && r.url().endsWith('/print')), go(lena).click()]);
  // Erst neu laden, dann die Sperre aufheben: Sonst schickt der Browser die angehaltene Anfrage womöglich doch noch ab.
  await lena.reload();
  await lena.getByText('Vor dem Neuladen wurde ein Druck gestartet', { exact: false }).waitFor();
  assert.equal(await count(), start + 1);
  await lena.unrouteAll({ behavior: 'ignoreErrors' });
  await go(lena).click();
  await until(async () => await count() === start + 2, 'zweiter Auftrag');
  await lena.getByRole('button', { name: 'Abmelden' }).waitFor({ state: 'detached', timeout: 500 }).catch(() => {});
  assert.equal(await lena.evaluate(() => { window.dispatchEvent(new Event('setzerei:leave')); return sessionStorage.getItem('setzerei.run'); }), null);
});

test('Derselbe Wert in zwei Zeilen: Gedruckt wird die gewählte, ein Scan allein fragt nach', { skip, timeout: 120_000 }, async () => {
  const csv = 'Nr;Bezeichnung;Einheit\n4711;Charge 08 (alt);Stück\n4711;Charge 12 (neu);Satz\n5000;Charge 20;Meter\n';
  await admin.evaluate(async (text) => {
    const r = await fetch('/api/v1/library/files?path=Daten&name=Chargen.csv', { method: 'POST', headers: { 'X-Setzerei': '1', 'Content-Type': 'application/octet-stream' }, body: text });
    if (!r.ok) throw new Error(await r.text());
  }, csv);
  const connection = await call(admin, 'POST', '/connections', { name: 'Chargen', kind: 'csv', textFile: { delimiter: ';' }, targets: [{ file: 'Daten/Chargen.csv' }] });
  const like = await call(admin, 'GET', '/webapps/' + await appId('Artikeletiketten'));
  const draft = { ...like.draft, fields: [
    { name: 'Artikel', label: 'Artikelnummer', lookup: { connectionId: connection.id, column: 'Nr', labelColumn: 'Bezeichnung', fill: [{ column: 'Bezeichnung', field: 'Bezeichnung' }, { column: 'Einheit', field: 'Einheit' }] } },
    { name: 'Bezeichnung', mode: 'readOnly' }, { name: 'Einheit', mode: 'hidden' }] };
  let made = await call(admin, 'POST', '/webapps', { name: 'Chargenetiketten', draft });
  made = await call(admin, 'PUT', `/webapps/${made.id}/members`, { members: like.memberList.map(({ kind, id }) => ({ kind, id })) }, { 'If-Match': `"${made.version}"` });
  await call(admin, 'POST', `/webapps/${made.id}/publish`, null, { 'If-Match': `"${made.version}"` });

  const lena = await open('lena', 'Chargenetiketten');
  await ready(lena);
  const article = lena.getByRole('combobox', { name: 'Artikelnummer' });
  await article.click();
  await scan(lena, '4711');
  await lena.getByText('Diesen Wert gibt es mehrmals', { exact: false }).waitFor();
  await scan(lena, 'DRUCKEN');
  await lena.waitForTimeout(600);
  assert.equal((await jobsOf(lena, 'Chargenetiketten')).length, 0);
  assert.equal(await lena.getByLabel('Bezeichnung').inputValue(), ''); // keine Vorgabe, die nicht dazugehört
  await lena.locator('.pv').getByText('„4711“ gibt es mehrmals', { exact: false }).waitFor();
  await lena.getByRole('option', { name: /Charge 12/ }).click();
  await until(async () => await lena.getByLabel('Bezeichnung').inputValue() === 'Charge 12 (neu)', 'gewählte Zeile');
  await scan(lena, 'DRUCKEN');
  await lena.locator('.run-result').waitFor();
  assert.deepEqual(valuesOf((await jobsOf(lena, 'Chargenetiketten'))[0]), { Artikel: '4711', Bezeichnung: 'Charge 12 (neu)', Einheit: 'Satz' });
  lena.assertClean([422]);

  // Beim Einrichten steht die Warnung schon da.
  await admin.evaluate(h => { location.hash = h; }, '#/anwendungen/' + made.id);
  await admin.getByRole('tab', { name: 'Eingabemaske' }).click();
  await admin.getByRole('button', { name: 'Feld „Artikelnummer“ bearbeiten' }).click();
  await admin.getByRole('dialog').getByText('stehen einige Werte in mehreren verschiedenen Zeilen: „4711“', { exact: false }).waitFor();
  await admin.getByRole('dialog').getByRole('button', { name: 'Bedingung hinzufügen' }).click();
  await admin.getByRole('dialog').getByLabel('Spalte', { exact: true }).last().selectOption('Einheit');
  await admin.getByRole('dialog').getByLabel('Vergleichen mit').last().selectOption({ label: 'Fester Wert' });
  await admin.getByRole('dialog').getByRole('textbox', { name: 'Wert' }).last().fill('Satz');
  await admin.getByRole('dialog').getByText('stehen einige Werte in mehreren', { exact: false }).waitFor({ state: 'detached' });
  await admin.getByRole('dialog').getByRole('button', { name: 'Übernehmen' }).click();
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await admin.locator('.savebar').waitFor({ state: 'hidden' });
  const saved = (await call(admin, 'GET', '/webapps/' + made.id)).draft.fields[0].lookup.filters;
  assert.deepEqual(saved, [{ column: 'Einheit', field: null, value: 'Satz' }]);
  admin.assertClean();
});

test('Gemeinsames Gerät: Sperre nach falschen Codes, Verwaltung endet von selbst und lässt sich abschalten', { skip, timeout: 150_000 }, async () => {
  const station = (await call(admin, 'GET', '/webapps/stations')).items.find(x => x.name === 'Warenausgang Tor 1');
  await call(admin, 'PATCH', '/webapps/stations/' + station.id, { idleSeconds: 30, version: station.version });
  const { code } = await call(admin, 'POST', `/webapps/stations/${station.id}/pairing`);
  const device = await browser.page({ ...TABLET, path: '#/arbeitsplatz?code=' + code });
  await device.getByRole('button', { name: 'Gerät einrichten' }).click();
  await device.locator('.station-code').waitFor();

  for (let i = 0; i < 5; i++) { await scan(device, 'FALSCH-' + i); await device.getByText('Nicht erkannt.', { exact: false }).waitFor(); }
  await scan(device, 'LENA-2231');
  await device.getByText(/Kurzcode und Ausweis gehen hier wieder ab (\d\d\.\d\d\.\d\d, \d+:\d\d|\d+:\d\d:\d\d)\./).waitFor(); // kurz vor Mitternacht mit Datum
  await device.getByText('Mit Name und Kennwort können Sie sich sofort anmelden.', { exact: false }).waitFor();
  await admin.evaluate(h => { location.hash = h; }, '#/arbeitsplaetze/' + station.id);
  await admin.getByRole('button', { name: 'Sperre aufheben' }).click();
  await admin.getByText('Sperre aufgehoben').first().waitFor();
  await scan(device, 'LENA-2231');
  await device.getByRole('heading', { name: 'Pakete von heute' }).waitFor();
  await device.getByRole('button', { name: 'Abmelden' }).click();
  await device.locator('.station-code').waitFor();

  await device.getByRole('button', { name: 'Zur Verwaltung anmelden' }).click();
  await device.getByText('Das ist ein gemeinsames Gerät', { exact: false }).waitFor();
  await browser.signIn(device, 'admin', password);
  await device.locator('.app .top').waitFor();
  await device.locator('.top [data-idle]').getByText(/Abmeldung in 0:\d\d/).waitFor();
  await device.getByText('Sind Sie noch da?').waitFor({ timeout: 40_000 });
  await device.locator('.station-code').waitFor({ timeout: 30_000 });
  assert.equal(await device.evaluate(async () => (await fetch('/api/v1/users')).status), 401);

  await admin.getByLabel('Hier auch an der Verwaltung anmelden').uncheck();
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await admin.locator('.savebar').waitFor({ state: 'hidden' });
  await device.reload();
  await device.locator('.station-code').waitFor();
  assert.equal(await device.getByRole('button', { name: 'Zur Verwaltung anmelden' }).count(), 0);
  device.assertClean([401, 429]);
  admin.assertClean();
});
