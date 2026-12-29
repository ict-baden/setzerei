// SPDX-License-Identifier: MIT
// Freigabe in der Demo: Aufgabenliste, Vergleich vor der Entscheidung, Sammelentscheidung, Unterschrift mit Kennwort und beim Anmeldedienst,
// Zurückgeben und Einreichen, geplanter Wechsel, Druck erst nach der Freigabe, Ablauf im Editor, Ablauf am Ordner.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { startOidc } from './oidc-server.mjs';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, oidc, frank, greta, admin, files, folders;

/** Seite einer angemeldeten Person mit den üblichen Griffen. */
async function as(user, password, o) {
  const page = await browser.page(o);
  await browser.signIn(page, user, password ?? server.password());
  await page.locator('.app').waitFor();
  return handles(page);
}
function handles(page) {
  page.go = async (route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
  page.dlg = () => page.locator('dialog[open]').last();
  page.press = (name, root = page) => root.getByRole('button', { name, exact: true }).first().click();
  page.row = (name) => page.locator('.list tbody tr', { hasText: name });
  page.said = (text) => page.locator('.toast-text', { hasText: text }).first().waitFor();
  page.bar = () => page.locator('.approval-bar').first();
  page.call = (method, path, body) => page.evaluate(async ([m, p, b]) => {
    const r = await fetch('/api/v1' + p, { method: m, headers: { 'X-Setzerei': '1', 'Content-Type': 'application/json' }, body: b ? JSON.stringify(b) : undefined });
    return { status: r.status, body: r.status === 204 ? null : await r.json() };
  }, [method, path, body]);
  return page;
}
const id = (name) => files.find(f => f.name === name + '.plakette').id;

before(async () => {
  if (skip) return;
  oidc = await startOidc({ clientId: 'setzerei', clientSecret: 'geheim-1234', person: { sub: 'p-1', preferred_username: 'jana.keller', name: 'Jana Keller', email: 'jana.keller@example.com', groups: ['qs'] } });
  server = await startServer({ demo: true });
  browser = await openBrowser(server.url);
  [admin, greta, frank] = [await as('admin'), await as('greta'), await as('frank')];
  files = (await admin.call('GET', '/library/files?deep=true&limit=200')).body.items;
  folders = (await admin.call('GET', '/library/folders')).body.items;
});
after(async () => { await browser?.close(); await server?.stop(); await oidc?.stop(); });

test('Kachel und Liste zeigen, was wartet; die Prüfseite stellt die freigegebene Fassung daneben', { skip, timeout: 90_000 }, async () => {
  await frank.go('');
  const tile = frank.locator('.tile', { hasText: 'Offene Freigaben' });
  await tile.getByText('3 warten auf Sie').waitFor();
  await tile.getByRole('link', { name: 'Typenschild.plakette' }).click();
  await frank.getByRole('heading', { name: 'Typenschild.plakette', level: 1 }).waitFor();
  await frank.getByText('Vorher: 1.0').waitFor();
  await frank.getByText('Nachher: 1.1').waitFor();
  assert.equal(await frank.locator('.compare-figure img').count(), 2);
  const change = frank.locator('.compare tbody tr').first();
  assert.match(await change.innerText(), /Neu[\s\S]*Hergestellt in Deutschland/);
  assert.doesNotMatch(await change.innerText(), /pages\[|fontHeightMm|\{/);
  await frank.getByText('Herkunft steht jetzt unter dem Firmennamen.').waitFor();
});

test('Freigeben: die neue Fassung wird gedruckt, der Verlauf nennt Person und Kommentar', { skip, timeout: 90_000 }, async () => {
  await frank.press('Freigeben');
  await frank.dlg().locator('textarea').fill('Angabe stimmt mit der Zeichnung überein.');
  await frank.press('Freigeben', frank.dlg());
  await frank.said('Typenschild.plakette steht jetzt auf „Freigegeben“.');
  await frank.getByRole('heading', { name: 'Meine Aufgaben', level: 1 }).waitFor();
  await frank.row('Typenschild').waitFor({ state: 'detached' });
  assert.equal((await frank.call('GET', '/library/files/' + id('Typenschild'))).body.publishedRevision, '2.0'); // eine Freigabe zählt die Hauptnummer hoch

  await greta.go('vorlagen/datei/' + id('Typenschild') + '?tab=approval');
  await greta.locator('.approval-run').first().getByText('Angabe stimmt mit der Zeichnung überein.').waitFor();
  await greta.locator('.approval-run').first().getByText('Frank Seidel').waitFor();
});

test('Sammelentscheidung: gleiche Schritte zusammen, danach die Unterschrift mit Kennwort', { skip, timeout: 120_000 }, async () => {
  await frank.go('aufgaben');
  for (const name of ['Baugruppe Karton', 'Sperretikett']) await frank.row(name).getByRole('checkbox').check();
  await frank.press('Entscheiden …');
  await frank.dlg().getByText('1 von 2').waitFor();
  const send = frank.dlg().locator('button[type=submit]');
  assert.equal(await send.isDisabled(), true, 'ohne Wahl geht nichts');
  // Reihenfolge der Gruppen folgt der Liste; jede Gruppe wird freigegeben
  for (const part of ['1 von 2', '2 von 2']) {
    await frank.dlg().getByText(part).waitFor();
    await frank.dlg().getByRole('radio', { name: /^Freigeben/ }).click();
    if (await frank.dlg().getByText('Sperretikett.plakette').count()) {
      const password = frank.dlg().locator('input[type=password]');
      await frank.dlg().getByText('Ich habe Text, Codes und Maße geprüft und gebe das Etikett frei.').waitFor();
      await password.fill('falsch');
      await send.click();
      await frank.dlg().getByText(/Nicht unterschrieben/).waitFor();
      assert.equal(await password.inputValue(), '');
      await password.fill(server.password());
    }
    await send.click();
  }
  await frank.locator('dialog[open]').waitFor({ state: 'detached' });
  await frank.getByText('Nichts wartet auf Sie').waitFor();

  await frank.go('vorlagen/datei/' + id('Sperretikett') + '?tab=approval');
  await frank.locator('.signature').getByText('Unterschrieben von Frank Seidel').waitFor();
  await frank.locator('.signature summary').click();
  await frank.locator('.signature .hash').waitFor();
});

test('Zurückgegeben: Kommentar an der Datei, einreichen; die eigene Fassung gibt man nicht frei', { skip, timeout: 90_000 }, async () => {
  await greta.go('aufgaben?show=drafts');
  await greta.row('Regalpreis').click();
  await greta.getByText('Der Preis ist aus zwei Metern nicht mehr zu lesen.', { exact: false }).first().waitFor();
  await greta.go('vorlagen/datei/' + id('Regalpreis'));
  await greta.bar().getByText('Gedruckt wird bis dahin weiter Fassung 1.0.').waitFor();
  await greta.press('Zur Freigabe einreichen', greta.bar());
  await greta.dlg().locator('textarea').fill('Preis bleibt so, der Aufsteller steht jetzt näher.');
  await greta.press('Zur Freigabe einreichen', greta.dlg());
  await greta.bar().getByText('Als Nächstes dran: Frank Seidel').waitFor();
  assert.equal(await greta.bar().getByRole('button', { name: 'Freigeben', exact: true }).count(), 0);

  // Zurückgeben verlangt einen Grund
  await frank.go('aufgaben/' + id('Regalpreis'));
  await frank.press('Zur Überarbeitung zurückgeben');
  await frank.press('Zur Überarbeitung zurückgeben', frank.dlg());
  await frank.dlg().locator('.field-error, [aria-invalid=true]').first().waitFor();
  await frank.press('Abbrechen', frank.dlg());
});

test('Geplant: mit Zeitpunkt freigeben, an der Datei sehen und streichen', { skip, timeout: 90_000 }, async () => {
  await frank.press('Freigeben');
  await frank.dlg().getByText('Zu einem bestimmten Zeitpunkt').click();
  await frank.dlg().locator('[name=dueAt]').fill('2020-01-01T08:00');
  await frank.press('Freigeben', frank.dlg());
  await frank.dlg().getByText('Bitte einen Zeitpunkt in der Zukunft wählen.').waitFor();
  const year = new Date().getFullYear() + 1;
  await frank.dlg().locator('[name=dueAt]').fill(`${year}-03-01T08:00`);
  await frank.press('Freigeben', frank.dlg());
  await frank.said('„Freigeben“ ist für');
  await frank.go('vorlagen/datei/' + id('Regalpreis'));
  await frank.bar().getByText(/Freigeben am 01\.03\./).waitFor();
  await frank.press('Streichen', frank.bar());
  await frank.press('Streichen', frank.dlg());
  await frank.bar().getByText(/Freigeben am 01\.03\./).waitFor({ state: 'detached' });
});

test('Zurückgenommen: die Druckseite sagt, warum nichts geht', { skip, timeout: 90_000 }, async () => {
  await frank.go('vorlagen/datei/' + id('Zerbrechlich'));
  await frank.press('Freigabe zurücknehmen', frank.bar());
  await frank.dlg().locator('textarea').fill('Zeichen wird ersetzt');
  await frank.press('Freigabe zurücknehmen', frank.dlg());
  await frank.said('Zerbrechlich.plakette steht jetzt auf „Zurückgenommen“.');
  // Wer Entwürfe sieht, erfährt den Grund; wer nur Freigegebenes sieht, findet die Vorlage nicht mehr. Drucken kann sie keiner von beiden.
  await greta.go('druck/' + id('Zerbrechlich'));
  await greta.getByText(/Freigabe von „Zerbrechlich.*zurückgenommen/).first().waitFor();
  await greta.getByRole('button', { name: 'Zur Vorlage' }).waitFor();
  const lena = await as('lena');
  await lena.go('druck/' + id('Zerbrechlich'));
  await lena.getByText('Diesen Eintrag gibt es nicht').waitFor();
  for (const [page, code] of [[greta, /SET-2503/], [lena, /SET-1004/]]) {
    const printer = (await page.call('GET', '/printers?limit=50')).body.items.find(p => p.name === 'Versand Tor 1').id;
    const refused = await page.call('POST', '/print', { template: id('Zerbrechlich'), printer });
    assert.ok(refused.status >= 400 && refused.status < 500, String(refused.status));
    assert.match(JSON.stringify(refused.body), code);
  }
});

test('Editor: Ablauf aus Vorlage, Schritt anhängen, Mängel, speichern, einem Ordner geben', { skip, timeout: 120_000 }, async () => {
  await admin.go('freigabe/ablaeufe');
  await admin.press('Neuer Ablauf');
  await admin.dlg().locator('[name=name]').fill('Freigabe Pharma');
  await admin.dlg().getByRole('radio', { name: /^Einfache Freigabe/ }).check();
  await admin.press('Anlegen', admin.dlg());
  await admin.getByRole('heading', { name: 'Freigabe Pharma', level: 1 }).waitFor();
  assert.equal(await admin.locator('.flow-node').count(), 3);

  const side = admin.locator('.flow-editor > .aside-sticky');
  await admin.locator('.flow-node', { hasText: 'Freigegeben' }).click();
  await admin.press('Schritt hinzufügen');
  await side.locator('[name=name]').fill('Archiviert');
  assert.equal(await admin.locator('.flow-node').count(), 4);
  const hints = admin.locator('.flow-picture .notice');
  await hints.getByText('Bitte mindestens eine Rolle wählen', { exact: false }).waitFor();
  await admin.press('Speichern');
  await admin.getByText('Noch nicht gespeichert').first().waitFor();
  // Der Hinweis führt zur Stelle
  await side.getByRole('checkbox', { name: 'Verwalter' }).check();
  await side.locator('[name=name]').fill('Archivieren');
  await admin.locator('.flow-node', { hasText: 'Archiviert' }).press('Enter');
  await side.getByRole('button', { name: 'Übergang von hier' }).click();
  await side.locator('select[name=to]').selectOption({ label: 'Entwurf' });
  await side.getByRole('checkbox', { name: 'Verwalter' }).check();
  await hints.waitFor({ state: 'detached' });
  await admin.press('Speichern');
  await admin.said('Gespeichert');
  await admin.reload();
  await admin.settled();
  assert.equal(await admin.locator('.flow-node').count(), 4);
  assert.equal(await admin.locator('.flow-edge').count(), 5);

  const folder = folders.find(f => f.path === 'Versand/International').id;
  await admin.go('vorlagen?folder=' + folder);
  await admin.locator('[data-focus=folder-more]').click();
  await admin.getByRole('menuitem', { name: 'Freigabeablauf …' }).click();
  await admin.dlg().getByText('Ein eigener Ablauf').click();
  await admin.dlg().locator('[name=workflowId]').selectOption({ label: 'Freigabe Pharma' });
  await admin.dlg().getByText('Betroffen ist eine Datei in einem Ordner.').waitFor();
  await admin.press('Speichern', admin.dlg());
  await admin.getByRole('button', { name: 'Mit Freigabe' }).or(admin.getByText('Mit Freigabe', { exact: true })).first().waitFor();
  await admin.row('Ausfuhretikett').getByText('Freigegeben').waitFor();

  await admin.go('freigabe/ablaeufe');
  await admin.row('Freigabe Pharma').getByText('Versand/International').waitFor();
});

test('Unterschrift beim Anmeldedienst in einem eigenen Fenster', { skip, timeout: 120_000 }, async () => {
  const made = await admin.call('POST', '/providers', { id: 'werk', name: 'Werkskonto', kind: 'oidc', enabled: true, position: 10, secret: 'geheim-1234', oidc: { issuer: oidc.url, clientId: 'setzerei' } });
  assert.equal(made.status, 201, JSON.stringify(made.body));
  const role = (await admin.call('GET', '/roles?limit=50')).body.items.find(r => r.builtIn === 'approver').id;
  const group = await admin.call('POST', '/providers/werk/groups', { externalId: 'qs', name: 'QS extern', roleIds: [role] });
  assert.equal(group.status, 201, JSON.stringify(group.body));
  // Eine weitere Fassung bis vor die Unterschrift bringen
  const target = id('Sperretikett');
  const move = async (page, to, comment) => {
    const { draft } = (await page.call('GET', '/approval/files/' + target)).body;
    const option = draft.transitions.find(x => x.nameKey === 'approval.builtIn.go.' + to);
    const r = await page.call('POST', '/approval/changes', { items: [{ fileId: target, revisionId: draft.revisionId, stepId: draft.step.id }], to: option.to, comment });
    assert.equal(r.body.results[0].ok, true, JSON.stringify(r.body));
  };
  const added = await greta.evaluate(async (x) => {
    const old = await (await fetch('/api/v1/library/files/' + x + '/content')).text();
    const r = await fetch('/api/v1/library/files/' + x + '/content?comment=' + encodeURIComponent('Prüfernummer kürzer'), { method: 'PUT', headers: { 'X-Setzerei': '1', 'Content-Type': 'application/octet-stream' }, body: old.replace('QS-07', 'QS-7') });
    return [r.status, r.ok ? '' : await r.text()];
  }, target);
  assert.ok(added[0] < 300, added.join(' '));
  await move(greta, 'submitReview');
  await move(admin, 'reviewed');

  const jana = handles(await browser.page());
  await jana.getByRole('link', { name: /Werkskonto/ }).click();
  await jana.locator('.app').waitFor();
  await jana.go('aufgaben/' + target);
  await jana.press('Freigeben');
  await jana.press('Freigeben', jana.dlg());
  await jana.dlg().getByText('Bitte zuerst beim Anmeldedienst bestätigen.').waitFor();
  const popup = jana.context().waitForEvent('page');
  await jana.press('Beim Anmeldedienst bestätigen', jana.dlg());
  await popup;
  await jana.dlg().getByText('Bestätigt als Jana Keller.').waitFor();
  await jana.press('Freigeben', jana.dlg());
  await jana.said('steht jetzt auf „Freigegeben“');
  await jana.go('vorlagen/datei/' + target + '?tab=approval');
  await jana.locator('.signature').first().getByText('Unterschrieben von Jana Keller').waitFor();
  jana.assertClean([401]);
});

test('Empfänger wählen: Freigeber finden Personen beim Namen, ohne Konten sehen zu dürfen', { skip, timeout: 60_000 }, async () => {
  const { body: flow } = await admin.call('GET', '/approval/workflows?q=Einfache');
  const simple = flow.items[0];
  const steps = simple.steps.map(s => (s.status === 'published' ? { ...s, recipientsOpen: true } : s));
  const saved = await admin.evaluate(async ([w, steps]) => (await fetch('/api/v1/approval/workflows/' + w.id, { method: 'PATCH', headers: { 'X-Setzerei': '1', 'Content-Type': 'application/json', 'If-Match': `"${w.version}"` }, body: JSON.stringify({ steps, transitions: w.transitions }) })).status, [simple, steps]);
  assert.equal(saved, 200);
  const file = files.find(f => f.name === 'Seriennummer.plakette').id;
  assert.equal(await greta.evaluate(async (x) => {
    const old = await (await fetch('/api/v1/library/files/' + x + '/content')).text();
    return (await fetch('/api/v1/library/files/' + x + '/content', { method: 'PUT', headers: { 'X-Setzerei': '1', 'Content-Type': 'application/octet-stream' }, body: old.replace('"heightMm"', ' "heightMm"') })).status;
  }, file), 200);
  await greta.go('vorlagen/datei/' + file);
  await greta.press('Zur Freigabe einreichen', greta.bar());
  await greta.press('Zur Freigabe einreichen', greta.dlg());
  await greta.bar().getByText('Als Nächstes dran: Frank Seidel').waitFor();
  await frank.go('aufgaben/' + file);
  await frank.press('Freigeben');
  await frank.dlg().getByRole('combobox').fill('Lena');
  await frank.dlg().getByRole('option', { name: /Lena Hoffmann/ }).click();
  await frank.dlg().locator('.chips-input .chip', { hasText: 'Lena Hoffmann' }).waitFor();
  await frank.press('Freigeben', frank.dlg());
  await frank.said('Seriennummer.plakette steht jetzt auf „Freigegeben“.');
});

/** Lädt eine Datei hoch; body: Text oder Base64 eines Bildes. */
const put = (page, path, body, base64) => page.evaluate(async ([p, b, raw]) => {
  const data = raw ? Uint8Array.from(atob(b), c => c.charCodeAt(0)) : b;
  const r = await fetch('/api/v1/library/files' + p, { method: p.startsWith('?') ? 'POST' : 'PUT', headers: { 'X-Setzerei': '1', 'Content-Type': 'application/octet-stream' }, body: data });
  return { status: r.status, body: await r.json() };
}, [path, body, base64]);
/** PNG mit schwarzem Balken, anders als das Logo der Demo. */
const drawn = (page, height = 100) => page.evaluate((height) => { const c = document.createElement('canvas'); c.width = 200; c.height = 100; c.getContext('2d').fillRect(0, 0, 200, height); return c.toDataURL('image/png').split(',')[1]; }, height);

test('Bilder gehören zur Freigabe: ein getauschtes Logo druckt erst nach der nächsten', { skip, timeout: 120_000 }, async () => {
  const plate = id('Typenschild');
  await admin.go('vorlagen/datei/' + plate + '?tab=approval');
  const files_ = admin.locator('.approval-files').first();
  await files_.getByText('../Bilder/Logo.png').waitFor();
  await files_.getByText(/Festgehalten am/).waitFor();
  assert.equal(await admin.getByText('seit der Freigabe ausgetauscht').count(), 0);
  const logo = files.find(f => f.path === 'Bilder/Logo.png').id;
  const swapped = await put(admin, '/' + logo + '/content', await drawn(admin), true);
  assert.equal(swapped.status, 200, JSON.stringify(swapped.body));

  await greta.go('vorlagen/datei/' + plate);
  const bar = greta.locator('.approval-bar', { hasText: 'seit der Freigabe ausgetauscht' });
  await bar.waitFor();
  await greta.press('Neu freigeben lassen', bar);
  await greta.dlg().getByText('bekommt eine neue Fassung mit gleichem Inhalt', { exact: false }).waitFor();
  await greta.press('Neu freigeben lassen', greta.dlg());
  await greta.bar().getByText('Gedruckt wird bis dahin weiter Fassung 2.0.').waitFor();
  await greta.press('Zur Freigabe einreichen', greta.bar());
  await greta.press('Zur Freigabe einreichen', greta.dlg());
  await greta.bar().getByText('Als Nächstes dran: Frank Seidel').waitFor();
  await frank.go('aufgaben/' + plate);
  await frank.locator('.approval-files').getByText('Die Freigabe hält diese Dateien so fest', { exact: false }).waitFor();
  await frank.locator('.approval-files').getByText('Fassung 1.1').waitFor();

  // Während der Dialog offen ist, tauscht jemand das Logo noch einmal
  await frank.press('Freigeben');
  await frank.dlg().locator('textarea').fill('Neues Logo gesehen.');
  assert.equal((await put(admin, '/' + logo + '/content', await drawn(admin, 60), true)).status, 200);
  await frank.press('Freigeben', frank.dlg());
  await frank.dlg().getByText('wurden ausgetauscht, während Sie geprüft haben', { exact: false }).waitFor();
  await frank.locator('.approval-files').getByText('Fassung 1.2').waitFor();
  await frank.press('Freigeben', frank.dlg());
  await frank.said('Typenschild.plakette steht jetzt auf „Freigegeben“.');
});

test('Der Satz zur Unterschrift ändert sich, während der Dialog offen ist: Er wird neu gezeigt, nicht still unterschrieben', { skip, timeout: 120_000 }, async () => {
  const target = id('Sperretikett');
  const old = await greta.evaluate(async (x) => (await fetch('/api/v1/library/files/' + x + '/content')).text(), target);
  assert.equal((await put(greta, '/' + target + '/content', old.replace('QS-7', 'QS-8').replace('QS-07', 'QS-8'))).status, 200);
  for (const [page, name] of [[greta, 'submitReview'], [admin, 'reviewed']]) {
    const { draft } = (await page.call('GET', '/approval/files/' + target)).body;
    const to = draft.transitions.find(x => x.nameKey === 'approval.builtIn.go.' + name).to;
    assert.equal((await page.call('POST', '/approval/changes', { items: [{ fileId: target, revisionId: draft.revisionId, stepId: draft.step.id }], to })).body.results[0].ok, true);
  }
  await frank.go('aufgaben/' + target);
  await frank.press('Freigeben');
  await frank.dlg().locator('textarea').fill('Nummer stimmt.');
  await frank.dlg().locator('input[type=password]').fill(server.password());
  const flow = (await admin.call('GET', '/approval/workflows?q=Unterschrift')).body.items[0];
  const saved = await admin.evaluate(async (w) => (await fetch('/api/v1/approval/workflows/' + w.id, { method: 'PATCH', headers: { 'X-Setzerei': '1', 'Content-Type': 'application/json', 'If-Match': `"${w.version}"` }, body: JSON.stringify({ steps: w.steps.map(s => (s.signature ? { ...s, meaning: 'Ich habe das Etikett auch am Teil geprüft.' } : s)), transitions: w.transitions }) })).status, flow);
  assert.equal(saved, 200);
  await frank.press('Freigeben', frank.dlg());
  await frank.dlg().getByText('wurde inzwischen geändert', { exact: false }).waitFor();
  await frank.dlg().getByText('Ich habe das Etikett auch am Teil geprüft.').waitFor();
  assert.equal(await frank.dlg().locator('textarea').inputValue(), 'Nummer stimmt.');
  assert.equal((await frank.call('GET', '/approval/files/' + target)).body.draft.step.status, 'locked');
  await frank.dlg().locator('input[type=password]').fill(server.password());
  await frank.press('Freigeben', frank.dlg());
  await frank.said('Sperretikett.plakette steht jetzt auf „Freigegeben“');
  await frank.go('vorlagen/datei/' + target + '?tab=approval');
  await frank.locator('.signature').first().getByText('Ich habe das Etikett auch am Teil geprüft.').waitFor();
});

test('Sammelentscheidung sagt, für wie viele Dateien ein Wechsel gilt und wer nicht dabei ist', { skip, timeout: 120_000 }, async () => {
  const text = await admin.evaluate(async (x) => (await fetch('/api/v1/library/files/' + x + '/content')).text(), id('Seriennummer'));
  const folder = folders.find(f => f.path === 'Produktion').id;
  for (const [page, name] of [[admin, 'Eigenes'], [greta, 'Fremdes']]) {
    const made = await put(page, '?folder=' + folder + '&name=' + name + '.plakette', text);
    assert.ok(made.status < 300, JSON.stringify(made.body));
    const file = made.body.file ?? made.body;
    const { draft } = (await page.call('GET', '/approval/files/' + file.id)).body;
    const to = draft.transitions.find(x => x.nameKey === 'approval.builtIn.go.submit').to;
    assert.equal((await page.call('POST', '/approval/changes', { items: [{ fileId: file.id, revisionId: draft.revisionId, stepId: draft.step.id }], to })).body.results[0].ok, true);
  }
  await admin.go('aufgaben?show=open');
  for (const name of ['Eigenes', 'Fremdes']) await admin.row(name).getByRole('checkbox').check();
  await admin.press('Entscheiden …');
  const approve = admin.dlg().getByRole('radio', { name: /^Freigeben/ });
  await approve.getByText('1 von 2 Dateien').waitFor();
  await approve.click();
  await admin.dlg().getByText('Nicht dabei: Eigenes.plakette. Daran waren Sie schon beteiligt', { exact: false }).waitFor();
  await admin.press('Freigeben', admin.dlg());
  await admin.said('Fremdes.plakette steht jetzt auf „Freigegeben“.');
  await admin.row('Eigenes').getByText('Freigabe', { exact: false }).first().waitFor();
});

test('Kopieren: Der Dialog sagt vorher, was es für die Freigabe heißt', { skip, timeout: 90_000 }, async () => {
  await greta.go('vorlagen?folder=' + folders.find(f => f.path === 'Kennzeichnung').id);
  await greta.row('Regalpreis').getByRole('button', { name: 'Weitere Aktionen' }).click();
  await greta.getByRole('menuitem', { name: 'Kopieren …' }).or(greta.getByRole('menuitem', { name: /^Kopieren/ })).first().click();
  await greta.dlg().getByRole('treeitem', { name: 'Lager' }).first().click();
  await greta.dlg().getByText('Hier gilt kein Freigabeablauf', { exact: false }).waitFor();
  await greta.dlg().getByRole('treeitem', { name: 'Produktion' }).first().click();
  await greta.dlg().getByText('Die Kopie beginnt als Entwurf', { exact: false }).waitFor();
  await greta.press('Abbrechen', greta.dlg());
});

test('360 Pixel breit läuft keine Seite über', { skip, timeout: 120_000 }, async () => {
  const phone = await as('frank', undefined, { width: 360, height: 740, colorScheme: 'dark' });
  const flow = (await phone.call('GET', '/approval/workflows')).body.items[0].id;
  for (const route of ['aufgaben', 'aufgaben?show=open', 'aufgaben/' + id('Regalpreis'), 'vorlagen/datei/' + id('Regalpreis') + '?tab=approval', 'freigabe/ablaeufe', 'freigabe/ablaeufe/' + flow]) {
    await phone.go(route);
    assert.ok(await phone.evaluate(() => document.documentElement.scrollWidth <= innerWidth), route);
  }
  // Wo die Spalte „Schritt“ fehlt, steht der geplante Wechsel mit seinem Zeitpunkt unter dem Namen.
  await phone.go('aufgaben?show=scheduled');
  await phone.row('Aktionspreis').getByText(/Freigeben am \d\d\.\d\d\./).waitFor();
  phone.assertClean([401]);
});

test('Keine Fehler im Browser', { skip }, () => { for (const page of [admin, greta, frank]) page.assertClean([401, 403, 409, 422]); });
