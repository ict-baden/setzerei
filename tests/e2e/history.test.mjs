// SPDX-License-Identifier: MIT
// Verlauf, Auswertung, Alarme, E-Mail und Archiv in der Demo. Mailserver und Webhook-Ziel sind Attrappen auf 127.0.0.1.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createServer as createHttp } from 'node:http';
import { createServer } from 'node:net';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page, smtp, hook;
const mails = [];
const calls = [];

/** Nimmt jede Nachricht an und hebt sie auf. */
function fakeSmtp() {
  return createServer(socket => {
    let data = null;
    let rest = '';
    socket.setEncoding('utf8');
    socket.on('error', () => {});
    socket.write('220 test\r\n');
    socket.on('data', (chunk) => {
      const lines = (rest + chunk).split('\r\n');
      rest = lines.pop();
      for (const line of lines) {
        if (data !== null) {
          if (line === '.') { mails.push(data); data = null; socket.write('250 ok\r\n'); } else data += line + '\n';
        } else if (/^DATA/i.test(line)) { data = ''; socket.write('354 go\r\n'); }
        else if (/^QUIT/i.test(line)) { socket.write('221 bye\r\n'); socket.end(); }
        else socket.write('250 ok\r\n');
      }
    });
  });
}

const listen = (s) => new Promise(resolve => s.listen(0, '127.0.0.1', () => resolve(s.address().port)));

before(async () => {
  if (skip) return;
  smtp = fakeSmtp();
  await listen(smtp);
  hook = createHttp((request, response) => {
    let body = '';
    request.on('data', d => { body += d; });
    request.on('end', () => { calls.push({ headers: request.headers, body }); response.end(); });
  });
  await listen(hook);
  server = await startServer({ demo: true });
  browser = await openBrowser(server.url);
  page = await browser.page({ path: '#/uebersicht' });
  await browser.signIn(page, 'admin', server.password());
  await page.locator('.app').waitFor();
});
after(async () => { await browser?.close(); await server?.stop(); smtp?.close(); hook?.close(); });

