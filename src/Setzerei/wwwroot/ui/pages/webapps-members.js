// SPDX-License-Identifier: MIT
// Wer eine Web-Anwendung benutzen darf, mit eigenen Druckern und Werten; dazu die Probe, was für eine Person wirklich gilt. Gilt sofort.

import { t, h, replace, api, button, card, chip, confirm, dialog, emptyState, errorNotice, form, icon, isAbort, keepFocus, kv, loading, notice, person, personPicker, roleName, seg, toast } from '../kit.js';
import { fold } from '../util.js';
import { moved } from '../webapps-input.js';
import { chosenList, pickPrinters, withConsent } from './webapps-common.js';

const keyOf = (m) => m.kind + ':' + m.id;
/** Rang: Person vor Gruppe vor Rolle; darunter zählt die Reihenfolge. */
const KINDS = ['user', 'group', 'role'];
const nameOf = (m) => (m.kind === 'role' ? roleName(m) : m.name) || t('webapps.members.gone');
const hrefOf = (m) => ({ user: '#/benutzer/', group: '#/benutzer/gruppen/', role: '#/benutzer/rollen/' })[m.kind] + seg(m.id);

/** Benutzer, Gruppen und Rollen in einem Feld suchen. */
async function anyonePicker(taken) {
  const roles = (await api.get('/webapps/roles')).items.map(r => ({ id: r.id, kind: 'role', name: roleName(r) }));
  return personPicker({
    exclude: (p) => p.kind === 'apiClient' || taken.has(keyOf(p)),
    search: async (q, signal) => {
      const r = await api.get('/principals', { query: { q, limit: 20 }, signal });
      return { ...r, items: [...r.items, ...roles.filter(x => fold(x.name).includes(fold(q))).map(x => ({ ...x, detail: t('webapps.member.role') }))] };
    },
  });
}

/** Eigene Drucker und Werte eines Berechtigten. Liefert die Abweichungen oder null. */
async function editMember(m, o) {
  let printers = m.printerIds.map(id => ({ id, name: o.printerName(id) }));
  const values = m.values.map(v => ({ ...v }));
  const printerBox = h('div', { class: 'stack' });
  const valueBox = h('div', { class: 'stack' });
  const drawPrinters = () => replace(printerBox, chosenList({ editable: true, empty: t('webapps.members.printersAll'), items: printers.map((p, i) => ({ ...p, icon: 'printer', extra: i === 0 && printers.length > 1 ? chip(t('webapps.printers.first')) : null })), onRemove: (id) => { printers = printers.filter(p => p.id !== id); drawPrinters(); } }),
    h('div', {}, button({ label: 'webapps.printers.add', icon: 'plus', size: 'small', onClick: async () => { const more = await pickPrinters(printers.map(p => p.id)); if (more?.length) { printers = [...printers, ...more.map(p => ({ id: p.id, name: p.name }))]; o.learn(more); drawPrinters(); } } })));
  function drawValues() {
    replace(valueBox, values.length ? h('div', { class: 'pairs' }, values.map((v, i) => {
      const name = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', 'aria-label': t('webapps.data.field'), onchange: () => { v.name = name.value; } }, h('option', { value: '' }, t('webapps.data.field')), o.fields.map(f => h('option', { value: f.name }, f.label)), v.name && !o.fields.some(f => f.name === v.name) ? h('option', { value: v.name }, v.name) : null));
      name.value = v.name;
      const value = /** @type {HTMLInputElement} */ (h('input', { class: 'input', type: 'text', value: v.value, maxlength: '2000', 'aria-label': t('webapps.members.value'), placeholder: t('webapps.members.value'), oninput: () => { v.value = value.value; } }));
      const locked = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', checked: v.locked, onchange: () => { v.locked = locked.checked; } }));
      return h('div', { class: 'pair pair-value' }, name, value, h('label', { class: 'check-label' }, locked, t('webapps.members.locked')), button({ icon: 'close', size: 'small', kind: 'ghost', title: 'ui.common.remove', onClick: () => { values.splice(i, 1); drawValues(); } }));
    })) : h('p', { class: 'muted chosen-empty' }, t('webapps.members.valuesNone')), h('div', {}, button({ label: 'webapps.members.addValue', icon: 'plus', size: 'small', onClick: () => { values.push({ name: '', value: '', locked: false }); drawValues(); /** @type {HTMLElement} */ (valueBox.querySelector('.pair:last-child select'))?.focus(); } })));
  }
  drawPrinters();
  drawValues();
  const before = JSON.stringify([m.printerIds, m.values]);
  return dialog({
    title: t('webapps.members.edit', { name: nameOf(m) }), icon: 'edit', size: 'wide', isDirty: () => JSON.stringify([printers.map(p => p.id), values]) !== before,
    body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('webapps.members.editText')), h('div', { class: 'form-heading' }, h('h3', {}, t('webapps.members.printers')), h('p', { class: 'muted small' }, t('webapps.members.printersHelp'))), printerBox,
      h('div', { class: 'form-heading' }, h('h3', {}, t('webapps.members.values')), h('p', { class: 'muted small' }, t('webapps.members.valuesHelp'))), valueBox),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
      if (values.some(v => !v.name)) throw t('webapps.members.valueIncomplete');
      return o.save({ ...m, printerIds: printers.map(p => p.id), values });
    } }],
  }).closed;
}

