// SPDX-License-Identifier: MIT
// Wege in der Demo: Anmeldung, Rolle und Benutzer anlegen, Rechte wirken sofort, Sprache wechseln, alle Seiten fehlerfrei.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, password;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  password = server.password();
  browser = await openBrowser(server.url);
});
after(async () => { await browser?.close(); await server?.stop(); });

test('Anmeldung: falsches Kennwort, dann richtig, Ziel bleibt erhalten', { skip, timeout: 60_000 }, async () => {
  const page = await browser.page({ path: '#/benutzer/rollen' });
  await browser.signIn(page, 'admin', 'falsch-falsch-1');
  await page.getByText('Anmeldung nicht möglich').waitFor();
  await browser.signIn(page, 'admin', password);
  await page.getByRole('heading', { name: 'Rollen', exact: true }).waitFor();
  page.assertClean([401]);
});

test('Weiterklicken, während die erste Seite noch lädt, führt dorthin', { skip, timeout: 60_000 }, async () => {
  const page = await browser.page({ path: '#/uebersicht' });
  await browser.signIn(page, 'admin', password);
  await page.locator('.app').waitFor();
  let release;
  const held = new Promise(done => { release = done; });
  await page.route('**/api/v1/printers?*', async (route) => { await held; await route.continue(); });
  await page.goto(page.url().replace(/#.*/, '') + '?' + '#/drucker');
  await page.locator('.app').waitFor();
  await page.getByRole('navigation', { name: 'Hauptnavigation' }).getByRole('link', { name: 'Vorlagen', exact: true }).click();
  await page.getByRole('heading', { name: 'Ablage', exact: true }).waitFor();
  release();
  page.assertClean([401]);
});

test('Rolle und Benutzer anlegen, Rechte wirken sofort', { skip, timeout: 120_000 }, async () => {
  const admin = await browser.page({ path: '#/benutzer/rollen' });
  await browser.signIn(admin, 'admin', password);

  // Rolle mit genau einem Recht
  await admin.getByRole('button', { name: 'Neue Rolle' }).click();
  await admin.getByRole('dialog').locator('[name=name]').fill('Revisor');
  await admin.getByRole('dialog').getByRole('button', { name: 'Anlegen' }).click();
  await admin.getByRole('heading', { name: 'Revisor' }).waitFor();
  await admin.getByRole('tab', { name: 'Rechte' }).click();
  await admin.getByRole('checkbox', { name: /^Systemverlauf sehen/ }).check();
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await admin.getByText('Gespeichert', { exact: true }).first().waitFor();

  // Benutzer mit dieser Rolle
  await admin.evaluate(() => { location.hash = '#/benutzer'; });
  await admin.getByRole('button', { name: 'Neuer Benutzer' }).click();
  const dialog = admin.getByRole('dialog');
  await dialog.locator('[name=userName]').fill('paula');
  await dialog.locator('[name=displayName]').fill('Paula Sommer');
  await dialog.locator('[name=password]').fill('blauer-traktor-42');
  await dialog.getByRole('checkbox', { name: 'Revisor' }).check();
  await dialog.getByRole('button', { name: 'Anlegen' }).click();
  await admin.getByRole('heading', { name: 'Paula Sommer' }).waitFor();

  // Paula muss ihr Kennwort ändern und sieht dann nur den Systemverlauf
  const paula = await browser.page({ path: '#/uebersicht' });
  await browser.signIn(paula, 'paula', 'blauer-traktor-42');
  await paula.locator('[name=currentPassword]').waitFor();
  await paula.fill('[name=currentPassword]', 'blauer-traktor-42');
  await paula.fill('[name=newPassword]', 'gruener-traktor-43');
  await paula.fill('[name=repeat]', 'gruener-traktor-43');
  await paula.getByRole('button', { name: 'Kennwort ändern' }).click();
  const nav = paula.getByRole('navigation', { name: 'Hauptnavigation' });
  await nav.getByText('Verwaltung').waitFor();
  assert.equal(await nav.getByText('Benutzer', { exact: true }).count(), 0, 'Benutzer sind nicht sichtbar');
  await paula.evaluate(() => { location.hash = '#/benutzer'; });
  await paula.getByText('Kein Zugriff auf diese Seite').waitFor();
  assert.equal(await paula.evaluate(async () => (await fetch('/api/v1/users')).status), 403, 'auch der Server lehnt ab');
  await paula.evaluate(() => { location.hash = '#/verwaltung/verlauf'; });
  await paula.getByRole('heading', { name: 'Systemverlauf' }).waitFor();

  // zusätzliches Recht wirkt ohne neue Anmeldung
  await admin.evaluate(() => { location.hash = '#/benutzer/rollen'; });
  await admin.getByRole('row', { name: /Revisor/ }).getByText('Revisor').click();
  await admin.getByRole('tab', { name: 'Rechte' }).click();
  await admin.getByRole('checkbox', { name: /^Benutzer sehen/ }).check();
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await nav.getByText('Benutzer', { exact: true }).first().waitFor({ timeout: 20_000 });

  // gesperrt: sofort abgemeldet
  await admin.evaluate(() => { location.hash = '#/benutzer'; });
  await admin.getByRole('row', { name: /Paula Sommer/ }).getByText('Paula Sommer').click();
  await admin.getByRole('button', { name: 'Sperren' }).click();
  await admin.getByRole('dialog').getByRole('button', { name: 'Sperren' }).click();
  await admin.getByText('Gesperrt', { exact: true }).first().waitFor();
  await paula.getByText('Bitte erneut anmelden').waitFor({ timeout: 20_000 });
  admin.assertClean();
  paula.assertClean([401, 403]);
});

test('Sprache wechseln: Anmeldeseite und Konto', { skip, timeout: 60_000 }, async () => {
  const page = await browser.page({ locale: 'fr-FR' });
  await page.getByRole('heading', { name: 'Connexion' }).waitFor();
  await page.getByRole('combobox', { name: 'Langue' }).selectOption('es');
  await page.getByRole('heading', { name: 'Iniciar sesión' }).waitFor();
  await browser.signIn(page, 'viktor', password);
  await page.getByRole('heading', { name: 'Resumen' }).waitFor();
  await page.evaluate(() => { location.hash = '#/konto'; });
  await page.locator('[name=language]').selectOption({ label: '简体中文' });
  await page.getByRole('button', { name: 'Guardar' }).click();
  await page.getByRole('heading', { name: '我的账户' }).waitFor();
  assert.equal(await page.evaluate(() => document.documentElement.lang), 'zh-Hans');
  await page.reload();
  await page.getByRole('heading', { name: '我的账户' }).waitFor();
  page.assertClean();
});

for (const [locale, width] of [['de-DE', 1360], ['en-US', 380], ['es-ES', 1360], ['fr-FR', 380], ['zh-CN', 1360]]) {
  test(`alle Seiten ohne Fehler, fehlende Texte oder Überlauf (${locale}, ${width} px)`, { skip, timeout: 120_000 }, async () => {
    const page = await browser.page({ locale, width });
    await browser.signIn(page, 'admin', password);
    await page.locator('.app').waitFor();
    const routes = await page.evaluate(async () => {
      const first = async (path) => { const x = (await (await fetch('/api/v1' + path)).json()).items[0]; return x.fileId ?? x.id; };
      const [user, group, role, client, variable, connection, replacement, printer, printerGroup, profile, job, event, alert, rule, workflow, file, webApp, station, automation, run, source, partner, sync, stock] = await Promise.all(['/users', '/groups', '/roles', '/api-clients', '/variables', '/connections', '/replacements', '/printers', '/printer-groups', '/printer-profiles',
        '/history/jobs?filter.state=failed', '/history/events', '/alerts', '/alert-rules', '/approval/workflows', '/approval/tasks', '/webapps', '/webapps/stations', '/automations', '/automation-runs?filter.state=failed', '/sync/sources', '/sync/partners', '/sync/runs', '/imports'].map(first));
      const mine = (await (await fetch('/api/v1/webapps/run')).json()).apps[0].id;
      return ['uebersicht', 'verbinden', 'verbinden?system=mac', 'verbinden?system=linux', 'beobachtet', 'vorlagen?folder=root&q=text:Artikel', 'aufgaben', 'aufgaben?show=drafts', 'aufgaben?show=scheduled', 'aufgaben?show=open', `aufgaben/${file}`, `vorlagen/datei/${file}?tab=approval`, 'freigabe/ablaeufe', `freigabe/ablaeufe/${workflow}`, 'verwaltung/einstellungen/approval.general', 'konto', 'info', 'druck', 'auftraege', 'warteschlangen', 'benutzer', `benutzer/${user}`, `benutzer/${user}?tab=rights`, `benutzer/${user}?tab=sessions`,
        'benutzer/gruppen', `benutzer/gruppen/${group}`, `benutzer/gruppen/${group}?tab=members`, 'benutzer/rollen', `benutzer/rollen/${role}`,
        `benutzer/rollen/${role}?tab=rights`, `benutzer/rollen/${role}?tab=folders`, `benutzer/rollen/${role}?tab=members`, 'benutzer/sitzungen',
        'daten/variablen', `daten/variablen/${variable}`, `daten/variablen/${variable}?tab=history`, `daten/variablen/${variable}?tab=usage`, 'daten/verbindungen', `daten/verbindungen/${connection}`,
        'daten/verbindungen-neu/sqlServer', 'daten/verbindungen-neu/odbc', 'daten/verbindungen-neu/csv', 'daten/ersetzungen', `daten/ersetzungen/${replacement}`, 'benutzer/programme', 'benutzer/geraete', 'geraet',
        'benutzer/anmeldedienste', 'benutzer/anmeldedienste/firma', 'benutzer/anmeldedienste/firma?tab=groups', 'benutzer/anmeldedienste/firma?tab=test', 'benutzer/anmeldedienste/firma?tab=info', 'benutzer/anmeldedienste/entra',
        'benutzer/anmeldedienst-neu/activeDirectory', 'benutzer/anmeldedienst-neu/entraId', 'benutzer/anmeldedienst-neu/oidc',
        'benutzer/api-zugaenge', `benutzer/api-zugaenge/${client}`, 'verwaltung/verlauf', 'verwaltung/verlauf/3', 'verwaltung/einstellungen',
        'verwaltung/einstellungen/security.sessions', 'verwaltung/einstellungen/printers.monitoring', 'verwaltung/einstellungen/printers.discovery', 'drucker', `drucker/${printer}`, `drucker/${printer}?tab=history`,
        `drucker/${printer}?tab=settings`, 'drucker/gruppen', `drucker/gruppen?id=${printerGroup}`, 'drucker/profile', `drucker/profile/${profile}`, 'drucker/hinzufuegen', 'drucker/hinzufuegen?weg=hand', 'drucker/hinzufuegen?weg=tabelle', 'verwaltung/mitteilungen', 'verwaltung/aufgaben', 'verwaltung/system', 'gibt-es-nicht',
        'verlauf/auftraege', `verlauf/auftraege/${job}`, 'verlauf/fehler', `verlauf/ereignisse/${event}`, 'verlauf/aktivitaeten', `verlauf/alarme/${alert}`, 'verlauf/druckliste/auftraege?createdAt=last7d',
        'auswertung', 'auswertung?by=printer&chart=rank', 'auswertung?by=error', 'verwaltung/alarme', `verwaltung/alarme/${rule}`, 'verwaltung/alarme/neu', 'verwaltung/webhooks', 'verwaltung/mail', 'verwaltung/archiv',
        'verwaltung/einstellungen/operations.mail', 'verwaltung/einstellungen/history.recording', 'verwaltung/einstellungen/history.retention',
        'anwendungen', `anwendungen/${webApp}`, `anwendungen/${webApp}?tab=maske`, `anwendungen/${webApp}?tab=ablauf`, `anwendungen/${webApp}?tab=personen`, 'arbeitsplaetze', `arbeitsplaetze/${station}`, 'verwaltung/einstellungen/webapps.station', 'drucken', `drucken/${mine}`,
        'automatisierung', `automatisierung/${automation}`, `automatisierung/${automation}?tab=build`, `automatisierung/${automation}?tab=versions`, 'automatisierung-neu', 'automatisierung-ausfuehrungen', `automatisierung-ausfuehrungen/${run}`,
        'verwaltung/einstellungen/clients.drive', 'verwaltung/einstellungen/clients.programs', 'verwaltung/einstellungen/security.devices', 'verwaltung/einstellungen/automation.access', 'verwaltung/einstellungen/automation.runs',
        'verwaltung/abgleich', 'verwaltung/abgleich/quelle-neu', `verwaltung/abgleich/quelle/${source}`, `verwaltung/abgleich/quelle/${source}?tab=regeln`, `verwaltung/abgleich/quelle/${source}?tab=zuordnung`, `verwaltung/abgleich/quelle/${source}?tab=laeufe`,
        `verwaltung/abgleich/zugang/${partner}`, 'verwaltung/abgleich/laeufe', `verwaltung/abgleich/lauf/${sync}`, 'vorlagen/uebernahmen', `vorlagen/uebernahmen/${stock}`, 'verwaltung/speicher', 'auswertung/drucker', 'verwaltung/einstellungen/exchange.imports'];
    });
    for (const route of routes) {
      await page.evaluate(r => { location.hash = '#/' + r; }, route);
      await page.settled();
      const seen = await page.evaluate(() => ({ missing: document.body.innerText.match(/⟦[^⟧]*⟧/g), overflow: document.documentElement.scrollWidth - innerWidth }));
      assert.deepEqual(seen, { missing: null, overflow: 0 }, route);
    }
    page.assertClean();
  });
}
