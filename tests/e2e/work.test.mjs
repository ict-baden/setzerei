// SPDX-License-Identifier: MIT
// Arbeitsabläufe in der Demo über Seiten hinweg: Material und Druckerwahl, wartende Aufträge, Fokus nach jedem Schritt, Meldungen ohne
// Platzhalter, Rückfragen und Hinweise je Rolle. Gedruckt wird auf die simulierten Drucker der Demo auf 127.0.0.1.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page;
const printers = {};
const templates = {};

const get = (path, p = page) => p.evaluate(async x => (await fetch('/api/v1' + x)).json(), path);
/** Öffnet eine Seite; Eingaben auf der alten verwirft die Nachfrage. */
const go = async (route, p = page) => {
  await p.evaluate(r => { location.hash = '#/' + r; }, route);
  const discard = p.getByRole('dialog').getByRole('button', { name: 'Verwerfen' });
  if (await discard.isVisible()) await discard.click();
  await p.settled();
};
const dialog = () => page.getByRole('dialog');
const button = (name, p = page) => p.getByRole('button', { name, exact: true });
const said = (text) => page.locator('.toast-text', { hasText: text }).first();
/** Name des Felds oder Text des Elements, auf dem der Fokus steht. */
const focused = (p = page) => p.evaluate(() => { const e = /** @type {any} */ (document.activeElement); return e.name || (e.tagName + ' ' + (e.innerText || '').trim().split('\n')[0]).trim(); });
const until = async (what, read, wanted) => {
  let seen;
  for (let i = 0; i < 60; i++) { seen = await read(); if (seen === wanted) return; await page.waitForTimeout(100); }
  assert.equal(seen, wanted, what);
};
const signedIn = async (name, o = {}) => {
  const p = await browser.page(o);
  await browser.signIn(p, name, server.password());
  await p.locator('.app').waitFor();
  await p.settled();
  return p;
};
/** Inhalt einer Datei der Ablage. */
const bytesOf = async (id) => Buffer.from(await page.evaluate(async x => [...new Uint8Array(await (await fetch('/api/v1/library/files/' + x + '/content')).arrayBuffer())], id));

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  browser = await openBrowser(server.url);
  page = await signedIn('admin');
  for (const x of (await get('/print/printers')).items) printers[x.name] = x.id;
  for (const x of (await get('/print/templates?limit=200')).items) templates[x.name] = x.id;
});
after(async () => { await browser?.close(); await server?.stop(); });

test('Vorlage wählen: Bilder, zuletzt gedruckte, sortieren, Eingabetaste öffnet den ersten Treffer', { skip, timeout: 60_000 }, async () => {
  await go('druck');
  await page.locator('.list tbody .thumb img').first().waitFor();
  assert.ok(await page.locator('.print-recent a').count() > 0);
  const names = () => page.locator('.list tbody .file-name').allTextContents();
  const sorted = (list) => [...list].sort((a, b) => a.localeCompare(b, 'de'));
  await page.getByRole('columnheader', { name: 'Vorlage' }).getByRole('button').click();
  await until('nach Namen', async () => (await names()).join() === sorted(await names()).join(), true);

  await page.locator('.list input[type=search]').fill('Typensch');
  await page.keyboard.press('Enter'); // sofort, noch bevor die Treffer da sind
  await page.getByRole('heading', { name: 'Typenschild', level: 1 }).waitFor();
  await page.settled();
  assert.equal(new URL(page.url()).hash.split('?')[0], '#/druck/' + templates.Typenschild);
});

test('Suche ohne Treffer: Eingabetaste bleibt auf der Seite, Zuletzt gedruckt macht Platz', { skip, timeout: 60_000 }, async () => {
  await go('druck');
  await page.locator('.list input[type=search]').fill('gibtesnicht');
  await page.keyboard.press('Enter');
  await page.locator('.print-recents').waitFor({ state: 'hidden' });
  await page.settled();
  assert.equal(new URL(page.url()).hash.split('?')[0], '#/druck');
});

test('Anderes Material im Drucker: passende zuerst, Warnung, Wechsel mit einem Klick', { skip, timeout: 60_000 }, async () => {
  await go('druck/' + templates.Versandetikett);
  const select = page.locator('[name=printer]');
  const chosen = () => select.evaluate(e => /** @type {any} */ (e).selectedOptions[0].textContent);
  assert.doesNotMatch(await chosen(), /Anderes Material/);
  assert.equal(await page.locator('.print-media .notice').count(), 0);
  const options = await select.locator('option').allTextContents();
  const first = options.findIndex(x => x.includes('Anderes Material'));
  assert.ok(first > 0 && options.slice(first).every(x => x.includes('Anderes Material')), options.join(' | '));

  await go(`druck/${templates.Versandetikett}?drucker=${printers['Linie 1 Typenschild']}`);
  const warning = page.locator('.print-media .notice');
  await warning.getByText('Das Etikett braucht 100 × 150 mm.').waitFor();
  assert.match(await warning.textContent(), /70 × 40 mm/);
  await warning.getByRole('button').click();
  await warning.waitFor({ state: 'detached' });
  assert.equal(await focused(), 'printer');
  assert.doesNotMatch(await chosen(), /Anderes Material/);
});

