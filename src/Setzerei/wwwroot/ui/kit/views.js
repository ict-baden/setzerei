// SPDX-License-Identifier: MIT
// Gespeicherte Ansichten: Name für Filter, Sortierung und Spalten. Persönliche liegen in den Einstellungen der Person, geteilte auf
// dem Server (/history/views). Benutzt von dataList() und den Auswertungen.

import { t } from '../i18n.js';
import { api } from '../api.js';
import { prefs } from '../store.js';
import { seg } from '../util.js';
import { dialog, toast } from './dialog.js';
import { form } from './form.js';

/** Speicher der persönlichen Ansichten einer Liste. Eine Ansicht: { id, name, query, columns }. */
export function personalViews(id) {
  const key = 'views.' + id;
  const items = () => prefs.get(key) || [];
  return {
    items,
    async save(v) {
      const saved = { id: 'v' + Date.now().toString(36), name: v.name, query: v.query, columns: v.columns };
      await prefs.set(key, [...items().filter(x => x.name.toLowerCase() !== v.name.toLowerCase()), saved]);
      return saved;
    },
    async remove(v) {
      const rest = items().filter(x => x.id !== v.id);
      await prefs.set(key, rest.length ? rest : null);
    },
  };
}

/**
 * Speicher auf dem Server: eigene Ansichten und solche, die jemand für alle freigegeben hat.
 * @param {string} list Name der Liste in der API, z. B. „history.jobs“
 * @param {{canShare?: boolean}} [o] canShare: Die Person darf für alle speichern
 */
export function sharedViews(list, o = {}) {
  let items = [];
  const tidy = (v) => ({ ...v, columns: v.columns?.length ? v.columns : null });
  return {
    canShare: !!o.canShare,
    items: () => items,
    async load(signal) { items = (await api.get('/history/views', { query: { list }, signal, background: true })).items.map(tidy); },
    async save(v) {
      const old = items.find(x => x.editable && !!x.shared === !!v.shared && x.name.toLowerCase() === v.name.toLowerCase());
      const body = { list, name: v.name, shared: !!v.shared, query: v.query, columns: v.columns || [] };
      const saved = tidy(old ? await api.put('/history/views/' + seg(old.id), { ...body, version: old.version }) : await api.post('/history/views', body));
      items = [...items.filter(x => x.id !== saved.id), saved].sort((a, b) => a.name.localeCompare(b.name));
      return saved;
    },
    async remove(v) {
      await api.del('/history/views/' + seg(v.id), { version: v.version });
      items = items.filter(x => x.id !== v.id);
    },
  };
}

/**
 * Fragt nach dem Namen und speichert. Ein vorhandener Name überschreibt die alte Ansicht.
 * @param {object} store Speicher
 * @param {object|null} current offene Ansicht, deren Name vorgeschlagen wird
 * @param {() => {query: object, columns?: string[]}} content was gespeichert wird
 * @returns {Promise<object|null>} die gespeicherte Ansicht oder null
 */
export async function askView(store, current, content) {
  const f = form({
    values: { name: current?.name, shared: !!current?.shared },
    fields: [{ name: 'name', type: 'text', label: 'ui.view.name', maxLength: 60, help: 'ui.view.nameHelp' }, store.canShare ? { name: 'shared', type: 'bool', label: 'ui.view.shareAll', help: 'ui.view.shareAllHelp' } : null],
  });
  const saved = await dialog({
    title: t('ui.view.saveTitle'), icon: 'save', size: 'small', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      return v.ok ? store.save({ ...content(), ...v.values }) : false;
    } }],
  }).closed;
  if (saved) toast(t('ui.view.saved', { name: saved.name }), 'success');
  return saved || null;
}
