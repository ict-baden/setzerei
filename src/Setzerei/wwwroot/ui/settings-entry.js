// SPDX-License-Identifier: MIT
// Ein Eintrag mehr in einer Liste der Einstellungen, dort eingetragen, wo er fehlt: Netz der Druckersuche, Ordner oder Mailserver der Automatiken.

import { t, h, api, dialog, form, seg } from './kit.js';
import { throwRest } from './pages/security-users.js';

/**
 * Fragt nach dem Eintrag und speichert ihn; die übrigen bleiben. Prüfen und Rechte wie in den Einstellungen.
 * @param {{section: string, name: string, title: string, text: string, label: string, help?: string, example?: string, value?: string}} o
 *   section: Bereich wie „automation.access“; name: Feld mit der Liste; title, text, label, help: Sprachschlüssel; value: Vorschlag
 * @returns {Promise<string[]|null>} die neue Liste oder null, wenn abgebrochen
 */
export function addSettingsEntry(o) {
  const f = form({ values: { [o.name]: o.value || '' }, fields: [{ name: o.name, type: 'text', label: o.label, help: o.help, example: o.example, maxLength: 300 }] });
  return dialog({
    title: t(o.title), icon: 'settings', size: 'small', body: [h('p', { class: 'dlg-text' }, t(o.text)), f],
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try {
        const now = await api.get('/settings/' + seg(o.section));
        const list = [...new Set([...now.value[o.name], v.values[o.name]])];
        return (await api.put('/settings/' + seg(o.section), { version: now.version, value: { [o.name]: list } })).value[o.name];
      } catch (e) {
        if (e.fields) e.fields = Object.fromEntries(Object.entries(e.fields).map(([k, x]) => [k.replace(/^value\./, ''), x]));
        return throwRest(f, e);
      }
    } }],
  }).closed;
}
