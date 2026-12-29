// SPDX-License-Identifier: MIT
// Zähler, die nach dem Startwert fragen, auf der Druckseite und in einer Web-Anwendung: Zwei Leute mit offener Maske bekommen verschiedene
// Nummern, eine eingegebene gilt einmal, und nach einem Nachdruck geht es mit der nächsten unbenutzten weiter. Geprüft wird, was gedruckt wurde.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, setUp, startPrinter, startServer, template } from './support.mjs';

const CODE = 'ABCD-EFGH-JKLM';
const PASSWORD = 'orange-tractor-41';
const skip = await missing();
let server, browser, page, other, printer, file, device;

const call = (method, path, body, headers = {}) => page.evaluate(async ([m, p, b, h]) => {
  const r = await fetch('/api/v1' + p, { method: m, headers: { 'X-Setzerei': '1', 'Content-Type': 'application/json', ...h }, body: b == null ? undefined : JSON.stringify(b) });
  const text = await r.text();
  if (!r.ok) throw new Error(m + ' ' + p + ': ' + text);
  return text ? JSON.parse(text) : null;
}, [method, path, body, headers]);
const upload = async (...files) => {
  await page.locator('[data-focus=upload]').click();
  const box = page.getByRole('dialog');
  await box.locator('input[type=file]').first().setInputFiles(files);
  await box.getByRole('button', { name: 'Hochladen', exact: true }).click();
  await box.getByText(/in der Ablage\./).waitFor();
  await box.getByRole('button', { name: 'Schließen' }).last().click();
};
/** Druckt mit dem, was in der Maske steht, und liefert „Serie Code Platz“ des Etiketts. */
const print = async (p) => {
  const before = printer.jobs.length;
  const [answer] = await Promise.all([p.waitForResponse(r => /\/print(\/jobs)?$/.test(r.url()) && r.request().method() === 'POST'), p.getByRole('button', { name: /^Drucken/ }).last().click()]);
  assert.equal(answer.status(), 201, await answer.text());
  for (let i = 0; printer.jobs.length === before; i++) { assert.ok(i < 200, 'nichts gedruckt'); await p.waitForTimeout(50); }
  await p.settled();
  await p.waitForTimeout(900); // zwei Drucke so kurz nacheinander gelten auf der Bedienseite als Doppelklick
  return /S(\S+) C(\S+) P(\d+)/.exec(printer.jobs.at(-1).text).slice(1).join(' ');
};
const field = (p, name) => p.getByLabel(new RegExp('^' + name));
const shows = async (p, name, value) => {
  for (let i = 0; await field(p, name).inputValue() !== value; i++) { assert.ok(i < 100, `${name} zeigt ${await field(p, name).inputValue()} statt ${value}`); await p.waitForTimeout(50); }
};

before(async () => {
  if (skip) return;
  [server, printer] = await Promise.all([startServer({ setupCode: CODE }), startPrinter()]);
  browser = await openBrowser(server.url);
  page = await browser.page();
  await setUp(page, { code: CODE, password: PASSWORD });
  await page.evaluate(() => { location.hash = '#/vorlagen'; });
  await page.settled();
  await upload(template('Serienschild', ['S{Serie} C{Code} P{Platz}'], { variables: [
    { type: 'counter', name: 'Serie', start: 1, promptForStart: true, rememberLastValue: true },
    { type: 'counter', name: 'Code', mode: 'smart', startText: 'A8', promptForStart: true, rememberLastValue: true },
    { type: 'counter', name: 'Platz', start: 1, promptForStart: true },
  ] }));
  device = await call('POST', '/printers', { name: 'Tor 1', connection: 'network', address: printer.address, language: 'zpl', dpi: 203 });
  file = (await call('GET', '/print/templates')).items[0];
  other = await browser.page();
  await browser.signIn(other, 'chefin', PASSWORD);
  await other.locator('.app').waitFor();
});
after(async () => { await browser?.close(); await server?.stop(); await printer?.stop(); });

async function numbers(first, second) {
  assert.equal(await print(first), '1 A8 1');
  await shows(first, 'Serie', '2');
  await shows(first, 'Code', 'A9');
  assert.equal(await print(second), '2 A9 1', 'die Maske war schon offen und zeigt noch die 1');
  assert.equal(await print(first), '3 B0 1');
  await shows(first, 'Serie', '4');

  // Nachdruck einer früheren Nummer: einmal, danach geht es weiter; Platz merkt sich nichts und bleibt stehen
  await field(first, 'Serie').fill('2');
  await field(first, 'Code').fill('A9');
  await field(first, 'Platz').fill('7');
  assert.equal(await print(first), '2 A9 7');
  await shows(first, 'Serie', '4');
  await shows(first, 'Code', 'B1');
  await shows(first, 'Platz', '7');
  assert.equal(await print(first), '4 B1 7');

  // Eine höhere Nummer beginnt dort, und noch einmal drucken wiederholt sie nicht
  await field(first, 'Serie').fill('100');
  assert.equal(await print(first), '100 B2 7');
  assert.equal(await print(first), '101 B3 7');
  assert.equal(await print(second), '102 B4 1');
}

test('Druckseite: keine Nummer doppelt, eine eingegebene gilt einmal', { skip, timeout: 120_000 }, async () => {
  for (const p of [page, other]) {
    await p.evaluate(id => { location.hash = '#/druck/' + id; }, file.id);
    await p.locator('[name=printer]').selectOption({ label: 'Tor 1' });
    await p.settled();
  }
  await numbers(page, other);
  page.assertClean([401, 422]);
  other.assertClean();
});

test('Web-Anwendung mit stehenden Eingaben: ebenso', { skip, timeout: 120_000 }, async () => {
  await page.evaluate(() => { location.hash = '#/vorlagen'; });
  const leave = page.getByRole('button', { name: 'Verwerfen' });
  await page.settled();
  if (await leave.count()) await leave.click();
  await upload(template('Anlagenschild', ['S{Serie} C{Code} P{Platz}'], { variables: [
    { type: 'counter', name: 'Serie', start: 1, promptForStart: true, rememberLastValue: true },
    { type: 'counter', name: 'Code', mode: 'smart', startText: 'A8', promptForStart: true, rememberLastValue: true },
    { type: 'counter', name: 'Platz', start: 1, promptForStart: true },
  ] }));
  const source = (await call('GET', '/print/templates')).items.find(x => x.name === 'Anlagenschild');
  const me = (await call('GET', '/users')).items[0];
  let app = await call('POST', '/webapps', { name: 'Schilder', draft: { sources: [{ kind: 'file', id: source.id }], printers: { mode: 'list', printerIds: [device.id] }, options: { afterPrint: 'keep', askCopies: false } } });
  app = await call('PUT', `/webapps/${app.id}/members`, { members: [{ kind: 'user', id: me.id }] }, { 'If-Match': `"${app.version}"` });
  await call('POST', `/webapps/${app.id}/publish`, null, { 'If-Match': `"${app.version}"` });
  for (const p of [page, other]) {
    await p.evaluate(id => { location.hash = '#/drucken/' + id; }, app.id);
    await p.settled();
    if (await p.getByRole('button', { name: 'Verwerfen' }).count()) await p.getByRole('button', { name: 'Verwerfen' }).click();
    await p.locator('.run-main').waitFor();
    await p.settled();
  }
  await numbers(page, other);
  page.assertClean([401, 422]);
  other.assertClean();
});
