// SPDX-License-Identifier: MIT
// Gemeinsames der Seiten für Abgleich und Übernahme: Wege, Zustände, Ordnerwahl, Zuordnungen.

import { t, h, replace, api, seg, button, chip, errorNotice, errorText, fmt, icon, isAbort, loading, notice, setBusy, statusDot, toast } from '../kit.js';
import { loadFolders, pickFile, pickFolder } from '../library.js';

export const SYNC = '/verwaltung/abgleich';
export const sourceHref = (id, tab) => '#' + SYNC + '/quelle/' + seg(id) + (tab ? '?tab=' + tab : '');
export const partnerHref = (id) => '#' + SYNC + '/zugang/' + seg(id);
export const runHref = (id) => '#' + SYNC + '/lauf/' + seg(id);
export const PARTS = ['webApps', 'automations', 'variables', 'connections'];

const RUN_DOT = { planning: 'busy', ready: 'warning', running: 'busy', done: 'good', partial: 'warning', failed: 'critical', canceled: 'off', outdated: 'off' };

/** Zustand eines Laufs als Punkt mit Text. */
export const runState = (r) => statusDot(RUN_DOT[r.state], t(r.canceling ? 'exchange.run.canceling' : 'exchange.run.state.' + r.state), { title: r.error ? errorText(r.error) : undefined });

/** Wie es um eine Quelle steht: das Dringendste zuerst. */
export function sourceState(s) {
  if (!s.enabled) return statusDot('off', t('security.status.disabled'));
  if (s.openRun) return runState(s.openRun);
  if (s.lastError) return statusDot('critical', t('exchange.source.unreachable'), { title: errorText(s.lastError) });
  if (!s.lastRun) return statusDot('unknown', t('exchange.source.never'));
  return runState(s.lastRun);
}

/** Teile, die mitkommen, als Haken im Formular; Werte sind die Namen aus PARTS. */
export const partOptions = (offered) => PARTS.map(p => ({ value: p, label: 'exchange.part.' + p, help: offered && !offered[p] ? 'exchange.part.notOffered' : 'exchange.part.' + p + '.help' }));
export const partsOf = (list) => Object.fromEntries(PARTS.map(p => [p, list.includes(p)]));
export const partList = (parts) => PARTS.filter(p => parts?.[p]);
export const partsText = (parts) => [t('exchange.part.files'), ...partList(parts).map(p => t('exchange.part.' + p))].join(', ');

/** Zeitplan in einem Satz. */
export function scheduleText(s) {
  if (!s) return t('exchange.schedule.none');
  if (s.kind === 'interval') return t('exchange.schedule.every', { time: fmt.duration(s.minutes * 60_000) });
  return t('exchange.schedule.at', { times: s.times.join(', ') });
}

/** Feld für Ordner dieses Servers: eine Liste, die man über die Ordnerwahl ergänzt. names: Pfade schon bekannter Kennungen. */
export function folderListField(names) {
  return ({ value, changed, describedBy }) => {
    let ids = [...(value || [])];
    const list = h('ul', { class: 'path-list' });
    const add = button({ label: 'exchange.folders.add', icon: 'plus', size: 'small', onClick: async () => {
      const f = await pickFolder({ title: t('exchange.folders.add'), confirmLabel: 'ui.common.add', exclude: ids });
      if (!f?.id || ids.includes(f.id)) return;
      names.set(f.id, f.path);
      ids.push(f.id);
      draw();
      changed();
    } });
    const el = /** @type {any} */ (h('div', { class: 'stack-small', role: 'group', 'aria-describedby': describedBy }, list, h('div', {}, add)));
    function draw() {
      list.hidden = !ids.length;
      replace(list, ids.map(id => h('li', {}, icon('folder', { size: 15 }), h('span', { class: 'grow' }, names.get(id) ?? t('exchange.folders.gone')),
        button({ icon: 'close', title: 'ui.common.remove', kind: 'ghost', size: 'small', onClick: () => { ids = ids.filter(x => x !== id); draw(); changed(); add.focus(); } }))));
    }
    el.getValue = () => ids;
    el.setValue = (v) => { ids = [...(v || [])]; draw(); };
    draw();
    return el;
  };
}

