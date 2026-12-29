// SPDX-License-Identifier: MIT
// Die Kette mit Freigabe auf einem frisch eingerichteten Server, bedient im Browser: Ordner mit Freigabeablauf, Vorlage hochladen und einreichen,
// eine zweite Person gibt frei, Druck aus einer Web-Anwendung und über eine Automatik, Verlauf mit Rückweg, Nachdruck, Rücknahme.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, setUp, startPrinter, startServer, template } from './support.mjs';

const CODE = 'ABCD-EFGH-JKLM';
const PASSWORD = 'orange-tractor-41';
const skip = await missing();
let server, browser, device, chief, frida, otto, folder, file, input;

const go = async (page, route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const dialog = (page) => page.locator('dialog[open]').last();
const press = (name, on) => on.getByRole('button', { name, exact: true }).first().click();
const said = (page, text) => page.locator('.toast-text', { hasText: text }).first().waitFor();
const call = async (page, method, path, body, status = 200) => {
  const r = await page.evaluate(async ([m, p, b]) => {
    const x = await fetch('/api/v1' + p, { method: m, headers: { 'X-Setzerei': '1', 'Content-Type': 'application/json' }, body: b ? JSON.stringify(b) : undefined });
    return { status: x.status, body: x.status === 204 ? null : await x.json() };
  }, [method, path, body]);
  assert.equal(r.status, status, path + ' ' + JSON.stringify(r.body));
  return r.body;
};
const until = async (check, what) => {
  for (const end = Date.now() + 20_000; ;) {
    const value = await check();
    if (value) return value;
    if (Date.now() > end) throw new Error('Kommt nicht: ' + what);
    await new Promise(r => setTimeout(r, 100));
  }
};
const signedIn = async (user, path) => {
  const page = await browser.page({ path });
  await browser.signIn(page, user, PASSWORD);
  await page.locator('.app').waitFor();
  return page;
};
const send = (body) => fetch(server.url + input.path, { method: 'POST', headers: { Authorization: 'Bearer ' + input.key, 'Content-Type': 'application/json' }, body: JSON.stringify(body) }).then(async r => ({ status: r.status, body: await r.json() }));
const upload = async (page, name, content, again = false) => {
  await go(page, 'vorlagen?folder=' + folder);
  await page.locator('[data-focus=upload]').click();
  await dialog(page).locator('input[type=file]').first().setInputFiles([template(name, [content + ' {Artikel}'], { variables: [{ type: 'prompt', name: 'Artikel', prompt: 'Artikelnummer', required: true }] })]);
  await press('Hochladen', dialog(page));
  if (again) await press('Neue Fassung', dialog(page));
  await dialog(page).getByText(/in der Ablage\./).waitFor();
  await dialog(page).getByRole('button', { name: 'Schließen' }).last().click();
};
/** Öffnet den Auftrag im Verlauf, auf dem dieser Wert steht. */
const openJob = async (value) => {
  await go(chief, 'verlauf/auftraege');
  await chief.getByRole('searchbox').first().fill(value);
  await until(async () => await chief.locator('.list tbody tr').count() === 1, 'ein Treffer für ' + value);
  await chief.locator('.list tbody tr').getByRole('link').first().click();
  await chief.getByText(value).first().waitFor();
};
const release = async () => {
  await go(chief, 'vorlagen/datei/' + file);
  const bar = chief.locator('.approval-bar').first();
  await press('Zur Freigabe einreichen', bar);
  await press('Zur Freigabe einreichen', dialog(chief));
  await bar.getByText('Als Nächstes dran: Frida Freigeberin').waitFor();
  await go(frida, 'aufgaben');
  await frida.locator('.list tbody tr', { hasText: 'Prüfschild' }).getByRole('link').first().click();
  await frida.getByRole('heading', { name: 'Prüfschild.plakette', level: 1 }).waitFor();
  await press('Freigeben', frida);
  await press('Freigeben', dialog(frida));
  await said(frida, 'steht jetzt auf „Freigegeben“');
};

before(async () => {
  if (skip) return;
  [server, device] = await Promise.all([startServer({ setupCode: CODE }), startPrinter()]);
  browser = await openBrowser(server.url);
  chief = await browser.page();
  await setUp(chief, { code: CODE, password: PASSWORD });
  const roles = (await call(chief, 'GET', '/roles?limit=50')).items;
  for (const [userName, displayName, role] of [['frida', 'Frida Freigeberin', 'approver'], ['otto', 'Otto Bediener', null]]) {
    await call(chief, 'POST', '/users', { userName, displayName, password: PASSWORD, passwordChangeRequired: false, roleIds: role ? [roles.find(r => r.builtIn === role).id] : [] }, 201);
  }
  await call(chief, 'POST', '/printers', { name: 'Tor 1', connection: 'network', address: device.address, language: 'zpl' }, 201);
  folder = (await call(chief, 'POST', '/library/folders', { parentId: null, name: 'Geprüft' }, 201)).id;
  [frida, otto] = [await signedIn('frida', '#/uebersicht'), await signedIn('otto', '')];
});
after(async () => { await browser?.close(); await server?.stop(); await device?.stop(); });

test('Ordner mit Freigabe: hochladen, einreichen, eine andere Person gibt frei', { skip, timeout: 120_000 }, async () => {
  await go(chief, 'vorlagen?folder=' + folder);
  await chief.locator('[data-focus=folder-more]').click();
  await chief.getByRole('menuitem', { name: 'Freigabeablauf …' }).click();
  await dialog(chief).getByText('Ein eigener Ablauf').click();
  await dialog(chief).locator('[name=workflowId]').selectOption({ label: 'Freigabe mit Rücknahme' });
  await press('Speichern', dialog(chief));
  await chief.getByText('Mit Freigabe', { exact: true }).first().waitFor();
  await upload(chief, 'Prüfschild', 'Erste');
  file = (await call(chief, 'GET', '/library/files?deep=true&limit=10')).items.find(f => f.name === 'Prüfschild.plakette').id;
  await go(chief, 'druck/' + file);
  await chief.getByText(/nicht freigegeben/).first().waitFor();
  await release();
});

test('Web-Anwendung: Otto sieht nur sie und druckt', { skip, timeout: 120_000 }, async () => {
  const printer = (await call(chief, 'GET', '/printers')).items[0].id;
  const person = (await call(chief, 'GET', '/users?q=otto')).items[0].id;
  const app = await call(chief, 'POST', '/webapps', { name: 'Prüfplatz', draft: { sources: [{ kind: 'file', id: file }], printers: { printerIds: [printer] }, options: { reprint: true } } }, 201);
  await chief.evaluate(async ([id, version, user]) => (await fetch(`/api/v1/webapps/${id}/members`, { method: 'PUT', headers: { 'X-Setzerei': '1', 'Content-Type': 'application/json', 'If-Match': `"${version}"` }, body: JSON.stringify({ members: [{ kind: 'user', id: user }] }) })).status, [app.id, app.version, person]);
  await go(chief, 'anwendungen/' + app.id);
  await press('Veröffentlichen', chief);
  await chief.getByText('Veröffentlicht', { exact: true }).first().waitFor();

  await go(otto, 'drucken').catch(() => {});
  await otto.reload();
  await otto.getByLabel('Artikelnummer').or(otto.getByText('Prüfplatz').first()).first().waitFor();
  if (!await otto.getByLabel('Artikelnummer').count()) await otto.getByText('Prüfplatz').first().click();
  await otto.getByLabel('Artikelnummer').fill('W-100');
  await otto.getByRole('button', { name: /^Drucken/ }).click();
  await otto.locator('.run-result').getByText('1 Etikett auf Tor 1').waitFor();
  await until(() => device.jobs.length === 1, 'Druckdaten der Web-Anwendung');
  assert.match(device.jobs[0].text, /Erste W-100/);
});

test('Automatik: ein Programm schickt Daten, das Etikett kommt heraus', { skip, timeout: 120_000 }, async () => {
  await go(chief, 'automatisierung-neu');
  await chief.locator('[data-preset=http]').click();
  await chief.locator('[name=name]').fill('Lagerverwaltung');
  const next = (title) => press('Weiter', chief).then(() => chief.locator('.wiz-title').filter({ hasText: title }).waitFor());
  await next('Daten');
  await press('Text einfügen', chief);
  await dialog(chief).getByRole('textbox').fill('{"Artikel":"A-1"}');
  await press('Übernehmen', dialog(chief));
  await next('Druck');
  await press('Vorlage wählen', chief);
  await dialog(chief).getByPlaceholder('Suchen').fill('Prüfschild');
  await dialog(chief).getByText(/^Prüfschild(\.plakette)?$/).first().click();
  await press('OK', dialog(chief));
  await chief.getByRole('combobox', { name: 'Drucker' }).selectOption({ label: 'Tor 1' });
  await chief.getByText('1 Datensatz, 1 Druckauftrag, 1 Etikett').waitFor();
  await next('Start');
  await chief.getByRole('radio', { name: /Gleich drucken/ }).check();
  await press('Fertigstellen', chief);
  await dialog(chief).getByText('Schlüssel für „Lagerverwaltung“').waitFor();
  const text = await dialog(chief).innerText();
  input = { key: /sta_[\w-]+/.exec(text)[0], path: /\/api\/v1\/inputs\/\w+/.exec(text)[0] };
  await press('Ich habe den Schlüssel gespeichert', dialog(chief));
  await chief.getByRole('heading', { name: 'Lagerverwaltung', level: 1 }).waitFor(); // vorher ist sie noch nicht aktiv
  const answer = await send({ Artikel: 'A-200' });
  assert.deepEqual([answer.status, answer.body.state], [200, 'done'], JSON.stringify(answer.body));
  await until(() => device.jobs.length === 2, 'Druckdaten der Automatik');
  assert.match(device.jobs[1].text, /Erste A-200/);
});

test('Verlauf nennt beide Quellen mit Rückweg; der Nachdruck bleibt bei der freigegebenen Fassung', { skip, timeout: 120_000 }, async () => {
  for (const [value, name, heading] of [['W-100', 'Prüfplatz', /Prüfplatz/], ['A-200', 'Lagerverwaltung', /Lagerverwaltung/]]) {
    await openJob(value);
    await chief.locator('.page').getByRole('link', { name: new RegExp(name) }).first().click();
    await chief.getByRole('heading', { name: heading, level: 1 }).waitFor();
  }
  // „Verwendet in“ an der Vorlage nennt beide
  await go(chief, 'vorlagen/datei/' + file);
  for (const name of ['Prüfplatz', 'Lagerverwaltung']) await chief.getByRole('link', { name }).first().waitFor();

  await openJob('A-200');
  await press('Nachdrucken', chief);
  await dialog(chief).getByLabel('Grund').fill('Schild verkratzt');
  await press('Nachdrucken', dialog(chief));
  await until(() => device.jobs.length === 3, 'Nachdruck');
  assert.match(device.jobs[2].text, /Erste A-200/);
});

test('Neue Fassung gilt erst mit der Freigabe, eine zurückgenommene druckt nirgends und beide Wege sagen, warum', { skip, timeout: 150_000 }, async () => {
  await upload(chief, 'Prüfschild', 'Zweite', true);
  await send({ Artikel: 'A-300' });
  await until(() => device.jobs.length === 4, 'Druck vor der Freigabe');
  assert.match(device.jobs[3].text, /Erste A-300/);
  await release();
  await send({ Artikel: 'A-400' });
  await until(() => device.jobs.length === 5, 'Druck nach der Freigabe');
  assert.match(device.jobs[4].text, /Zweite A-400/);

  await go(frida, 'vorlagen/datei/' + file);
  await press('Freigabe zurücknehmen', frida.locator('.approval-bar').first());
  await dialog(frida).locator('textarea').fill('Angabe falsch');
  await press('Freigabe zurücknehmen', dialog(frida));
  await said(frida, 'steht jetzt auf „Zurückgenommen“');
  await otto.reload();
  await otto.getByText(/Freigabe von „Prüfschild.*zurückgenommen/).first().waitFor();
  const answer = await send({ Artikel: 'A-500' });
  assert.equal(answer.status >= 400, true, JSON.stringify(answer.body));
  await go(chief, 'automatisierung-ausfuehrungen');
  await chief.locator('tbody').getByText('Gescheitert', { exact: true }).first().click();
  await chief.getByText(/Freigabe von „Prüfschild.*zurückgenommen/).first().waitFor();
  assert.equal(device.jobs.length, 5);
  for (const page of [chief, frida, otto]) page.assertClean([401, 409, 422]);
});
