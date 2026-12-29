// SPDX-License-Identifier: MIT
// Bilder und Daten, die eine Vorlage aus der Ablage holt: welche Fassung die Freigabe festhält, was sich seitdem geändert hat und was sie
// nicht umfasst.

import { t, h, api, seg, chip, fmt, icon, notice } from '../kit.js';
import { fileHref } from '../library.js';

export const revisionFiles = (revisionId, signal) => api.get('/approval/revisions/' + seg(revisionId) + '/files', { signal, background: true });
const any = (r) => r.files.length + r.valuePaths.length + r.connections.length > 0;

/** Festgehaltene Dateien, die in der Ablage inzwischen anders sind. */
export const changedFiles = (r) => (r.fixedAt ? r.files.filter(f => f.changed && f.current) : []);

/** Stand einer Datei als Text, mit Hinweis, wenn etwas zu beachten ist. */
function state(f, fixed) {
  const revision = (number) => t('library.revision', { number });
  if (!fixed) {
    if (f.current) return [revision(f.current), f.draft ? chip(t('approval.files.draft', { number: f.draft }), { tone: 'warning' }) : null];
    return [chip(t(f.draft ? 'approval.files.unapproved' : 'approval.files.missing'), { tone: 'critical', icon: 'alert' })];
  }
  if (!f.fixed) return [chip(t(!f.current ? 'approval.files.missing' : f.governed ? 'approval.files.addedGoverned' : 'approval.files.added'), { tone: f.current && f.governed ? undefined : 'critical', icon: f.current && f.governed ? undefined : 'alert' })];
  return [revision(f.fixed), !f.current ? chip(t('approval.files.gone'), { tone: 'critical', icon: 'alert' }) : f.changed ? chip(t('approval.files.changed', { number: f.current }), { tone: 'warning' }) : null];
}

/** Was die Freigabe nicht umfasst, als Zeilen einer Liste. */
function outside(r) {
  return [
    ...r.valuePaths.map(p => h('li', {}, t(p.governed ? 'approval.files.valueGoverned' : 'approval.files.value', { path: p.path }))),
    ...r.connections.map(name => h('li', {}, t('approval.files.connection', { name }))),
  ];
}

/**
 * Abschnitt zu einer Fassung; null, wenn sie nichts aus der Ablage holt.
 * @param {object} r RevisionFiles der API
 * @param {{again?: Node|null, quiet?: boolean}} [o] again: Knopf, der die jetzigen Dateien neu zur Freigabe bringt; steht nur, wenn sich etwas
 *   geändert hat; quiet: ohne diesen Hinweis, weil er schon in der Leiste über der Vorschau steht
 */
export function filesSection(r, o = {}) {
  if (!any(r)) return null;
  const changed = changedFiles(r).length;
  const rest = outside(r);
  return h('div', { class: 'stack approval-files' },
    r.files.length ? h('p', { class: 'muted' }, r.fixedAt ? t('approval.files.fixedAt', { at: fmt.dateTimeShort(r.fixedAt) }) : t('approval.files.willFix')) : null,
    r.files.length ? h('ul', { class: 'plain-list approval-file-list' }, r.files.map(f => h('li', {}, icon(/\.(csv|txt|tsv|xlsx?|json|xml)$/i.test(f.path) ? 'file' : 'image', { size: 16 }),
      h('span', { class: 'approval-file-text' }, f.fileId ? h('a', { href: fileHref(f.fileId) }, f.path) : h('span', {}, f.path), h('span', { class: 'row small' }, state(f, !!r.fixedAt)))))) : null,
    changed && !o.quiet ? notice('info', [h('p', {}, t('approval.files.changedHelp', { count: changed })), o.again]) : null,
    rest.length ? notice('warning', [h('strong', {}, t('approval.files.outside')), h('ul', { class: 'result-list' }, rest)]) : null);
}

/**
 * Hinweis vor einer Freigabe: was fehlt und was sie nicht umfasst. null, wenn alles festgehalten wird.
 * @param {Array<{name: string, files: object}>} list Vorlagen mit ihren RevisionFiles
 */
export function releaseWarning(list) {
  const rows = list.map(({ name, files: r }) => ({ name, lines: [...r.files.filter(f => !f.current).map(f => h('li', {}, t(f.draft ? 'approval.files.unapprovedPath' : 'approval.files.missingPath', { path: f.path }))), ...outside(r)] })).filter(x => x.lines.length);
  if (!rows.length) return null;
  return notice('warning', [h('strong', {}, t('approval.files.heed')), rows.map(x => [list.length > 1 ? h('p', {}, x.name) : null, h('ul', { class: 'result-list' }, x.lines)])]);
}