/**
 * Reiter „Wer darf“.
 * @param {{app: () => object, editable: boolean, fields: () => Array<{name: string, label: string}>, printerName: (id: string) => string, learn: (printers: object[]) => void,
 *   saved: (app: object) => void, signal: AbortSignal}} o saved: übernimmt den neuen Stand vom Server
 * @returns {HTMLElement & {draw: () => void}}
 */
export function membersPanel(o) {
  const main = h('div');
  const side = h('aside', { class: 'stack' });
  const root = /** @type {any} */ (h('div', { class: 'with-aside aside-half' }, main, side));
  const input = (members) => members.map(({ kind, id, printerIds, values }) => ({ kind, id, printerIds, values }));
  /** Speichert alle Berechtigten; false, wenn die Rückfrage verneint wurde. */
  async function put(members, notify = false) {
    const app = o.app();
    const next = await withConsent((confirmed) => api.put('/webapps/' + seg(app.id) + '/members', { members: input(members), confirmed, notify }, { version: app.version }));
    if (!next) return false;
    o.saved(next);
    return true;
  }
  const attempt = async (members) => { try { await put(members); } catch (e) { toast(e); } };

  async function add() {
    try {
      const list = o.app().memberList;
      const picker = await anyonePicker(new Set(list.map(keyOf)));
      const mail = form({ fields: [{ name: 'notify', type: 'bool', label: 'webapps.members.notify', help: 'webapps.members.notifyHelp', default: false }] });
      const count = await dialog({
        title: t('webapps.members.add'), icon: 'users', isDirty: () => picker.getValues().length > 0, body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('webapps.members.addText')), picker, mail),
        actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.add', kind: 'primary', submit: true, onClick: async () => {
          const people = picker.getValues();
          if (!people.length) return null;
          return await put([...o.app().memberList, ...people.map(p => ({ kind: p.kind, id: p.id, printerIds: [], values: [] }))], mail.raw().notify) ? people.length : false;
        } }],
      }).closed;
      if (count) toast(t('webapps.members.added', { count }), 'success');
    } catch (e) { toast(e); }
  }
  async function remove(m) {
    if (!await confirm({ title: t('webapps.members.remove'), text: t('webapps.members.removeText', { name: nameOf(m), app: o.app().name }), confirmLabel: 'ui.common.remove', danger: true })) return;
    attempt(o.app().memberList.filter(x => keyOf(x) !== keyOf(m)));
  }
  function move(m, by) {
    const list = o.app().memberList;
    const same = list.filter(x => x.kind === m.kind);
    const from = same.findIndex(x => x.id === m.id);
    const next = moved(same, from, from + by);
    attempt(KINDS.flatMap(k => (k === m.kind ? next : list.filter(x => x.kind === k))));
  }
  function row(m, i, same) {
    const name = nameOf(m);
    const act = (ic, key, by, off) => button({ icon: ic, size: 'small', kind: 'ghost', focus: keyOf(m) + by, disabled: off, attrs: { 'aria-label': t(key, { name }), title: t(key, { name }) }, onClick: () => move(m, by) });
    return h('li', { class: m.active ? '' : 'is-off' }, h('span', { class: 'mask-text' }, h('a', { href: hrefOf(m) }, person({ name, kind: m.kind }, m.kind === 'user' ? m.detail : null)),
      h('span', { class: 'mask-marks' }, m.active ? null : chip(t('webapps.members.inactive'), { tone: 'warning' }), m.printerIds.length ? chip(m.printerIds.length === 1 ? o.printerName(m.printerIds[0]) : t('webapps.members.printerCount', { count: m.printerIds.length }), { icon: 'printer' }) : null,
        m.values.map(v => chip(v.name + ': ' + (v.value || '–'), { icon: v.locked ? 'lock' : undefined })))),
    o.editable ? h('span', { class: 'mask-actions' }, same > 1 && m.kind !== 'user' ? [act('chevronUp', 'ui.list.moveUp', -1, i === 0), act('chevronDown', 'ui.list.moveDown', 1, i === same - 1)] : null,
      button({ label: 'ui.common.edit', size: 'small', focus: keyOf(m) + 'edit', attrs: { 'aria-label': t('webapps.members.edit', { name }) }, onClick: () => editMember(m, { ...o, fields: o.fields(), save: (next) => put(o.app().memberList.map(x => (keyOf(x) === keyOf(m) ? next : x))) }) }),
      button({ icon: 'trash', size: 'small', kind: 'ghost', focus: keyOf(m) + 'remove', attrs: { 'aria-label': t('ui.common.removeNamed', { name }), title: t('ui.common.removeNamed', { name }) }, onClick: () => remove(m) })) : null);
  }

  // ----- Was gilt für … -----
  const answer = h('div', { 'aria-live': 'polite' });
  let who = null;
  async function show() {
    if (!who) { replace(answer, h('p', { class: 'muted' }, t('webapps.effective.text'))); return; }
    if (!answer.childElementCount) replace(answer, loading());
    try {
      const e = await api.get('/webapps/' + seg(o.app().id) + '/effective/' + seg(who.id), { signal: o.signal });
      const via = (m) => (m.kind === 'user' ? t('webapps.effective.direct') : t('webapps.effective.through', { kind: t('webapps.member.' + m.kind), name: nameOf(m) }));
      replace(answer, e.allowed ? h('div', { class: 'stack' }, h('p', { class: 'row' }, icon('check', { size: 16 }), t('webapps.effective.allowed', { name: who.name })), kv([
        [t('webapps.effective.why'), e.through.map(via).join(', ')], [t('ui.nav.printers'), e.printers.length ? e.printers.map(p => p.name).join(', ') : t('webapps.effective.noPrinter')],
        ...e.values.map(v => [v.name, h('div', { class: 'stack-small' }, h('span', { class: 'row' }, h('strong', {}, v.value || '–'), v.locked ? icon('lock', { size: 13, title: t('webapps.members.locked') }) : null, h('span', { class: 'muted small' }, v.from ? t('webapps.effective.from', { name: v.from }) : t('webapps.effective.fromApp'))),
          v.overruled.length ? h('span', { class: 'small critical-text' }, t('webapps.effective.overruled', { names: v.overruled.join(', ') })) : null)]),
      ])) : notice('warning', t('webapps.effective.refused', { name: who.name })));
    } catch (e) { if (!isAbort(e)) replace(answer, errorNotice(e, show)); }
  }
  // Benutzer suchen darf nur, wer Anwendungen verwaltet
  if (o.editable) {
    const pick = personPicker({ kind: 'user', single: true, onChange: ([p]) => { who = p || null; replace(answer); show(); } });
    replace(side, card({ title: t('webapps.effective.title'), body: h('div', { class: 'stack' }, pick, answer) }));
    show();
  }

  root.draw = () => {
    const list = o.app().memberList;
    keepFocus(main, () => replace(main, card({ title: t('webapps.members.title'), actions: o.editable && list.length ? [{ label: 'webapps.members.add', icon: 'plus', focus: 'add', onClick: add }] : [], body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('webapps.members.intro')),
      list.length ? KINDS.map(k => list.filter(m => m.kind === k)).filter(x => x.length).map(same => [h('h3', { class: 'section-label' }, t('webapps.members.' + same[0].kind + 's')), h('ul', { class: 'mask-list' }, same.map((m, i) => row(m, i, same.length)))])
        : emptyState({ icon: 'users', title: t('webapps.members.none'), text: t('webapps.members.noneText'), actions: o.editable ? [{ label: 'webapps.members.add', icon: 'plus', kind: 'primary', onClick: add }] : [] })) })));
    if (who) show();
  };
  return root;
}
