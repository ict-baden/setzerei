// SPDX-License-Identifier: MIT
// Bilder für README und Webseite: zehn gestellte Ansichten der Demo in doppelter Auflösung.
//
//   dotnet build Setzerei.slnx -c Release
//   node tools/screenshots/product-shots.mjs <ordner> --language de --schemes light
//   SETZEREI_DLL=<dll aus english-demo.mjs> node tools/screenshots/product-shots.mjs <ordner> --language en --schemes light,dark
//   python tools/screenshots/shrink.py <ordner> docs/assets/screenshots        (verkleinert, 256 Farben)
//
// Ergebnis: <ordner>/<ansicht>-<light|dark>.png.

import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { openStage } from './stage.mjs';

const { values, positionals } = parseArgs({ allowPositionals: true, options: { language: { type: 'string', default: 'en' }, schemes: { type: 'string', default: 'light,dark' }, only: { type: 'string' } } });
if (positionals.length !== 1) { console.error('Aufruf: node tools/screenshots/product-shots.mjs <ordner> [--language en|de] [--schemes light,dark] [--only name,name]'); process.exit(2); }
const folder = resolve(positionals[0]);
mkdirSync(folder, { recursive: true });

const stage = await openStage(/** @type {'de'|'en'} */ (values.language));
const { names } = stage;
const away = p => p.mouse.move(1355, 910);

/** Ansicht → Seite in Stellung bringen. */
const VIEWS = {
  async overview(p) {
    await p.go('uebersicht');
    const hide = p.locator('[data-tile] .tile-head .btn').first();
    if (await p.locator('.tile').first().locator('.tile-head .btn').count()) { await hide.click(); await p.waitForTimeout(400); }
  },
  async library(p) {
    await p.go('vorlagen?folder=root&kind=template');
    // Die Wahl merkt sich der Server je Benutzer
    const tiles = p.locator('.page button[title="Show as tiles"], .page button[title="Als Kacheln zeigen"]');
    if (await tiles.getAttribute('aria-pressed') !== 'true') await tiles.click();
    await p.still();
  },
  compare: async p => p.go(`vorlagen/vergleich/${await p.file(names.shipping + '.plakette')}?from=2&to=3`),
  async print(p) {
    await p.go('druck/' + await p.file(names.shipping + '.plakette'));
    for (const [i, value] of ['Weidner Optik GmbH', 'Lindenstraße 14', '70173 Stuttgart', '340212341104826115', '7,4', '1/2'].entries()) await p.locator('.page form input, .page .form input').nth(i).fill(value);
    await p.locator('h1').click();
    await p.waitForTimeout(1500);
  },
  async queues(p) {
    await p.go('warteschlangen');
    const waiting = p.locator('.tbl-table thead th').nth(2);
    for (let i = 0; i < 3 && await waiting.getAttribute('aria-sort') !== 'descending'; i++) await waiting.click();
  },
  printers: p => p.go('drucker?sort=name'),
  automation: async p => { await p.go('automatisierung/' + await p.byName('automations?limit=50', names.erp) + '?tab=build'); await p.evaluate(() => { for (const c of document.querySelectorAll('code.mono')) if (/^\w{3}_/.test(c.textContent)) c.remove(); }); },
  approval: async p => p.go('vorlagen/datei/' + await p.file(names.plate + '.plakette')),
  async webapp() {
    const p = await stage.page({ user: 'lena', colorScheme: this.scheme, width: 1520, height: 1023 });
    await p.go('drucken/' + await p.byName('webapps/run', names.parcels));
    await p.calm();
    for (const i of [0, 1, 3]) await p.locator('.run-table tbody input[type=checkbox]').nth(i).check();
    await p.waitForTimeout(1500);
    return p;
  },
  history: async p => p.go('verlauf/auftraege/' + (await p.api('GET', 'history/jobs?limit=100')).items.find(j => /L-48225/.test(j.name)).id),
};

try {
  const schemes = values.schemes.split(',');
  const wanted = Object.keys(VIEWS).filter(name => !values.only || values.only.split(',').includes(name));
  const pages = {};
  for (const scheme of schemes) pages[scheme] = await stage.page({ colorScheme: scheme });
  const shoot = async (name, scheme) => {
    const shown = await VIEWS[name].call({ scheme }, pages[scheme]) ?? pages[scheme];
    await shown.calm();
    await away(shown);
    await shown.waitForTimeout(500);
    await shown.screenshot({ path: join(folder, `${name}-${scheme}.png`), animations: 'disabled' });
    console.log(name, scheme);
  };
  await stage.tidy(pages[schemes[0]]);
  // Die Übersicht zuerst: Danach stehen die zusätzlichen Aufträge oben in der Liste
  for (const scheme of schemes) if (wanted.includes('overview')) await shoot('overview', scheme);
  await stage.prepare(pages[schemes[0]]);
  await pages[schemes[0]].waitForTimeout(2500);
  for (const scheme of schemes) for (const name of wanted) if (name !== 'overview') await shoot(name, scheme);
} finally {
  await stage.close();
}
