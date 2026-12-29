// SPDX-License-Identifier: MIT
// Computer und Standorte in der Demo: Liste, verbinden mit fertigem Befehl, Drucker an einem Computer einrichten, sperren, Treiber, Standorte.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  browser = await openBrowser(server.url);
  page = await browser.page({ path: '#/uebersicht' });
  await browser.signIn(page, 'admin', server.password());
  await page.locator('.app').waitFor();
  for (let i = 0; i < 100 && (await call('GET', '/computers/summary')).connected < 2; i++) await page.waitForTimeout(200);
});
after(async () => { await browser?.close(); await server?.stop(); });

const call = (method, path, body) => page.evaluate(async ([m, p, b]) => {
  const answer = await fetch('/api/v1' + p, { method: m, headers: { 'X-Setzerei': '1', ...(b ? { 'Content-Type': 'application/json' } : {}) }, body: b ? JSON.stringify(b) : undefined });
  return answer.status === 204 ? null : answer.json();
}, [method, path, body]);
const go = async (route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const button = (name) => page.getByRole('button', { name, exact: true });
const row = (name) => page.getByRole('row').filter({ has: page.getByRole('link', { name, exact: true }) });

test('Liste und Übersicht zeigen, welcher Computer fehlt', { skip, timeout: 60_000 }, async () => {
  await page.getByRole('link', { name: 'Kühlhaus Nordhafen' }).first().waitFor();
  await go('computer');
  assert.match(await row('Kühlhaus Nordhafen').innerText(), /Getrennt/);
  assert.match(await row('Packplatz Nordhafen').innerText(), /Verbunden/);
  assert.match(await row('Linie Auenbach').innerText(), /Noch nicht verbunden/);
  await page.locator('.pill').filter({ hasText: 'Verbunden' }).last().click();
  await page.settled();
  assert.equal(await page.locator('.list tbody tr').count(), 2);
});

test('Computer verbinden: Der fertige Befehl folgt den Angaben, die Seite merkt die Anmeldung', { skip, timeout: 60_000 }, async () => {
  await go('computer/neu');
  await page.getByLabel('Name').fill('Tor 9');
  await button('Weiter zum Befehl').click();
  const command = page.locator('pre').first();
  await command.waitFor();
  assert.match(await command.innerText(), new RegExp(`connect --server "${server.url}" --code [A-Z]{4}-[A-Z]{4}-[A-Z]{4} --allow-http --service$`));
  await page.getByLabel('Netze mit Druckern an diesem Standort').fill('192.0.2.0/24 unsinn');
  await page.getByText('Keine Netzadresse: unsinn').waitFor();
  await page.getByLabel('Netze mit Druckern an diesem Standort').fill('192.0.2.0/24, 198.51.100.7');
  assert.match(await command.innerText(), /--networks "192\.0\.2\.0\/24;198\.51\.100\.7"/);
  await page.getByRole('tab', { name: 'Linux' }).click();
  assert.match(await command.innerText(), /^sudo \.\/setzerei-agent connect/);

  // Ein Agent löst den Code ein und meldet sich zum ersten Mal.
  const code = (await command.innerText()).match(/--code (\S+)/)[1];
  const enrolled = await fetch(server.url + '/api/v1/agent/enroll', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ code, machine: 'TOR-9', system: 'Test', version: '0.1.0', protocolMin: 1, protocolMax: 1 }) }).then(r => r.json());
  await page.getByText('Netze mit Druckern an diesem Standort').waitFor({ state: 'detached' });
  const end = new AbortController();
  fetch(server.url + '/api/v1/agent/poll', { method: 'POST', signal: end.signal, headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + enrolled.key }, body: JSON.stringify({ boot: 'a1b2c3d4', epoch: 1, protocolMin: 1, protocol: 1, version: '0.1.0', machine: 'TOR-9', system: 'Test' }) }).catch(() => {}); // bleibt offen, bis es Arbeit gibt
  await button('Zum Computer').click();
  await page.getByRole('heading', { name: 'Tor 9', level: 1 }).waitFor();
  end.abort();
});

test('Gemeldete Warteschlange wird mit einem Klick zum Drucker an diesem Computer', { skip, timeout: 60_000 }, async () => {
  await go('computer');
  await page.getByRole('link', { name: 'Packplatz Nordhafen', exact: true }).click();
  await page.settled();
  await button('Retouren einrichten').click();
  const add = button('1 Drucker hinzufügen');
  await add.waitFor({ timeout: 20_000 });
  await add.click();
  for (let i = 0; i < 50 && !(await call('GET', '/printers?q=Retouren')).items.some(p => p.computer?.name === 'Packplatz Nordhafen'); i++) await page.waitForTimeout(100);
  const printer = (await call('GET', '/printers?q=Retouren')).items.find(p => p.computer?.name === 'Packplatz Nordhafen');
  assert.equal(printer.connection, 'system');
  await go('drucker/' + printer.id);
  await page.getByText('Erreichbar über').waitFor();
  await page.getByRole('main').getByRole('link', { name: 'Packplatz Nordhafen' }).waitFor();
});

