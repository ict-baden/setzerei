// SPDX-License-Identifier: MIT
// Testetikett: zeigt ohne Vorlage, ob ein Drucker druckt. Auf der Seite des Druckers und als Befehl der Suche.

import { t, h, api, can, dialog, form, registerCommand, toast } from '../kit.js';
import { jobHref, newKey, requestKey } from './printing-common.js';
import { throwRest } from './security-users.js';

/** Darf dieses Konto hier ein Testetikett drucken? */
export const canTest = (p) => p.enabled && p.rights.includes('print') && can(['print.submit', 'printers.manage']);

/** Fragt nach der Größe und druckt ein Testetikett über die Warteschlange. */
export async function printTest(p) {
  const f = form({ columns: 2, values: { widthMm: p.loadedMedia?.widthMm || 50, heightMm: p.loadedMedia?.lengthMm || 25 }, fields: [
    { name: 'widthMm', type: 'number', label: 'printing.test.width', unit: 'mm', min: 10, max: 300 }, { name: 'heightMm', type: 'number', label: 'printing.test.height', unit: 'mm', min: 10, max: 300 }] });
  const key = newKey();
  const job = await dialog({
    title: t('printing.test.print'), icon: 'print', size: 'small', body: [h('p', { class: 'dlg-text' }, t('printing.test.text')), f],
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'printing.test.print', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      const input = { printer: p.id, ...v.values };
      try { return await api.post('/print/test', input, { idempotencyKey: await requestKey(key, input) }); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
  if (job) toast(t('printing.test.sent', { printer: job.printer.name }), 'success', { action: { label: 'printing.showJob', onClick: () => { location.hash = jobHref(job.id); } } });
  return job;
}

/** Vom Befehl der Suche aus: erst den Drucker wählen, bei nur einem gleich weiter. */
async function chooseAndTest() {
  try {
    const all = (await api.all('/printers', { query: { 'filter.enabled': 'true', sort: 'name' } })).filter(canTest);
    if (!all.length) { toast(t('printing.test.noPrinter'), 'warning'); return; }
    if (all.length === 1) { await printTest(all[0]); return; }
    const f = form({ fields: [{ name: 'printer', type: 'select', label: 'printing.field.printer', options: all.map(p => ({ value: p.id, text: p.name })) }] });
    const chosen = await dialog({
      title: t('printing.test.print'), icon: 'print', size: 'small', body: f,
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.next', kind: 'primary', submit: true, onClick: () => { const v = f.getValues(); return v.ok && all.find(p => p.id === v.values.printer); } }],
    }).closed;
    if (chosen) await printTest(chosen);
  } catch (e) { toast(e); }
}

registerCommand({ id: 'printers.test', order: 90, label: 'printing.test.print', words: 'printing.test.words', icon: 'print', permission: ['print.submit', 'printers.manage'], run: chooseAndTest });
