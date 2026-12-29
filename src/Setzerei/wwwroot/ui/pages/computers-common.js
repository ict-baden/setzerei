// SPDX-License-Identifier: MIT
// Gemeinsames der Seiten für Computer und Standorte: Zustand als Text, Wege, Auswahllisten, Verbinden, Sperren und Löschen.

import { t, h, replace, api, seg, can, live, ago, confirm, form, dialog, isAbort, statusDot, tabs, toast } from '../kit.js';
import { throwRest } from './security-users.js';

/** Zustände in der Reihenfolge ihrer Dringlichkeit. */
export const COMPUTER_STATES = ['updateRequired', 'disconnected', 'pending', 'connected', 'blocked'];
const TONES = { connected: 'good', disconnected: 'critical', updateRequired: 'warning', pending: 'unknown', blocked: 'off' };

/** Eines dieser Rechte braucht, wer mit Computern arbeitet; sehen darf sie, wer ihre Druckergruppe sieht. */
export const COMPUTER_RIGHTS = ['printers.computers', 'printers.manage'];

export const computerPath = (id) => '#/computer/' + seg(id);
export const connectPath = (id) => computerPath(id) + '/verbinden';
export const sitePath = (id) => '#/standorte?id=' + encodeURIComponent(id);
export const stateTone = (state) => TONES[state] || 'unknown';

/** Zustand eines Computers. Getrennte sagen dazu, wann sie zuletzt da waren. */
export function computerState(c) {
  const text = t('computers.state.' + c.state);
  return statusDot(stateTone(c.state), c.state === 'disconnected' && c.seenAt ? [text, ' · ', ago(c.seenAt)] : text, { title: t('computers.stateHelp.' + c.state) });
}

/** Zahl der Drucker, mit denen, die gestört sind. */
export const printerCount = (c) => (c.printers ? [String(c.printers), c.printersDown ? h('span', { class: 'critical-text' }, ' · ', t('printers.faultCount', { count: c.printersDown })) : null] : h('span', { class: 'muted' }, '0'));

export const loadSites = async (signal) => (await api.get('/sites', { signal, background: true })).items;
export const siteOptions = (sites) => sites.map(s => ({ value: s.id, text: s.name }));

/** Standort als Auswahlfeld. */
export const siteField = (sites, extra = {}) => ({ name: 'siteId', type: 'select', label: 'computers.field.site', optional: true, hideOptional: true, emptyLabel: 'computers.noSite', options: siteOptions(sites), ...extra });

/** Umschalter zwischen den Listen. */
export function switcher(ctx, active) {
  const items = [{ id: '/computer', label: 'computers.nav' }, { id: '/standorte', label: 'computers.sites' }, ...(can(COMPUTER_RIGHTS) ? [{ id: '/computer/treiber', label: 'computers.drivers' }] : [])];
  return tabs({ items, active, label: t('computers.nav'), onChange: (id) => ctx.navigate('#' + id) });
}

/** Ruft fn, wenn sich an Computern oder Druckern etwas ändert, höchstens einmal je Sekunde. */
export function followComputers(ctx, fn, topics = ['computers', 'printers']) {
  let timer = null;
  const soon = () => { timer ??= setTimeout(() => { timer = null; Promise.resolve(fn()).catch(e => { if (!isAbort(e)) console.warn(e); }); }, 1000); };
  for (const topic of topics) ctx.onDispose(live.on(topic, soon));
  ctx.onDispose(live.onResync(soon));
  ctx.onDispose(() => clearTimeout(timer));
}

/** Rückfrage vor dem Sperren: Aufträge warten dann. */
export const blockQuestion = (rows) => ({ title: t('computers.block'), text: t('computers.blockText', { count: rows.length }), confirmLabel: 'computers.block', danger: true });
/** Rückfrage vor dem Löschen. Verbundene lehnt der Server ab; das soll vorher dastehen. */
export function deleteQuestion(rows) {
  const connected = rows.filter(c => c.state === 'connected').length;
  return { title: t('computers.delete'), text: t('computers.deleteText', { count: rows.length }) + (connected ? ' ' + t('computers.deleteConnected', { count: connected }) : ''), confirmLabel: 'ui.common.delete', danger: true };
}