/** Pfad, der lieber hinter einem Schrägstrich umbricht als mitten im Namen. */
export const pathText = (path) => h('span', {}, ...String(path ?? '').split(/(?<=\/)/).flatMap((part, i) => (i ? [h('wbr'), part] : [part])));

/** Feld für einen Zielordner dieses Servers; null ist die oberste Ebene. names wie oben. */
export function targetField(names, o = {}) {
  return ({ id, value, changed, describedBy }) => {
    let current = value ?? null;
    const text = h('span', { class: 'grow' });
    const pick = button({ label: 'exchange.target.change', icon: 'folder', size: 'small', onClick: async () => {
      const f = await pickFolder({ title: t('exchange.target.pick'), right: o.right, start: current });
      if (!f) return;
      current = f.id;
      if (f.id) names.set(f.id, f.path);
      draw();
      changed();
    } });
    pick.id = id;
    const el = /** @type {any} */ (h('div', { class: 'picked', role: 'group', 'aria-describedby': describedBy }, icon('folder', { size: 16 }), text, pick));
    const draw = () => replace(text, current ? names.get(current) ?? t('exchange.folders.gone') : t('library.root'));
    el.getValue = () => current;
    el.setValue = (v) => { current = v ?? null; draw(); };
    draw();
    return el;
  };
}

/** Ordner der Quelle als eingerückte Haken; ein gewählter Ordner bringt alles darunter mit. */
export function remoteFolderField(folders) {
  const byParent = Map.groupBy(folders, f => f.parentId ?? '');
  const rows = [];
  const walk = (parent, depth, chain) => { for (const f of (byParent.get(parent) || []).sort((a, b) => a.name.localeCompare(b.name))) { rows.push({ ...f, depth, chain }); walk(f.id, depth + 1, [...chain, f.id]); } };
  walk('', 0, []);
  return ({ id, value, changed, describedBy }) => {
    let picked = new Set(value || []);
    const boxes = new Map();
    const filter = rows.length > 15 ? h('input', { type: 'search', class: 'input', placeholder: t('ui.list.search'), 'aria-label': t('ui.list.search'), oninput: () => { const q = filter.value.trim().toLowerCase(); for (const [f, row] of items) row.hidden = !!q && !f.name.toLowerCase().includes(q); } }) : null;
    const items = rows.map((f) => {
      const box = h('input', { type: 'checkbox', class: 'check', id: id + '-' + f.id, onchange: () => { if (box.checked) picked.add(f.id); else picked.delete(f.id); draw(); changed(); } });
      boxes.set(f.id, box);
      return /** @type {const} */ ([f, h('label', { class: 'check-row', for: id + '-' + f.id, style: { '--depth': String(Math.min(f.depth, 6)) } }, box, icon('folder', { size: 15 }), h('span', { class: 'grow' }, f.name), h('span', { class: 'muted small' }, t('exchange.folders.files', { count: f.files })))]);
    });
    const el = /** @type {any} */ (h('div', { class: 'stack-small', role: 'group', 'aria-describedby': describedBy }, filter, h('div', { class: 'check-list check-list-scroll check-list-tree' }, items.map(x => x[1]))));
    /** Was unter einem gewählten Ordner liegt, ist schon dabei. */
    function draw() {
      for (const f of rows) {
        const inherited = f.chain.some(x => picked.has(x));
        const box = boxes.get(f.id);
        box.checked = inherited || picked.has(f.id);
        box.disabled = inherited || f.passage && !picked.has(f.id);
      }
    }
    // Ordner, die es an der Quelle nicht mehr gibt, bleiben in der Auswahl, damit Speichern nichts still ändert
    el.getValue = () => [...picked].filter(x => !rows.find(r => r.id === x)?.chain.some(c => picked.has(c))).sort();
    el.setValue = (v) => { picked = new Set(v || []); draw(); };
    draw();
    return el;
  };
}

/** Pfade aller Ordner dieses Servers nach Kennung. */
export async function folderNames(signal) {
  const model = await loadFolders(signal);
  return new Map(model.all.map(f => [f.id, f.path]));
}

/** Woraus man das Gegenstück wählt; Dateien und Ordner über die Ablage. */
const LISTS = { printer: '/printers', printerGroup: '/printer-groups', connection: '/connections', replacement: '/replacements', webhook: '/webhooks' };