const go = async (route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const dialog = () => page.getByRole('dialog');
const button = (name) => page.getByRole('button', { name, exact: true });
/** Speichert und wartet auf die Antwort; der Hinweis „Gespeichert“ könnte noch vom vorigen Mal stehen. */
const save = async () => {
  await Promise.all([page.waitForResponse(r => r.request().method() === 'PUT' && r.ok()), button('Speichern').click()]);
  await button('Speichern').waitFor({ state: 'hidden' });
};
const until = async (check, what) => { for (let i = 0; !check(); i++) { if (i > 100) throw new Error('Kommt nicht: ' + what); await page.waitForTimeout(100); } };

test('Übersicht: Zahlen des Tages führen in die passende Liste', { skip, timeout: 60_000 }, async () => {
  await go('uebersicht');
  await page.getByRole('heading', { name: 'Etiketten der letzten 14 Tage' }).waitFor();
  await page.getByText('Warteschlangen', { exact: true }).waitFor();
  await page.locator('.stat').filter({ hasText: 'Wartende Aufträge' }).click();
  await page.getByRole('heading', { name: 'Warteschlangen' }).waitFor();
  await page.getByRole('row', { name: /Prüfplatz/ }).waitFor();
  await go('uebersicht');
  await page.locator('.stat').filter({ hasText: 'Fehler heute' }).click();
  await page.getByRole('heading', { name: 'Druckaufträge' }).waitFor();
  assert.equal(await page.getByRole('row', { name: /Gesendet|Gedruckt|Eingereiht/ }).count(), 0);
});

test('Druckaufträge: Suche in gedruckten Werten, Filter nach Drucker, Einzelheiten, Blättern', { skip, timeout: 60_000 }, async () => {
  await go('verlauf/auftraege');
  await page.locator('[data-focus="filter:printer"]').click();
  await page.getByRole('checkbox', { name: /Linie 1 Typenschild/ }).check();
  await page.keyboard.press('Escape');
  await page.getByRole('row', { name: /Versand Tor/ }).first().waitFor({ state: 'detached' });
  assert.match(decodeURIComponent(decodeURIComponent(page.url())), /Linie 1 Typenschild/, 'der Name steht in der Adresse');
  await go('verlauf/auftraege?state=printed');
  await page.getByRole('row', { name: /Artikeletikett/ }).getByRole('link').first().click();
  await page.getByText('Bezeichnung').first().waitFor();
  const article = await page.locator('.with-aside').getByText(/^FM-10\d{3}$/).first().textContent();
  await go('verlauf/auftraege');
  await page.getByRole('searchbox').first().fill(article);
  await page.getByRole('row', { name: /Versandetikett/ }).first().waitFor({ state: 'detached' });
  assert.ok(await page.getByRole('row', { name: /Artikeletikett/ }).count() > 0, 'ein gedruckter Wert findet den Auftrag');
});

test('Druckaufträge: Export und Liste zum Drucken', { skip, timeout: 60_000 }, async () => {
  await go('verlauf/auftraege?state=failed');
  await page.getByRole('button', { name: 'Exportieren' }).click();
  const [download] = await Promise.all([page.waitForEvent('download'), page.getByRole('menuitem', { name: /CSV/ }).click()]);
  const csv = readFileSync(await download.path(), 'utf8');
  assert.match(csv, /Gescheitert/);
  assert.doesNotMatch(csv, /⟦|history\./);
  await button('Als Liste zum Drucken').click();
  await page.locator('.print-list tbody tr').first().waitFor();
  await page.getByText(/Zustand: Gescheitert/).waitFor();
  assert.match(await page.locator('.print-list tbody').first().innerText(), /ERP|Lena Hoffmann|Frank Seidel|System/, 'mit Namen der Person');
  assert.doesNotMatch(await page.locator('.page').innerText(), /^null$/m);
});

test('Fehler erledigen: Anmerkung steht danach an der Meldung', { skip, timeout: 60_000 }, async () => {
  await go('verlauf/fehler?status=open');
  await page.getByRole('row', { name: /Versandetikett \d+/ }).first().getByText(/Versandetikett \d+/).click();
  await page.locator('.split, .page').getByRole('button', { name: 'Als erledigt kennzeichnen' }).last().click();
  await dialog().locator('[name=comment]').fill('Netzteil war lose');
  await dialog().getByRole('button', { name: 'Als erledigt kennzeichnen' }).click();
  await page.getByText('Netzteil war lose').first().waitFor();
});

test('Auswertung: Tag anklicken, Rangfolge, weiter zu den Aufträgen, Export', { skip, timeout: 60_000 }, async () => {
  await go('auswertung');
  await page.getByRole('tab', { name: 'Drucker', exact: true }).click();
  await button('Rangfolge').click();
  await page.locator('.rank-row').filter({ hasText: 'Linie 3 Karton' }).waitFor();
  await button('Exportieren').click();
  const [download] = await Promise.all([page.waitForEvent('download'), dialog().getByRole('button', { name: 'Exportieren' }).click()]);
  assert.match(readFileSync(await download.path(), 'utf8'), /Linie 3 Karton/);
  await page.getByRole('row', { name: /Linie 3 Karton/ }).getByRole('button').last().click();
  const item = page.getByRole('menuitem', { name: 'Druckaufträge ansehen' });
  if (await item.count()) await item.click();
  await page.getByRole('heading', { name: 'Druckaufträge' }).waitFor();
  assert.equal(await page.getByRole('row', { name: /Versand Tor/ }).count(), 0);
});

test('Mailserver einrichten, Testmail, Alarmregel mit freier Adresse und Webhook, Testalarm kommt an', { skip, timeout: 90_000 }, async () => {
  await go('verwaltung/einstellungen/operations.mail');
  await page.locator('[name=host]').fill('127.0.0.1');
  await page.locator('[name=port]').fill(String(smtp.address().port));
  await page.locator('[name=security]').selectOption({ label: 'Keine' });
  await page.locator('[name=senderAddress]').fill('setzerei@example.com');
  // die Testmail nimmt die Angaben oben, bevor sie gespeichert sind
  await button('Testmail senden').click();
  await dialog().locator('[name=to]').fill('pruefer@example.com');
  await dialog().getByRole('button', { name: 'Senden', exact: true }).click();
  await until(() => mails.length === 1, 'Testmail');
  assert.match(mails[0], /To: .*pruefer@example\.com/);
  await page.keyboard.press('Escape');
  await save();

  await go('verwaltung/webhooks');
  await button('Ziel eintragen').click();
  await dialog().locator('[name=name]').fill('Leitstand');
  await dialog().locator('[name=url]').fill(`http://127.0.0.1:${hook.address().port}/alarm`);
  await dialog().getByRole('button', { name: 'Anlegen' }).click();
  const secret = await dialog().locator('[data-secret=webhook]').textContent();
  assert.ok(secret.length > 20);
  await dialog().getByRole('button', { name: 'Ich habe das Geheimnis gesichert' }).click();

  await go('verwaltung/alarme/neu');
  await page.locator('[name=name]').fill('Alles Wichtige');
  await page.getByRole('combobox', { name: 'Empfänger' }).fill('leitstand@example.com');
  await page.keyboard.press('Enter');
  await page.getByRole('checkbox', { name: /Leitstand/ }).check();
  await button('Anlegen').click();
  await page.getByRole('heading', { name: 'Alles Wichtige' }).waitFor();
  await button('Testalarm senden').click();
  await dialog().getByRole('button', { name: 'Testalarm senden' }).click();
  // die Regel meldet zugleich echte Störungen der Demo; der Testalarm ist gekennzeichnet
  const sample = () => calls.find(c => JSON.parse(c.body).kind === 'test');
  await until(() => sample() && mails.some(m => /To: .*leitstand@example\.com/.test(m)), 'Testalarm');
  assert.ok(Object.keys(sample().headers).some(n => /signature/i.test(n)), 'der Aufruf ist signiert');
  assert.doesNotMatch(sample().body, new RegExp(secret));
  await page.keyboard.press('Escape');
  await go('verlauf/alarme');
  await page.getByRole('row', { name: /Alles Wichtige/ }).getByText('Zugestellt').first().waitFor();
});

test('Archiv: kurze Frist lagert aus, Zurückholen bringt die Aufträge wieder', { skip, timeout: 90_000 }, async () => {
  await go('verwaltung/einstellungen/history.retention');
  await page.locator('[name=jobsDays]').fill('30');
  await save();
  await go('verwaltung/archiv');
  await button('Jetzt aufräumen').click();
  if (await dialog().count()) await dialog().getByRole('button').last().click();
  const row = page.locator('.page tbody tr').first();
  await row.waitFor({ timeout: 30_000 });
  await row.getByRole('button').last().click();
  await page.getByRole('menuitem', { name: 'In den Verlauf zurückholen' }).click();
  if (await dialog().count()) await dialog().getByRole('button').last().click();
  await row.getByText('Zurückgeholt', { exact: true }).waitFor({ timeout: 30_000 });
  await go('verlauf/auftraege?sort=createdAt');
  await page.locator('.page tbody tr').first().getByRole('link').click();
  await page.getByText('Aus dem Archiv').first().waitFor();
});

test('Menü geht mit der Seite zu', { skip, timeout: 60_000 }, async () => {
  await go('verlauf/auftraege');
  await page.getByRole('button', { name: /Alle Einträge/ }).click();
  await page.getByRole('menu').waitFor();
  await go('auswertung');
  assert.equal(await page.getByRole('menu').count(), 0);
});

test('Bedienerin sieht den Verlauf, aber keine Regeln und keine Mail', { skip, timeout: 60_000 }, async () => {
  const lena = await browser.page({ path: '#/uebersicht' });
  await browser.signIn(lena, 'lena', server.password());
  await lena.locator('.app').waitFor();
  await lena.settled();
  await lena.locator('.nav, nav').first().getByText('Verlauf', { exact: true }).waitFor();
  await lena.evaluate(() => { location.hash = '#/verwaltung/alarme'; });
  await lena.getByRole('heading', { name: /Zugriff|Recht/ }).waitFor();
  lena.assertClean([401]);
  page.assertClean([401]);
});
