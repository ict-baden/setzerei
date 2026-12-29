// SPDX-License-Identifier: MIT
// „Verwendet in“: welche Vorlagen, Web-Anwendungen, Arbeitsplätze, Automatiken, Datenverbindungen und Abgleiche etwas benutzen, als Karte und
// als Hinweis vor dem Löschen, Stilllegen und Umbenennen.

import { t, h, api, seg, card, chip, confirm, icon, notice, replace, spinner, errorNotice, isAbort, can } from './kit.js';

const KINDS = {
  webApp: { icon: 'tiles', href: (id) => '#/anwendungen/' + seg(id) },
  station: { icon: 'monitor', href: (id) => '#/arbeitsplaetze/' + seg(id) },
  automation: { icon: 'automation', href: (id) => '#/automatisierung/' + seg(id) },
  connection: { icon: 'layers', href: (id) => '#/daten/verbindungen/' + seg(id) },
  syncSource: { icon: 'swap', href: (id) => '#/verwaltung/abgleich/quelle/' + seg(id) },
  syncPartner: { icon: 'key', href: (id) => '#/verwaltung/abgleich/zugang/' + seg(id) },
};

/** Körper der Anfrage: Kennungen oder, bei der Ablage, { fileIds, folderIds }. */
const body = (what) => (Array.isArray(what) ? { ids: what } : what);
/** @returns {Promise<{total: number, files: object[], places: object[]}>} */
const fetchUsage = (path, what, o = {}) => api.post(path + '/usage', body(what), { background: true, ...o });

const row = (symbol, kind, link, extra) => h('li', { class: 'row' }, icon(symbol, { size: 16 }), h('span', { class: 'sr-only' }, kind), link, extra);
/** Zeilen der Liste; max: höchstens so viele. */
function entries(u, max = Infinity) {
  const files = u.files.map(f => row('template', t('ui.usage.kind.template'), can('library.view') ? h('a', { href: '#/vorlagen/datei/' + seg(f.id) }, f.path) : f.path));
  const places = u.places.map(p => row(KINDS[p.kind].icon, t('ui.usage.kind.' + p.kind), h('a', { href: KINDS[p.kind].href(p.id) }, p.name),
    p.via === 'direct' ? null : chip(t('ui.usage.via.' + p.via), { title: t('ui.usage.via.' + p.via + 'Help'), tone: p.via === 'name' ? 'warning' : undefined })));
  return [...places, ...files].slice(0, max);
}
function list(u, max) {
  const items = entries(u, max);
  const rest = u.total - items.length;
  return [items.length ? h('ul', { class: 'plain-list' }, items) : null, rest > 0 ? h('p', { class: 'muted small' }, t(items.length ? 'ui.usage.more' : 'ui.usage.hidden', { count: rest })) : null];
}

/** Inhalt der Karte „Verwendet in“. path: Weg der Schnittstelle, z. B. „/variables“; what: Kennungen oder { fileIds, folderIds }. */
export function usageList(ctx, path, what) {
  const box = h('div', { class: 'usage' }, spinner({ small: true }));
  const load = async () => {
    try {
      const u = await fetchUsage(path, what, { signal: ctx.signal });
      replace(box, u.total ? list(u) : h('p', { class: 'muted' }, t('ui.usage.none')));
    } catch (e) { if (!isAbort(e)) replace(box, errorNotice(e, load)); }
  };
  load();
  return box;
}

/** Karte „Verwendet in“. */
export const usageCard = (ctx, path, what) => card({ title: t('ui.usage.title'), body: usageList(ctx, path, what) });

/** Hinweis für Rückfragen: wo es noch verwendet wird. Leer, wenn nirgends oder nicht zu erfahren. */
export async function usageWarning(path, what) {
  const u = await fetchUsage(path, what).catch(() => null);
  return u?.total ? h('div', { class: 'stack usage' }, h('p', { class: 'dlg-text' }, t('ui.usage.warning', { count: u.total })), list(u, 5)) : null;
}

/** Hinweis neben einem neuen Namen oder Ort: Wer über den alten verweist, findet es danach nicht mehr. */
export function renameWarning(path, what) {
  const box = h('div', { 'aria-live': 'polite' });
  fetchUsage(path, what).then(u => {
    const named = u.places.filter(p => p.via === 'name');
    if (named.length) box.append(notice('warning', t('ui.usage.rename', { count: named.length, names: named.slice(0, 5).map(p => p.name).join(', ') })));
  }, () => {});
  return box;
}

const asked = async (path, ids, title, text) => {
  const used = await usageWarning(path, ids);
  return { title, confirmLabel: 'ui.common.delete', text: used ? h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, text), used) : text };
};

/** Dasselbe als „confirm“ einer Sammelaktion; text: Schlüssel mit count. */
export const bulkDelete = (path, title, text) => (rows) => asked(path, rows.map(r => r.id), t(title), t(text, { count: rows.length }));

/** Rückfrage vor dem Löschen samt allem, was es noch verwendet. */
export async function confirmDelete(path, ids, title, text) {
  return confirm({ ...await asked(path, ids, title, text), danger: true });
}