test('Sperren wirkt sofort und lässt sich aufheben', { skip, timeout: 60_000 }, async () => {
  const computer = (await call('GET', '/computers?q=Talstadt')).items[0];
  await go('computer/' + computer.id);
  await button('Weitere Aktionen').click();
  await page.getByRole('menuitem', { name: 'Sperren' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Sperren' }).click();
  await page.getByText('Gesperrt').first().waitFor();
  assert.equal((await call('GET', '/computers/' + computer.id)).state, 'blocked');
  await page.getByRole('main').getByRole('button', { name: 'Entsperren', exact: true }).click();
  await page.getByRole('main').getByRole('button', { name: 'Entsperren', exact: true }).waitFor({ state: 'detached' }); // der Agent fragt spätestens nach einer Minute wieder
  assert.notEqual((await call('GET', '/computers/' + computer.id)).state, 'blocked');
});

test('Ein verbundener Computer lässt sich nicht einfach löschen, nur sperren und löschen', { skip, timeout: 60_000 }, async () => {
  const { id } = await call('POST', '/computers', { name: 'Leihgerät' });
  const { code } = await call('POST', `/computers/${id}/code`, {});
  const agent = (path, key, body) => fetch(server.url + '/api/v1/agent/' + path, { method: 'POST', headers: { 'Content-Type': 'application/json', ...(key ? { Authorization: 'Bearer ' + key } : {}) }, body: JSON.stringify(body) });
  const { key } = await agent('enroll', null, { code, machine: 'LEIH-1', system: 'Test', version: '0.1.0', protocolMin: 1, protocolMax: 1 }).then(r => r.json());
  await agent('poll', key, { boot: 'leihgeraet1', epoch: 1, number: 1, before: [], protocolMin: 1, protocol: 1, version: '0.1.0', machine: 'LEIH-1', system: 'Test' });
  const refused = await call('POST', '/computers/bulk', { action: 'delete', ids: [id] });
  assert.match(JSON.stringify(refused), /SET-3110/);
  await go('computer/' + id);
  await button('Weitere Aktionen').click();
  await page.getByRole('menuitem', { name: 'Löschen' }).click();
  await page.getByRole('dialog').getByText('ist gerade verbunden').waitFor();
  await page.getByRole('dialog').getByRole('button', { name: 'Sperren und löschen' }).click();
  await page.waitForFunction(() => location.hash === '#/computer');
  assert.equal((await call('GET', '/computers?q=Leihger%C3%A4t')).items.length, 0);
  assert.equal((await agent('poll', key, { boot: 'leihgeraet1', epoch: 1, number: 2, protocolMin: 1, protocol: 1 })).status, 401);
});

test('Treiber in verschiedenen Fassungen fallen auf, Standorte nennen Störungen und Ansprechpartner', { skip, timeout: 60_000 }, async () => {
  await go('computer/treiber');
  await page.getByText('Treiber in verschiedenen Fassungen').waitFor();
  await button('8.2.0 (1)').click();
  await page.settled();
  assert.equal(await page.locator('.list tbody tr').count(), 1);
  await go('standorte');
  await page.getByText('Außenlager Nordhafen').first().click();
  await page.getByText('Jule Petersen, Durchwahl 41').first().waitFor();
  await page.getByText('Kommissionierung für den Norden, Schichtbetrieb').waitFor();
});

test('Alle Seiten passen in jeder Sprache auf 360 px, hell und dunkel', { skip, timeout: 120_000 }, async () => {
  const { items } = await call('GET', '/computers');
  const pending = items.find(c => c.name === 'Linie Auenbach').id, gone = items.find(c => c.name === 'Kühlhaus Nordhafen').id;
  for (const [locale, colorScheme] of [['de', 'dark'], ['en', 'light'], ['es', 'dark'], ['fr', 'light'], ['zh-Hans', 'dark']]) {
    const small = await browser.page({ locale, colorScheme, width: 360, height: 740 });
    await browser.signIn(small, 'admin', server.password());
    for (const route of ['computer', 'computer/neu', `computer/${pending}`, `computer/${pending}/verbinden`, `computer/${gone}`, 'computer/treiber', 'standorte']) {
      await small.evaluate(r => { location.hash = '#/' + r; }, route);
      await small.settled();
      const [width, text] = await small.evaluate(() => [document.documentElement.scrollWidth, document.getElementById('main').innerText]);
      assert.ok(width <= 360, `${locale} ${route}: ${width} px`);
      assert.doesNotMatch(text, /\b(computers|printers|ui|settings)\.[a-zA-Z.]+|\{[a-z]+[,}]/, `${locale} ${route}`);
    }
    small.assertClean();
    await small.context().close();
  }
  page.assertClean();
});