test('Der Drucker wird je Vorlage gemerkt', { skip, timeout: 60_000 }, async () => {
  const chosen = () => page.locator('[name=printer]').evaluate(e => /** @type {any} */ (e).selectedOptions[0].textContent.split(' – ')[0]);
  await go('druck/' + templates.Typenschild);
  assert.equal(await chosen(), 'Linie 1 Typenschild', 'bereit und mit passendem Material');
  await page.locator('[name=printer]').selectOption({ label: 'Linie 4 Altgerät' });
  await button('Drucken').last().click();
  await page.locator('.print-result').waitFor();
  await go('druck/' + templates.Versandetikett);
  assert.notEqual(await chosen(), 'Linie 4 Altgerät');
  await go('druck/' + templates.Typenschild);
  assert.equal(await chosen(), 'Linie 4 Altgerät');
});

test('Fokus: erstes Feld beim Öffnen und nach dem Druck, mit markiertem Inhalt', { skip, timeout: 60_000 }, async () => {
  await go('druck');
  await page.locator('.list tbody tr', { hasText: 'Versandetikett' }).click();
  await page.getByRole('heading', { name: 'Versandetikett', level: 1 }).waitFor();
  await page.settled();
  const field = await page.getByLabel('Firma oder Name').getAttribute('name');
  assert.equal(await focused(), field);
  await page.keyboard.press('Control+a');
  await page.keyboard.type('Gärtnerei Lindenhof');
  await button('Drucken').last().focus();
  await page.keyboard.press('Enter');
  await page.locator('.print-result').waitFor();
  await until('Fokus nach dem Druck', focused, field);
  await page.keyboard.type('Bäckerei Kornfeld');
  assert.equal(await page.getByLabel('Firma oder Name').inputValue(), 'Bäckerei Kornfeld');
});

test('Meldungen nennen die Beschriftung des Felds, nicht die Variable', { skip, timeout: 60_000 }, async () => {
  const info = await get('/print/form?template=' + templates.Versandetikett);
  const hidden = info.fields.filter(f => f.label !== f.name).map(f => f.name);
  assert.ok(hidden.length > 0);
  await go('druck/' + templates.Versandetikett);
  await page.getByLabel('Gewicht in kg').fill('999');
  await page.getByLabel('Sendungsnummer').fill('12');
  await button('Drucken').last().click();
  await page.locator('.print-form .field-error:visible').first().waitFor();
  const text = await page.locator('.print-form').innerText();
  for (const name of hidden) assert.ok(!new RegExp('[„“«]\\s?' + name + '\\b').test(text), name + ' in: ' + text);
});

test('Anhalten fragt nach dem Grund; wartende Aufträge und die Warteschlange nennen ihn', { skip, timeout: 60_000 }, async () => {
  const at = printers['Versand Tor 1'];
  await go('warteschlangen/' + at);
  await button('Warteschlange anhalten').click();
  await dialog().locator('[name=reason]').fill('Rolle wird gewechselt');
  await dialog().locator('button[type=submit]').click();
  await page.locator('.page').getByText('Grund: Rolle wird gewechselt').waitFor();
  assert.match(await page.locator('.notice', { hasText: 'Rolle wird gewechselt' }).textContent(), /Von Anna Berger am/);

  await go(`druck/${templates.Versandetikett}?drucker=${at}`);
  await button('Drucken').last().click();
  const result = page.locator('.print-result');
  await result.getByText('Wartet: Die Warteschlange ist angehalten.').waitFor();
  await result.getByText('Grund: Rolle wird gewechselt').waitFor();
  await result.getByRole('button', { name: 'Drucker wechseln' }).click();
  await dialog().locator('[name=printer]').waitFor();
  const offered = await dialog().locator('[name=printer] option').allTextContents();
  assert.ok(offered.some(x => x.startsWith('Linie 1 Typenschild') && x.includes('Anderes Material')), offered.join(' | '));
  assert.ok(!offered[0].includes('Anderes Material'), 'passende zuerst');
  await page.keyboard.press('Escape');
  await result.getByRole('link', { name: 'Auftrag anzeigen' }).click();
  await page.settled();
  await page.locator('.notice', { hasText: 'Wartet:' }).getByText('Grund: Rolle wird gewechselt').waitFor();

  await go('warteschlangen/' + at);
  await button('Warteschlange fortsetzen').click();
  await button('Warteschlange anhalten').waitFor();
  await page.getByText('Grund: Rolle wird gewechselt').waitFor({ state: 'detached' });
});

