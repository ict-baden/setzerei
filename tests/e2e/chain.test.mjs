// SPDX-License-Identifier: MIT
// Die ganze Kette auf einem frisch eingerichteten Server, bedient im Browser: Vorlage hochladen, Drucker anlegen, drucken, Warteschlange,
// Verlauf, Nachdruck, Auswertung, Druck-API, Datenverbindung im Etikett, Zähler unter Last, harter Neustart mitten in der Übertragung.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, setUp, startPrinter, startServer, template } from './support.mjs';

const CODE = 'ABCD-EFGH-JKLM';
const PASSWORD = 'orange-tractor-41';
const skip = await missing();
let server, browser, page, gate, line, key;

const go = async (route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const dialog = () => page.getByRole('dialog');
const button = (name) => page.getByRole('button', { name, exact: true });
const get = (path) => page.evaluate(async (p) => (await fetch('/api/v1' + p)).json(), path);
/** Aufruf wie von einem fremden Programm: ohne Browser, mit dem Schlüssel des API-Zugangs. */
const call = async (method, path, body, headers = {}) => {
  const r = await fetch(server.url + '/api/v1' + path, { method, headers: { Authorization: 'Bearer ' + key, 'Content-Type': 'application/json', ...headers }, body: body && JSON.stringify(body) });
  return { status: r.status, body: await r.json() };
};
const until = async (check, what, seconds = 20) => {
  for (const end = Date.now() + seconds * 1000; ;) {
    const value = await check();
    if (value) return value;
    if (Date.now() > end) throw new Error('Kommt nicht: ' + what);
    await new Promise(r => setTimeout(r, 100));
  }
};
const upload = async (...files) => {
  await page.locator('[data-focus=upload]').click();
  await dialog().locator('input[type=file]').first().setInputFiles(files);
  await dialog().getByRole('button', { name: 'Hochladen', exact: true }).click();
  await dialog().getByText(/in der Ablage\./).waitFor();
  await dialog().getByRole('button', { name: 'Schließen' }).last().click();
};
const addPrinter = async (name, address) => {
  await go('drucker/hinzufuegen?weg=hand');
  await page.locator('[name=address]').fill(address);
  await button('Verbindung prüfen').click();
  await page.locator('.test-result').getByText(/Erreichbar, Antwort nach/).waitFor();
  await button('Weiter').click();
  await page.locator('[name=name]').fill(name);
  await button('Drucker hinzufügen').click();
  await page.getByRole('heading', { name }).waitFor();
};
const print = async () => {
  const [answer] = await Promise.all([page.waitForResponse(r => r.url().endsWith('/print/jobs') && r.request().method() === 'POST'), button('Drucken').last().click()]);
  assert.equal(answer.status(), 201);
  return (await answer.json()).id;
};

before(async () => {
  if (skip) return;
  [server, gate, line] = await Promise.all([startServer({ setupCode: CODE }), startPrinter(), startPrinter()]);
  browser = await openBrowser(server.url);
  page = await browser.page();
  await setUp(page, { code: CODE, password: PASSWORD });
});
after(async () => { await browser?.close(); await server?.stop(); await gate?.stop(); await line?.stop(); });

test('Leere Seiten nach der Einrichtung führen weiter', { skip, timeout: 60_000 }, async () => {
  for (const route of ['uebersicht', 'vorlagen', 'druck', 'auftraege', 'warteschlangen', 'drucker', 'verlauf/auftraege', 'verlauf/fehler', 'auswertung', 'daten/variablen', 'daten/verbindungen']) {
    await go(route);
    const seen = await page.evaluate(() => ({ missing: document.body.innerText.match(/⟦[^⟧]*⟧/g), overflow: document.documentElement.scrollWidth - innerWidth }));
    assert.deepEqual(seen, { missing: null, overflow: 0 }, route);
  }
  page.assertClean([401, 422]);
});

test('Hochladen, Drucker anlegen, drucken, Warteschlange, Verlauf, Nachdruck, Auswertung', { skip, timeout: 120_000 }, async () => {
  await go('vorlagen');
  await upload(template('Kartonschild', ['Artikel {Artikel}', 'Nr. {Nummer}'], { variables: [
    { type: 'prompt', name: 'Artikel', prompt: 'Artikelnummer', required: true }, { type: 'counter', name: 'Nummer', start: 1, digits: 4, rememberLastValue: true },
  ] }));
  await addPrinter('Tor 1', gate.address);
  await addPrinter('Tor 2', line.address);

  // Angehalten: Der Auftrag wartet sichtbar und geht mit dem Fortsetzen hinaus
  const [one] = (await get('/printers?q=Tor%201')).items;
  await go('warteschlangen/' + one.id);
  await button('Warteschlange anhalten').click();
  if (await dialog().count()) await dialog().getByRole('button', { name: /anhalten/i }).last().click();
  await button('Warteschlange fortsetzen').waitFor();
  await go('druck');
  await page.getByRole('row', { name: /Kartonschild/ }).click();
  await page.getByLabel('Artikelnummer').fill('K-4711');
  await page.locator('[name=printer]').selectOption({ label: 'Tor 1 – Angehalten' });
  await page.locator('[name=quantity]').fill('3');
  const id = await print();
  await go('warteschlangen/' + one.id);
  await page.getByRole('row', { name: /Kartonschild/ }).waitFor();
  assert.equal(gate.jobs.length, 0);
  await button('Warteschlange fortsetzen').click();
  await page.getByText('Hier wartet nichts').waitFor();
  await until(() => gate.jobs.length === 1, 'Druckdaten');
  assert.match(gate.jobs[0].text, /K-4711/);
  assert.match(gate.jobs[0].text, /Nr\. 0001[\s\S]*Nr\. 0002[\s\S]*Nr\. 0003/);
  await until(async () => (await get('/print/jobs/' + id)).item.job.state === 'printed', 'Bestätigung des Druckers');

  // Verlauf: der gedruckte Wert findet den Auftrag, von dort geht es zum Nachdruck auf den anderen Drucker
  await go('verlauf/auftraege');
  await page.getByRole('searchbox').first().fill('K-4711');
  await page.getByRole('row', { name: /Kartonschild/ }).getByRole('link').first().click();
  await page.getByText('K-4711').first().waitFor();
  assert.equal(await button('Auftrag steuern').count(), 0, 'an einem gedruckten Auftrag gibt es nichts zu steuern');
  await button('Nachdrucken').click();
  await dialog().getByText('Nur einzelne').click();
  await dialog().getByLabel('Etiketten', { exact: true }).fill('2');
  await dialog().locator('[name=printer]').selectOption({ label: 'Tor 2' });
  await dialog().getByLabel('Grund').fill('Schild verkratzt');
  await dialog().getByRole('button', { name: 'Nachdrucken' }).click();
  await until(() => line.jobs.length === 1, 'Nachdruck');
  assert.match(line.jobs[0].text, /Nr\. 0002/);
  assert.doesNotMatch(line.jobs[0].text, /Nr\. 000[134]/);

  await go('auswertung');
  await page.getByRole('row', { name: /Kartonschild/ }).waitFor();
  const today = await get('/overview/today');
  assert.deepEqual([today.today.jobs, today.today.labels], [2, 4]);
  page.assertClean([401, 422]);
});

test('Druck-API mit eigenem Zugang: drucken, Wiederholung druckt nicht doppelt, Fehler nennt das Feld', { skip, timeout: 60_000 }, async () => {
  await go('benutzer/api-zugaenge');
  await button('Neuer API-Zugang').first().click();
  await dialog().locator('[name=name]').fill('Warenwirtschaft');
  await dialog().getByRole('checkbox', { name: 'Verwalter' }).check();
  await dialog().getByRole('button', { name: 'Anlegen' }).click();
  key = await dialog().locator('[data-secret=key]').textContent();
  await dialog().getByRole('button', { name: 'Ich habe den Schlüssel gesichert' }).click();

  const before = gate.jobs.length;
  const wish = { template: 'Kartonschild', printer: 'Tor 1', values: { Artikel: 'API-1' }, metadata: { Lieferung: '80012' } };
  const first = await call('POST', '/print/jobs?wait=20', wish, { 'Idempotency-Key': 'lieferung-80012' });
  const again = await call('POST', '/print/jobs?wait=20', wish, { 'Idempotency-Key': 'lieferung-80012' });
  assert.equal(first.status, 201);
  assert.equal(again.body.id, first.body.id);
  assert.equal(gate.jobs.length, before + 1);
  const refused = await call('POST', '/print/jobs', { ...wish, values: {} });
  assert.equal(refused.status, 422);
  assert.match(JSON.stringify(refused.body), /Artikel/);
  await go('verlauf/auftraege/' + first.body.id);
  await page.getByText('80012').first().waitFor();
  await page.getByText('Warenwirtschaft').first().waitFor();
});

test('Datenverbindung im Etikett: ein Etikett je Zeile der Tabelle', { skip, timeout: 60_000 }, async () => {
  await go('vorlagen');
  await upload({ name: 'Teile.csv', mimeType: 'text/csv', buffer: Buffer.from('Nr;Name\n100;Schraube\n200;Mutter\n') });
  const made = await call('POST', '/connections', { name: 'Teile', kind: 'csv', textFile: { delimiter: ';' }, targets: [{ file: 'Teile.csv' }] });
  assert.equal(made.status, 201);
  await go('vorlagen');
  await upload(template('Teileliste', ['{Teile.Nr} {Teile.Name}'], { databases: [{ name: 'Teile', tables: [{ name: 'Teile', fields: [{ name: 'Nr' }, { name: 'Name' }] }], savedSource: { name: 'Teile' } }] }));
  await go('druck');
  await page.getByRole('row', { name: /Teileliste/ }).click();
  await page.locator('.aside-sticky img').waitFor();
  await page.locator('[name=printer]').selectOption({ label: 'Tor 2' });
  const before = line.jobs.length;
  await print();
  await until(() => line.jobs.length === before + 1, 'Druckdaten');
  await until(() => /100 Schraube[\s\S]*200 Mutter/.test(line.jobs.at(-1).text), 'beide Zeilen');
  page.assertClean([401, 422]);
});

test('Zähler unter Last: keine Nummer doppelt, keine fehlt', { skip, timeout: 120_000 }, async () => {
  const numbers = () => [gate, line].flatMap(p => p.jobs.slice(p.start)).flatMap(j => [...j.text.matchAll(/Nr\. (\d{4})/g)].map(m => Number(m[1])));
  for (const p of [gate, line]) p.start = p.jobs.length;
  const answers = await Promise.all(Array.from({ length: 40 }, (_, i) => call('POST', '/print/jobs', { template: 'Kartonschild', printer: i % 2 ? 'Tor 1' : 'Tor 2', quantity: 1 + (i % 3), values: { Artikel: 'L-' + i } })));
  assert.deepEqual([...new Set(answers.map(a => a.status))], [201]);
  const wanted = answers.reduce((n, a) => n + a.body.labels, 0);
  await until(() => numbers().length >= wanted, wanted + ' Etiketten', 60);
  const sorted = numbers().sort((a, b) => a - b);
  assert.deepEqual(sorted, Array.from({ length: wanted }, (_, i) => sorted[0] + i));
});

test('Neustart mitten in der Übertragung: Auftrag wird unklar, nichts druckt doppelt, der Rest geht weiter', { skip, timeout: 180_000 }, async () => {
  const before = gate.jobs.length;
  gate.keepOpen = true;
  const arrived = new Promise(resolve => { gate.onData = resolve; });
  const cut = await call('POST', '/print/jobs', { template: 'Kartonschild', printer: 'Tor 1', values: { Artikel: 'ABBRUCH' } });
  const waiting = await call('POST', '/print/jobs', { template: 'Kartonschild', printer: 'Tor 1', values: { Artikel: 'DANACH' } });
  await arrived;
  await server.restart();
  gate.keepOpen = false;
  gate.onData = null;

  const state = async (job) => (await call('GET', '/print/jobs/' + job.body.id)).body.item.job.state;
  await until(async () => await state(cut) === 'unclear', 'unklarer Auftrag', 90);
  await until(async () => ['sent', 'printed'].includes(await state(waiting)), 'folgender Auftrag', 60);
  assert.deepEqual(gate.jobs.slice(before).map(j => /ABBRUCH|DANACH/.exec(j.text)?.[0]), ['ABBRUCH', 'DANACH']);

  await page.goto('about:blank');
  await page.goto(server.url + '/#/auftraege/' + cut.body.id);
  await page.getByText('Wurde dieser Auftrag gedruckt?').waitFor();
  await button('Wurde nicht gedruckt').click();
  await dialog().getByRole('button', { name: 'Wurde nicht gedruckt' }).click();
  await page.locator('.page-head').getByText('Gescheitert').waitFor();
  assert.equal(gate.jobs.length, before + 2);
});
