// SPDX-License-Identifier: MIT
// Bühne für Bilder und Video: startet eine eigene Demo, füllt die Warteschlangen über die API, räumt Hinweise weg und liefert angemeldete Seiten.

import { missing, openBrowser, startServer } from '../../tests/e2e/support.mjs';

/** Namen aus den Beispieldaten je Sprache; die englischen entstehen aus demo-en.txt. */
export const NAMES = {
  de: {
    locale: 'de-DE', shipping: 'Versand/Versandetikett', plate: 'Produktion/Typenschild', bin: 'Lager/Lagerplatz', seal: 'Produktion/Qualitätssicherung/Prüfplakette', receipt: 'Lager/Wareneingang',
    dock1: 'Versand Tor 1', dock2: 'Versand Tor 2', line1: 'Linie 1 Typenschild', cold: 'Kühlhaus', bench: 'Prüfplatz', goods: 'Wareneingang',
    erp: 'Versandetiketten der Auftragsabwicklung', parcels: 'Pakete von heute',
    v: { recipient: 'Empfänger', street: 'Straße', town: 'Ort', shipment: 'Sendung', weight: 'Gewicht', package: 'Packstück', place: 'Platz', hall: 'Halle', inspector: 'Prüfer', model: 'Typ', supplier: 'Lieferant', quantity: 'Menge' },
    supplier: 'Stahlkontor Weser',
  },
  en: {
    locale: 'en-US', shipping: 'Shipping/Shipping label', plate: 'Production/Nameplate', bin: 'Warehouse/Storage bin', seal: 'Production/Quality assurance/Inspection seal', receipt: 'Warehouse/Goods receipt',
    dock1: 'Shipping dock 1', dock2: 'Shipping dock 2', line1: 'Line 1 nameplates', cold: 'Cold store', bench: 'Test bench', goods: 'Goods receipt',
    erp: 'Shipping labels from the ERP', parcels: 'Today’s parcels',
    v: { recipient: 'Recipient', street: 'Street', town: 'Town', shipment: 'Shipment', weight: 'Weight', package: 'Package', place: 'Bin', hall: 'Hall', inspector: 'Inspector', model: 'Model', supplier: 'Supplier', quantity: 'Quantity' },
    supplier: 'Weser Steel',
  },
};

/** Trägt die öffentliche Adresse ein (https verlangt Plakette bei der Anmeldung); ohne sie antwortet der Server nicht unter diesem Namen. */
export async function publish(url, password, address) {
  const call = async (method, path, body, cookie) => {
    const r = await fetch(`${url}/api/v1/${path}`, { method, headers: { 'X-Setzerei': '1', 'Content-Type': 'application/json', ...(cookie ? { cookie } : {}) }, body: body && JSON.stringify(body) });
    if (!r.ok) throw new Error(`${method} ${path}: ${r.status} ${await r.text()}`);
    return r;
  };
  const cookie = (await call('POST', 'session', { userName: 'admin', password })).headers.getSetCookie().map(c => c.split(';')[0]).join('; ');
  const { version } = await (await call('GET', 'settings/operations.general', undefined, cookie)).json();
  await call('PUT', 'settings/operations.general', { version, value: { publicUrl: address } }, cookie);
}

/**
 * Startet Demo und Browser. Für Englisch muss SETZEREI_DLL auf den Server aus english-demo.mjs zeigen.
 * @param {'de'|'en'} language
 */