test('Unklaren Ausgang eintragen lässt den Fokus auf der Seite', { skip, timeout: 60_000 }, async () => {
  const id = (await get('/print/jobs?limit=100')).items.find(x => x.job.state === 'unclear').job.id;
  await go('auftraege/' + id);
  await button('Wurde gedruckt').focus();
  await page.keyboard.press('Enter');
  await page.getByText('Ergebnis eingetragen von').waitFor();
  await page.settled();
  assert.ok(await page.evaluate(() => document.activeElement !== document.body && !!document.activeElement?.closest('#main')));
});

test('Ablage: Fokus auf dem neuen Ordner, eine Zeile statt großem Hinweis, „Drucken“ genau einmal', { skip, timeout: 60_000 }, async () => {
  await go('vorlagen');
  await page.getByText('Keine Dateien direkt in diesem Ordner.').waitFor();
  assert.equal(await page.locator('.list .empty').count(), 0);
  await page.locator('.folder-card', { hasText: 'Versand' }).focus();
  await page.keyboard.press('Enter');
  await page.getByRole('heading', { name: 'Versand', level: 1 }).waitFor();
  await page.settled();
  assert.equal(await focused(), 'H1 Versand');

  await page.locator('.list tbody tr', { hasText: 'Versandetikett.plakette' }).getByRole('button').last().click();
  assert.equal(await page.getByRole('menuitem', { name: 'Drucken', exact: true }).count(), 1);
  await page.keyboard.press('Escape');
  await go('vorlagen/datei/' + templates.Versandetikett);
  assert.equal(await page.locator('.page').getByRole('button', { name: 'Drucken', exact: true }).or(page.locator('.page').getByRole('link', { name: 'Drucken', exact: true })).count(), 1);
});

test('Einchecken und neue Fassung: Meldung mit Name und Fassung, Gründe einer Ablehnung im Dialog', { skip, timeout: 90_000 }, async () => {
  const files = (await get('/library/files?deep=true&limit=200')).items;
  const address = files.find(f => f.name === 'Adressaufkleber.plakette');
  const other = await bytesOf(files.find(f => f.name === 'Palettenetikett.plakette').id);
  const more = async (name) => { await button('Weitere Aktionen').first().click(); await page.getByRole('menuitem', { name }).click(); };
  await go('vorlagen/datei/' + address.id);
  await button('Auschecken').click();
  await button('Einchecken').click();
  await dialog().getByRole('button', { name: 'Einchecken', exact: true }).click();
  await said('Adressaufkleber.plakette: Sperre beendet, keine neue Fassung').waitFor();

  await more(/Neue Fassung hochladen/);
  await dialog().locator('input[type=file]').setInputFiles([{ name: 'neu.plakette', mimeType: 'application/octet-stream', buffer: other }]);
  await dialog().locator('button[type=submit], .btn-primary').last().click();
  await said(/Adressaufkleber\.plakette.*1\.1/).waitFor();

  await more(/Neue Fassung hochladen/);
  await dialog().locator('input[type=file]').setInputFiles([{ name: 'kaputt.plakette', mimeType: 'application/octet-stream', buffer: Buffer.from('das ist keine Vorlage') }]);
  await dialog().locator('button[type=submit], .btn-primary').last().click();
  await dialog().getByRole('alert').first().waitFor();
  assert.doesNotMatch(await dialog().innerText(), /[{}⟦⟧]/);
  await page.keyboard.press('Escape');
  if (await button('Verwerfen').isVisible().catch(() => false)) await button('Verwerfen').click();
});

test('Tabelle ohne Pflichtspalte: einmal oben mit Namen, nicht je Zeile', { skip, timeout: 60_000 }, async () => {
  await go('drucker/hinzufuegen?weg=tabelle');
  await page.locator('input[type=file]').setInputFiles({ name: 'drucker.csv', mimeType: 'text/csv', buffer: Buffer.from('Name;Adresse;Farbe\nHalle A;127.0.0.1:21;rot\nHalle B;127.0.0.1:22;blau\n') });
  await page.getByText('In der Tabelle fehlt die Pflichtspalte Druckersprache.').waitFor();
  assert.match(await page.locator('.notice', { hasText: 'Unbekannte Spalten' }).textContent(), /Noch möglich sind: .*Druckersprache/);
  assert.equal(await page.locator('.import-table .field-error', { hasText: 'ausfüllen' }).count(), 0);
  await page.reload();
  await page.settled();
});

