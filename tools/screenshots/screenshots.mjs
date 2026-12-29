// SPDX-License-Identifier: MIT
// Fotografiert die Oberfläche für Doku und Sichtprüfung: startet die Demo auf 127.0.0.1 und öffnet die Seiten headless.
//
//   npm ci --prefix tests/e2e            (einmalig, bringt playwright-core; ein installierter Chrome oder Edge genügt)
//   dotnet build Setzerei.slnx
//   node tools/screenshots/screenshots.mjs <ordner> [--languages en,de] [--schemes light,dark] [--width 1360] [--height 860] [--pages uebersicht,benutzer]
//
// Ergebnis: <ordner>/<seite>.<sprache>.<light|dark>.png. Es erscheinen nur die erfundenen Daten der Demo. Die Seite
// verwaltung/system fehlt absichtlich in der Vorgabe: Sie nennt den Namen dieses Rechners.

import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { missing, openBrowser, startServer } from '../../tests/e2e/support.mjs';

const LOCALES = { en: 'en-US', de: 'de-DE', es: 'es-ES', fr: 'fr-FR', 'zh-Hans': 'zh-CN' };
const PAGES = ['uebersicht', 'vorlagen', 'vorlagen/papierkorb', 'druck', 'auftraege', 'warteschlangen', 'drucker', 'drucker/gruppen', 'drucker/profile', 'drucker/hinzufuegen', 'benutzer', 'benutzer/gruppen', 'benutzer/rollen', 'benutzer/sitzungen', 'benutzer/api-zugaenge', 'benutzer/programme', 'benutzer/anmeldedienste', 'daten/variablen', 'daten/verbindungen', 'daten/ersetzungen',
  'verlauf/auftraege', 'verlauf/fehler', 'verlauf/aktivitaeten', 'verlauf/ereignisse', 'verlauf/alarme', 'auswertung', 'automatisierung', 'automatisierung-ausfuehrungen', 'automatisierung-neu', 'verwaltung/verlauf', 'verwaltung/einstellungen', 'verwaltung/alarme', 'verwaltung/mail', 'verwaltung/archiv', 'verwaltung/mitteilungen', 'verwaltung/aufgaben', 'aufgaben', 'freigabe/ablaeufe', 'anwendungen', 'arbeitsplaetze', 'drucken', 'konto', 'info'];

const { values, positionals } = parseArgs({ allowPositionals: true, options: {
  languages: { type: 'string', default: 'en' }, schemes: { type: 'string', default: 'light' },
  width: { type: 'string', default: '1360' }, height: { type: 'string', default: '860' }, pages: { type: 'string', default: PAGES.join(',') } } });
const languages = values.languages.split(',');
const unknown = languages.filter(l => !LOCALES[l]);
if (positionals.length !== 1 || unknown.length) {
  console.error(unknown.length ? 'Unbekannte Sprache: ' + unknown.join(', ') : 'Aufruf: node tools/screenshots/screenshots.mjs <ordner> [Optionen, siehe Kopf der Datei]');
  process.exit(2);
}
const reason = await missing();
if (reason) { console.error(reason); process.exit(1); }

const folder = resolve(positionals[0]);
mkdirSync(folder, { recursive: true });
const server = await startServer({ demo: true });
const browser = await openBrowser(server.url);
let count = 0;
try {
  for (const language of languages) {
    for (const colorScheme of values.schemes.split(',')) {
      const page = await browser.page({ locale: LOCALES[language], width: Number(values.width), height: Number(values.height), colorScheme });
      const shot = async (name) => { await page.screenshot({ path: join(folder, `${name}.${language}.${colorScheme}.png`), animations: 'disabled' }); count++; };
      await page.locator('[name=userName]').waitFor();
      await shot('anmeldung');
      await browser.signIn(page, 'admin', server.password());
      await page.locator('.user-button').waitFor();
      for (const name of values.pages.split(',')) {
        await page.goto(`${server.url}/#/${name}`);
        await page.settled();
        await shot(name.replaceAll('/', '-'));
      }
      page.assertClean([401]); // 401: Nachfrage nach der Sitzung vor der Anmeldung
    }
  }
} finally {
  await browser.close();
  await server.stop();
}
console.log(`${count} Bilder in ${folder}`);