/** Sperrt oder entsperrt einen Computer. Liefert den neuen Stand oder null. */
export async function setBlocked(c, blocked) {
  if (blocked && !await confirm(blockQuestion([c]))) return null;
  const next = await api.patch('/computers/' + seg(c.id), { blocked }, { version: c.version });
  toast(t(blocked ? 'computers.blocked.done' : 'computers.unblocked.done', { name: next.name }), 'success');
  return next;
}

/** Fragt nach und löscht. Ein verbundener wird dafür zuerst gesperrt. true, wenn er weg ist. */
export async function deleteComputer(c) {
  const path = '/computers/' + seg(c.id);
  if (c.state === 'connected' && !c.printers) {
    if (!await confirm({ title: t('computers.delete'), text: t('computers.blockAndDeleteText', { name: c.name }), confirmLabel: 'computers.blockAndDelete', danger: true })) return false;
    const blocked = await api.patch(path, { blocked: true }, { version: c.version });
    try {
      await api.del(path, { version: blocked.version });
    } catch (e) {
      await api.patch(path, { blocked: false }, { version: blocked.version }).catch(() => {}); // etwa wegen Druckern, die man hier nicht sieht: Dann soll er weiter drucken
      throw e;
    }
  } else {
    if (!await confirm(deleteQuestion([c]))) return false;
    await api.del(path, { version: c.version });
  }
  toast(t('computers.deleted', { name: c.name }), 'success');
  return true;
}

/**
 * Standort anlegen (site fehlt) oder ändern.
 * @param {object} [site]
 * @returns {Promise<object|null>} Antwort oder null bei Abbruch
 */
export function editSite(site) {
  const f = form({
    values: site || {},
    fields: [
      { name: 'name', type: 'text', label: 'computers.field.siteName', maxLength: 100, help: 'computers.site.nameHelp' },
      { name: 'address', type: 'textarea', rows: 2, label: 'computers.field.address', maxLength: 500, optional: true },
      { name: 'contact', type: 'text', label: 'computers.field.contact', maxLength: 200, optional: true, help: 'computers.site.contactHelp' },
      { name: 'description', type: 'textarea', rows: 2, label: 'computers.field.description', maxLength: 1000, optional: true },
    ],
  });
  return dialog({
    title: t(site ? 'computers.site.edit' : 'computers.site.create'), icon: 'globe', body: f, isDirty: f.isDirty,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: site ? 'ui.common.save' : 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return site ? await api.patch('/sites/' + seg(site.id), f.changes(), { version: site.version }) : await api.post('/sites', v.values); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
}

/** Zahl der Computer eines Standorts mit Ampel. */
export function siteComputers(s) {
  const c = s.computers;
  if (!c.total) return h('span', { class: 'muted' }, t('computers.site.empty'));
  const away = c.disconnected + c.updateRequired;
  return statusDot(c.disconnected ? 'critical' : c.updateRequired ? 'warning' : c.connected ? 'good' : 'unknown', away ? t('computers.site.away', { count: c.total, away }) : t('computers.count', { count: c.total }));
}

/** Drucker eines Standorts mit Ampel. */
export function sitePrinters(s) {
  const p = s.printers;
  if (!p.total) return h('span', { class: 'muted' }, '0');
  const bad = p.error + p.offline;
  return statusDot(bad ? 'critical' : p.warning ? 'warning' : p.ready ? 'good' : 'unknown', bad ? t('computers.site.faults', { count: p.total, faults: bad }) : t('printers.group.printerCount', { count: p.total }));
}

/** Zeichnet eine Reihe von Filterknöpfen mit Zahl. */
export function statePills(root, counts, getQuery, setQuery) {
  root.hidden = !counts.total;
  const focus = root.contains(document.activeElement) ? /** @type {HTMLElement} */ (document.activeElement).dataset.focus : null;
  replace(root, h('div', { class: 'pills' }, COMPUTER_STATES.filter(s => counts[s] || getQuery().state === s).map(s => {
    const on = getQuery().state === s;
    return h('button', { type: 'button', class: ['pill', on && 'is-on'], 'aria-pressed': String(on), 'data-focus': 'pill:' + s, onclick: () => setQuery({ ...getQuery(), state: on ? null : s }) },
      h('span', { class: ['dot', 'dot-' + stateTone(s)], 'aria-hidden': 'true' }), h('strong', {}, String(counts[s])), ' ', t('computers.state.' + s));
  })));
  if (focus) /** @type {HTMLElement|null} */ (root.querySelector('[data-focus="' + CSS.escape(focus) + '"]'))?.focus({ preventScroll: true });
}