test('Auswertung nach Personen ist ausgeschaltet: ruhiger Hinweis mit Weg zur Einstellung', { skip, timeout: 60_000 }, async () => {
  await go('auswertung?by=person');
  await page.getByText('Die Auswertung nach Personen ist ausgeschaltet').waitFor();
  assert.equal(await page.locator('.page .notice-error').count(), 0);
  await button('Einstellung öffnen').click();
  await page.settled();
  assert.match(page.url(), /einstellungen\/history\.recording/);
});

test('Wer nur eigene Aufträge sieht: Zahlen aller Benutzer führen nicht in die eigene Liste', { skip, timeout: 60_000 }, async () => {
  const role = await page.evaluate(async () => {
    const send = async (path, body) => (await fetch('/api/v1' + path, { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Setzerei': '1' }, body: JSON.stringify(body) }));
    const r = await send('/roles', { name: 'Nur eigene', permissions: ['overview.view', 'history.viewOwn', 'print.submit'] });
    const created = await r.json();
    const u = await send('/users', { userName: 'paula', displayName: 'Paula Sommer', password: 'Etikett-Rolle-4711', roleIds: [created.id], passwordChangeRequired: false });
    return [r.status, u.status, u.ok ? '' : await u.text()];
  });
  assert.deepEqual(role.slice(0, 2), [201, 201], role[2]);
  const own = await browser.page();
  await browser.signIn(own, 'paula', 'Etikett-Rolle-4711');
  await own.locator('.app').waitFor();
  await go('uebersicht', own);
  const tile = own.locator('.stat', { hasText: 'Heute gedruckt' });
  await tile.getByText(/alle Benutzer/).waitFor();
  assert.equal(await tile.evaluate(e => !!e.closest('a') || !!e.querySelector('a')), false);
  await go('uebersicht');
  assert.equal(await page.locator('.stat', { hasText: 'Heute gedruckt' }).evaluate(e => !!e.closest('a') || !!e.querySelector('a')), true);
  own.assertClean([401]);
});

const ROUTES = ['uebersicht', 'vorlagen', 'vorlagen/papierkorb', 'beobachtet', 'verbinden', 'aufgaben', 'aufgaben?show=drafts', 'aufgaben?show=scheduled', 'aufgaben?show=open', 'freigabe/ablaeufe', 'druck', 'auftraege', 'warteschlangen', 'drucker', 'drucker/gruppen', 'drucker/profile', 'drucker/hinzufuegen', 'benutzer', 'benutzer/gruppen', 'benutzer/rollen', 'benutzer/sitzungen',
  'benutzer/api-zugaenge', 'benutzer/programme', 'benutzer/geraete', 'benutzer/anmeldedienste', 'daten/variablen', 'daten/verbindungen', 'daten/ersetzungen', 'verlauf/auftraege', 'verlauf/fehler', 'verlauf/aktivitaeten', 'auswertung', 'verwaltung/verlauf',
  'verwaltung/einstellungen', 'verwaltung/alarme', 'verwaltung/mail', 'verwaltung/archiv', 'verwaltung/mitteilungen', 'verwaltung/aufgaben', 'verwaltung/abgleich', 'verwaltung/abgleich/laeufe', 'verwaltung/speicher',
  'vorlagen/uebernahmen', 'auswertung/drucker', 'konto', 'info'];
for (const user of ['admin', 'greta', 'viktor']) {
  test(`Kein „null“, „undefined“ oder offener Platzhalter auf einer Seite (${user})`, { skip, timeout: 180_000 }, async () => {
    const view = user === 'admin' ? page : await signedIn(user);
    const details = [...Object.values(printers).slice(0, 2).map(x => 'drucker/' + x), 'warteschlangen/' + printers['Versand Tor 2'], 'druck/' + templates.Versandetikett, 'vorlagen/datei/' + templates.Versandetikett, 'vorlagen/datei/' + templates.Typenschild + '?tab=approval', 'aufgaben/' + templates.Typenschild];
    for (const route of [...ROUTES, ...details]) {
      await go(route, view);
      const bad = await view.evaluate(() => {
        const out = [];
        const walk = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
        while (walk.nextNode()) {
          const text = walk.currentNode.nodeValue.trim();
          if (/^(null|undefined|NaN|\[object .*\])$/.test(text) || /⟦|\{(name|count|revision|reason|at)\}/.test(text)) out.push(text);
        }
        return out;
      });
      assert.deepEqual(bad, [], route);
    }
  });
}

test('Keine Fehler im Browser', { skip }, () => page.assertClean([401, 409, 422]));