export async function openStage(language) {
  const reason = await missing();
  if (reason) throw new Error(reason);
  // SETZEREI_STAGE_URL: eine Demo, die schon läuft
  const running = process.env.SETZEREI_STAGE_URL;
  const server = running ? { url: running, password: () => 'setzerei-demo', stop: async () => {} } : await startServer({ demo: true });
  // Im Bild steht die Adresse, unter der die Demo geöffnet ist: ein neutraler Name, den nur dieser Browser auf den eigenen Rechner umleitet
  const address = 'http://labels.example.com';
  await publish(server.url, server.password(), 'https://labels.example.com');
  const browser = await openBrowser(address, [`--host-resolver-rules=MAP labels.example.com:80 127.0.0.1:${new URL(server.url).port}`]);
  const names = NAMES[language];

  /** Angemeldete Seite ohne Hinweise; page.go(Route), page.api(Methode, Pfad, Körper), page.file(Pfad), page.automation(Name). */
  async function page(o = {}) {
    const p = await browser.page({ locale: names.locale, width: 1360, height: 915, scale: 2, ...o });
    p.api = (method, path, body, headers = {}) => p.evaluate(async ([method, path, body, headers]) => {
      const r = await fetch('/api/v1/' + path, { method, headers: { 'X-Setzerei': '1', ...(body ? { 'Content-Type': 'application/json' } : {}), ...headers }, body: body && JSON.stringify(body) });
      const text = await r.text();
      if (!r.ok) throw new Error(`${method} ${path}: ${r.status} ${text}`);
      return text ? JSON.parse(text) : null;
    }, [method, path, body, headers]);
    p.file = async path => (await p.api('GET', 'library/files/find?path=' + encodeURIComponent(path))).id;
    p.byName = async (path, name) => { const r = await p.api('GET', path); return (r.items ?? r.apps).find(x => x.name === name).id; };
    p.still = async () => { await p.settled(); await p.waitForTimeout(700); await p.evaluate(() => Promise.all([...document.images].filter(i => !i.complete).map(i => new Promise(ok => { i.onload = i.onerror = ok; })))); };
    p.on('dialog', d => d.accept());
    // Über eine leere Seite: Sonst fragt die Oberfläche nach nicht gespeicherten Eingaben
    p.go = async route => { await p.goto('about:blank'); await p.goto(`${address}/#/${route}`); await p.still(); };
    p.calm = async () => {
      for (let i = 0; i < 12; i++) {
        const close = p.locator('.notices .notice button');
        if (!await close.count()) break;
        await close.last().click().catch(() => {});
        await p.waitForTimeout(250);
      }
    };
    await browser.signIn(p, o.user ?? 'admin', server.password());
    if (!o.user) await p.locator('.user-button').waitFor();
    await p.waitForTimeout(800);
    return p;
  }

  /** Die meisten Meldungen erledigen: Die Demo beginnt mit allen auf einmal. */
  async function tidy(p) {
    const open = (await p.api('GET', 'history/events?limit=100&filter.status=open')).items;
    if (open.length > 3) await p.api('POST', 'history/events/resolve', { ids: open.slice(3).map(e => e.id), comment: 'OK' });
  }

  /** Aufträge anstellen, damit die Warteschlangen gefüllt sind. */
  async function prepare(p) {
    const { v } = names;
    const jobs = [
      [names.bin, names.cold, { [v.place]: 'K-04-01', [v.hall]: '4' }, 6], [names.bin, names.cold, { [v.place]: 'K-04-02', [v.hall]: '4' }, 6], [names.bin, names.cold, { [v.place]: 'K-05-01', [v.hall]: '4' }, 2],
      [names.seal, names.bench, { [v.inspector]: 'FS' }, 12], [names.seal, names.bench, { [v.inspector]: 'LH' }, 4],
    ];
    for (const [template, printer, values, quantity] of jobs) await p.api('POST', 'print/jobs', { template, printer, values, quantity });
    const later = new Date(Date.now() + 5 * 3600e3).toISOString();
    for (const [i, town] of [[1, '34117 Kassel'], [2, '28195 Bremen'], [3, '99084 Erfurt']]) {
      await p.api('POST', 'print/jobs', { template: names.shipping, printer: names.dock1, holdUntil: later, values: { [v.recipient]: 'Weidner Optik GmbH', [v.town]: town, [v.shipment]: `34021234110482${6200 + i}` } });
    }
  }

  return { server, names, page, tidy, prepare, close: async () => { await browser.close(); await server.stop(); } };
}
