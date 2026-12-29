// SPDX-License-Identifier: MIT
// Frische Einrichtung im Browser: falscher und richtiger Code, Installation, Verwalterkonto, danach angemeldet.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const CODE = 'ABCD-EFGH-JKLM';
const skip = await missing();
let server, browser;

before(async () => { if (!skip) { server = await startServer({ setupCode: CODE }); browser = await openBrowser(server.url); } });
after(async () => { await browser?.close(); await server?.stop(); });

test('Einrichtung, Abmelden, Anmelden', { skip, timeout: 90_000 }, async () => {
  const page = await browser.page({ locale: 'en-US' });
  const next = () => page.getByRole('button', { name: 'Next' }).click();

  await page.getByRole('heading', { name: 'Set up Setzerei' }).waitFor();
  await page.fill('[name=code]', 'AAAA-BBBB-CCCC');
  await next();
  await page.getByText('The setup code is wrong.').first().waitFor();
  await page.fill('[name=code]', CODE);
  await next();

  await page.fill('[name=instanceName]', 'Plant South');
  await next();

  await page.fill('[name=userName]', 'chief');
  await page.fill('[name=displayName]', 'Chris Chief');
  await page.fill('[name=password]', 'short');
  await page.fill('[name=repeat]', 'short');
  await page.getByRole('button', { name: 'Set up the server' }).click();
  await page.locator('[name=password][aria-invalid=true]').waitFor();
  await page.fill('[name=password]', 'orange-tractor-41');
  await page.fill('[name=repeat]', 'orange-tractor-41');

  // Sprachwechsel und „Zurück“ behalten Schritt und Eingaben, auch das Kennwort und eine unfertige Adresse
  const values = () => page.evaluate(() => Object.fromEntries([...document.querySelectorAll('.wiz input')].map(e => [e.name, e.value])));
  await page.fill('[name=email]', 'chief@');
  const typed = await values();
  await page.getByRole('combobox', { name: 'Language' }).selectOption('de');
  await page.getByRole('button', { name: 'Zurück' }).waitFor();
  assert.deepEqual(await values(), typed);
  await page.getByRole('combobox', { name: 'Sprache' }).selectOption('en');
  await page.getByRole('button', { name: 'Back' }).click();
  assert.equal(await page.locator('[name=instanceName]').inputValue(), 'Plant South');
  await next();
  await page.locator('[name=password]').waitFor();
  assert.deepEqual(await values(), typed);
  await page.fill('[name=email]', '');
  await page.getByRole('button', { name: 'Set up the server' }).click();

  await page.getByRole('heading', { name: 'Overview' }).waitFor();
  await page.getByText('Plant South').first().waitFor();
  await browser.signOut(page);
  await browser.signIn(page, 'chief', 'orange-tractor-41');
  await page.getByRole('heading', { name: 'Overview' }).waitFor();
  page.assertClean([403, 401, 422]);
});