/**
 * Zuordnungen einer Quelle: was dort steht, was hier dafür gilt. Gespeichert wird jede Wahl sofort.
 * @param {string} sourceId
 * @param {{signal: AbortSignal, onChange?: (open: number) => void}} o
 */
export function mappingEditor(sourceId, o) {
  const url = '/sync/sources/' + seg(sourceId) + '/mappings';
  const host = h('div', { class: 'stack' }, loading());
  let items = [];
  const lists = new Map();
  async function load() {
    try {
      items = (await api.get(url, { signal: o.signal })).items;
      await Promise.all([...new Set(items.map(m => m.kind))].filter(k => LISTS[k] && !lists.has(k)).map(async (k) => {
        try { lists.set(k, await api.all(LISTS[k], { signal: o.signal, background: true })); } catch (e) { if (isAbort(e)) throw e; lists.set(k, null); }
      }));
      draw();
    } catch (e) { if (!isAbort(e)) replace(host, errorNotice(e, load)); }
  }
  const same = (m) => lists.get(m.kind)?.find(x => x.name.localeCompare(m.remoteName, undefined, { sensitivity: 'accent' }) === 0);
  async function save(changes) {
    items = (await api.put(url, { items: changes })).items;
    draw();
    o.onChange?.(items.filter(m => !m.localId).length);
  }
  function choice(m) {
    if (!LISTS[m.kind]) {
      const b = button({ text: m.localName ?? t('exchange.map.choose'), icon: m.kind, size: 'small', onClick: async () => {
        const f = m.kind === 'file' ? await pickFile({ title: t('exchange.map.pick', { name: m.remoteName }) }) : await pickFolder({ title: t('exchange.map.pick', { name: m.remoteName }) });
        if (f?.id) await save([{ kind: m.kind, remoteId: m.remoteId, localId: f.id }]).catch(toast);
      } });
      return b;
    }
    const list = lists.get(m.kind);
    if (!list) return h('span', { class: 'muted' }, m.localName ?? t('exchange.map.noRight'));
    const select = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', 'aria-label': t('exchange.map.pick', { name: m.remoteName }) }, h('option', { value: '' }, t('exchange.map.none')),
      m.localId && !list.some(x => x.id === m.localId) ? h('option', { value: m.localId }, m.localName ?? t('exchange.folders.gone')) : null, list.map(x => h('option', { value: x.id }, x.name))));
    select.value = m.localId ?? '';
    select.addEventListener('change', () => save([{ kind: m.kind, remoteId: m.remoteId, localId: select.value || null }]).catch((e) => { toast(e); select.value = m.localId ?? ''; }));
    return select;
  }
  function draw() {
    if (!items.length) { replace(host, h('p', { class: 'muted' }, t('exchange.map.empty'))); return; }
    const at = document.activeElement?.closest?.('[data-map]')?.getAttribute('data-map');
    const matches = items.filter(m => !m.localId && same(m));
    const all = matches.length ? button({ text: t('exchange.map.same', { count: matches.length }), icon: 'check', size: 'small', onClick: async () => { setBusy(all, true); try { await save(matches.map(m => ({ kind: m.kind, remoteId: m.remoteId, localId: same(m).id }))); } catch (e) { toast(e); setBusy(all, false); } } }) : null;
    replace(host, all ? h('div', {}, all) : null, h('ul', { class: 'map-list' }, items.map(m => h('li', { dataset: { map: m.kind + m.remoteId } },
      h('span', { class: 'map-from' }, h('span', { class: 'muted small' }, t('exchange.reference.' + m.kind)), h('strong', {}, m.remoteName)), icon('arrowRight', { size: 16 }), choice(m),
      m.localId ? null : chip(t('exchange.map.open'), { tone: 'warning', icon: 'alert' })))));
    if (at) /** @type {HTMLElement} */ (host.querySelector(`[data-map="${CSS.escape(at)}"] :is(select, button)`))?.focus();
  }
  load();
  return host;
}

/** Fehler eines Laufs oder einer Quelle mit dem, was man dagegen tun kann. */
export const errorNote = (e, action) => notice('error', errorText(e), action);
