// SPDX-License-Identifier: MIT
// Anmeldedienst einrichten und prüfen, Anmeldung über ihn, Abmelden dort, Programm mit Code anmelden und wieder abmelden.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { startOidc } from './oidc-server.mjs';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, oidc, admin;

before(async () => {
  if (skip) return;
  oidc = await startOidc({ clientId: 'setzerei', clientSecret: 'geheim-1234', person: { sub: 'p-4711', preferred_username: 'jana.keller', name: 'Jana Keller', email: 'jana.keller@example.com', groups: ['lager', 'alle'] } });
  server = await startServer({ demo: true });
  browser = await openBrowser(server.url);
  admin = await browser.page({ path: '#/benutzer/anmeldedienste' });
  await browser.signIn(admin, 'admin', server.password());
  await admin.locator('.app').waitFor();
});
after(async () => { await browser?.close(); await server?.stop(); await oidc?.stop(); });

const dialog = () => admin.locator('dialog[open]').last();
const field = (name) => admin.locator(`.page [name=${name}]`).first();

test('OpenID Connect: anlegen, prüfen, ausprobieren, Gruppe zuordnen', { skip, timeout: 120_000 }, async () => {
  await admin.getByRole('button', { name: 'Neuer Anmeldedienst' }).first().click();
  await dialog().getByRole('radio', { name: /OpenID Connect/ }).check();
  await dialog().getByRole('button', { name: 'Weiter' }).click();
  await field('name').fill('Werkskonto');
  await field('id').fill('werk');
  await admin.getByText('/api/v1/session/external/werk/callback').waitFor();
  await field('issuer').fill(oidc.url);
  await field('clientId').fill('setzerei');
  await field('secret').fill('geheim-1234');
  await admin.getByText('Auch beim Anbieter abmelden').click();
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await admin.getByRole('heading', { name: 'Werkskonto', level: 1 }).waitFor();

  await admin.getByRole('button', { name: 'Probe', exact: true }).click();
  await admin.locator('.check-steps .is-ok').nth(1).waitFor();
  assert.equal(await admin.locator('.check-steps .is-bad').count(), 0);

  // über den Anbieter und zurück; die eigene Sitzung bleibt
  await admin.getByRole('button', { name: 'Anmeldung ausprobieren' }).click();
  await admin.getByText('Käme hinein').waitFor();
  await admin.getByText('Jana Keller').first().waitFor();
  assert.ok(!admin.url().includes('probe='), 'Das Ergebnis steht nicht mehr in der Adresse');
  await admin.locator('.user-button').getByText('Anna Berger').waitFor();

  await admin.getByRole('tab', { name: 'Gruppen' }).click();
  await admin.getByRole('button', { name: 'Gruppe zuordnen' }).click();
  await dialog().locator('[name=externalId]').fill('lager');
  await dialog().locator('[name=name]').fill('Lagerteam');
  await dialog().getByRole('checkbox', { name: 'Bediener' }).check();
  await dialog().getByRole('button', { name: 'Gruppe zuordnen' }).click();
  await admin.getByRole('row', { name: /Lagerteam/ }).waitFor();

  // Neue Dienste sind aus, bis jemand sie nach der Probe einschaltet.
  await admin.getByText('Dieser Dienst ist abgeschaltet').waitFor();
  await admin.getByRole('button', { name: 'Einschalten' }).click();
  await admin.getByRole('button', { name: 'Abschalten' }).waitFor();
  admin.assertClean([401]);
});

test('Anmeldung über den Dienst führt zum Ziel; Programm anmelden, benutzen, abmelden', { skip, timeout: 120_000 }, async () => {
  const post = (path, body, token) => fetch(server.url + '/api/v1' + path, { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Setzerei': '1', ...(token ? { Authorization: 'Bearer ' + token } : {}) }, body: JSON.stringify(body) });
  const started = await (await post('/client/sign-in', { program: 'Plakette', version: '1.0', device: 'PACKPLATZ-4' })).json();
  assert.equal((await (await post('/client/token', { deviceCode: started.deviceCode })).json()).status, 'pending');

  // Das Programm öffnet die Seite mit dem Code; angemeldet wird über den Anbieter, danach steht dort die Bestätigung.
  const jana = await browser.page({ path: new URL(started.verificationUrlComplete).hash });
  await jana.getByRole('link', { name: /Werkskonto/ }).click();
  await jana.getByText(started.userCode, { exact: true }).waitFor();
  await jana.getByText('PACKPLATZ-4').waitFor();
  await jana.getByRole('button', { name: 'Erlauben' }).click();
  await jana.getByText('Plakette ist angemeldet').waitFor();
  const token = await (await post('/client/token', { deviceCode: started.deviceCode })).json();
  assert.equal(token.user.name ?? token.user.displayName, 'Jana Keller');
  const me = () => fetch(server.url + '/api/v1/session', { headers: { Authorization: 'Bearer ' + token.accessToken } });
  assert.equal((await me()).status, 200);

  // „Mein Konto“: Rolle aus der Gruppe des Anbieters, Programm abmelden wirkt sofort
  await jana.evaluate(() => { location.hash = '#/konto'; });
  await jana.getByText('Bediener').first().waitFor();
  const row = jana.getByRole('row', { name: /PACKPLATZ-4/ });
  await row.getByRole('button', { name: 'Abmelden' }).click();
  await jana.locator('dialog[open]').getByRole('button', { name: 'Abmelden' }).click();
  await row.waitFor({ state: 'detached' });
  const after = await me();
  assert.ok(after.status === 401 || (await after.json()).authenticated === false, 'Der Zugang des Programms gilt nicht mehr');

  // Abmelden endet auch beim Anbieter und kommt zurück
  await browser.signOut(jana);
  assert.equal(oidc.seen.signOuts, 1);
  jana.assertClean([401]);
});

test('Abgeschalteter Dienst: niemand kommt mehr darüber hinein, örtliche Konten schon', { skip, timeout: 60_000 }, async () => {
  await admin.goto(server.url + '/#/benutzer/anmeldedienste/werk');
  await admin.settled();
  await admin.getByRole('button', { name: 'Abschalten' }).click();
  await dialog().getByRole('button', { name: 'Abschalten' }).click();
  await admin.getByText('Dieser Dienst ist abgeschaltet').waitFor();
  const page = await browser.page({ path: '#/uebersicht' });
  await page.locator('[name=userName]').waitFor();
  assert.equal(await page.getByRole('link', { name: /Werkskonto/ }).count(), 0);
  await browser.signIn(page, 'lena', server.password());
  await page.locator('.app').waitFor();
});
