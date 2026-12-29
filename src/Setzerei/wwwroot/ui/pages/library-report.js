// SPDX-License-Identifier: MIT
// Bericht über Vorlagen als Datei: was auf ihnen steht, welche Variablen sie haben und welche gleich aufgebaut sind.

import { t, h, dialog, download, form } from '../kit.js';
import { ROOT } from '../library.js';

/** So viele Vorlagen nimmt der Server höchstens mit Bildern, siehe LibraryReports.cs. */
const MAX_PREVIEWS = 200;

/**
 * Fragt nach der Dateiart und lädt den Bericht herunter.
 * @param {Array<{id: string, name: string}>} files
 * @param {{id: string, name: string}} [folder] Ordner samt allem darunter
 * @param {string} [revision] eine bestimmte Fassung, nur bei einer Datei
 */
export function reportDialog(files, folder, revision) {
  const pictures = files.length <= MAX_PREVIEWS;
  const f = form({ values: { format: 'csv', previews: false }, fields: [
    { name: 'format', type: 'radio', label: 'library.report.format', options: ['csv', 'json', 'xml'].map(x => ({ value: x, label: 'library.report.format.' + x })) },
    { name: 'previews', type: 'bool', label: 'library.report.previews', help: 'library.report.previewsHelp', visibleIf: (v) => pictures && v.format !== 'csv' },
  ] });
  return dialog({
    title: t('library.report.title', { count: folder ? 2 : files.length }), icon: 'report', size: 'small',
    body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('library.report.text')), f),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'library.report.action', kind: 'primary', icon: 'download', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      await download('/library/report?format=' + v.values.format, { method: 'POST', body: { fileIds: files.map(x => x.id), folderIds: folder ? [folder.id === ROOT ? 'root' : folder.id] : [], revision: revision || null, previews: v.values.format !== 'csv' && !!v.values.previews } });
      return true;
    } }],
  }).closed;
}
