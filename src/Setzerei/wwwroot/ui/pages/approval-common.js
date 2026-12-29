// SPDX-License-Identifier: MIT
// Gemeinsames zur Freigabe: Namen, Fortschritt, vorgemerkte Wechsel und der Dialog, in dem jede Entscheidung fällt.

import { t, h, replace, api, seg, ago, button, chip, confirm, confirmationInput, dialog, errorNotice, fmt, form, icon, isAbort, notice, personPicker, person, showBulkResult, shownName, toast } from '../kit.js';
import { STEP_TONE, thumb } from '../library.js';
import { rollback } from './library-actions.js';
import { chunkByStep, passed } from '../workflow.js';
import { releaseWarning, revisionFiles } from './approval-files.js';

export const TASKS = '#/aufgaben';
export const WORKFLOWS = '#/freigabe/ablaeufe';
export const reviewHref = (fileId, released) => TASKS + '/' + seg(fileId) + (released ? '?released=1' : '');
export const workflowHref = (id) => WORKFLOWS + '/' + seg(id);
export const STATUS_ICON = { inWork: 'edit', locked: 'clock', published: 'check' };

/** Schritt als Chip in der Farbe seiner Bedeutung. */
export const stepChip = (step) => chip(shownName(step), { tone: STEP_TONE[step.status], icon: STATUS_ICON[step.status] });

/** Beschreibung eines Ablaufs; mitgelieferte in der Sprache der Person. */
export function workflowAbout(w) {
  return w.description || (w.nameKey ? shownName({ name: '', nameKey: w.nameKey + '.description' }) : '');
}

/** Ein Schritt zurück in die Arbeit: Der Kommentar sagt dann, was zu tun ist. */
const isReturn = (option) => option.step.status === 'inWork';

/** Fortschritt im Ablauf als Kette von Schritten, in schmalen Spalten untereinander. a: RevisionApproval */
export function progressLine(a, vertical = false) {
  const steps = passed(a.steps, a.step.id);
  return h('ol', { class: ['flow-line', vertical && 'is-vertical'], 'aria-label': t('approval.progress') }, steps.map(s => h('li', { class: ['flow-step', 'is-' + s.place, s.place === 'now' && 'tone-' + s.status], 'aria-current': s.place === 'now' ? 'step' : undefined },
    h('span', { class: 'flow-dot', 'aria-hidden': 'true' }, s.place === 'done' ? icon('check', { size: 12 }) : null), h('span', { class: 'flow-name' }, shownName(s)))));
}

/** Vorgemerkte Wechsel einer Fassung, jeder mit „Streichen“. */
export function scheduleList(list) {
  if (!list?.length) return null;
  return h('ul', { class: 'plain-list flow-planned' }, list.map((s) => {
    const drop = s.canCancel ? button({ label: 'approval.schedule.cancel', size: 'small', kind: 'quiet', focus: 'cancel:' + s.id, onClick: async () => {
      if (!await confirm({ title: t('approval.schedule.cancel'), text: t(list.some(x => x.dueAt > s.dueAt) ? 'approval.schedule.cancelAll' : 'approval.schedule.cancelText', { action: shownName(s), at: fmt.dateTimeShort(s.dueAt) }), confirmLabel: 'approval.schedule.cancel' })) return;
      try { await api.del('/approval/schedules/' + seg(s.id)); toast(t('approval.schedule.canceled'), 'success'); } catch (e) { toast(e); }
    } }) : null;
    return h('li', { class: 'row' }, icon('clock', { size: 15 }), h('span', {}, t('approval.schedule.line', { action: shownName(s), at: fmt.dateTimeShort(s.dueAt) }), s.createdBy ? h('span', { class: 'muted' }, ' · ', s.createdBy.name) : null), drop);
  }));
}

/** Wer die Fassung zuletzt weitergegeben hat, wann und mit welchem Kommentar. */
export function lastChange(a) {
  return [a.changedBy ? h('p', { class: 'row' }, person(a.changedBy), h('span', { class: 'muted' }, ago(a.since))) : null, a.comment ? h('blockquote', { class: 'quote' }, a.comment) : null];
}

/** Mail-Empfänger der API ↔ Auswahl im Personenfeld. */
export const toRecipients = (people) => people.map(p => (p.kind === 'address' ? { address: p.name } : p.kind === 'group' ? { groupId: p.id } : p.kind === 'role' ? { roleId: p.id } : { userId: p.id }));
export const freeAddress = (text) => (/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(text) ? { kind: 'address', id: text.toLowerCase(), name: text } : null);

/** Vormittag des nächsten Werktags: der übliche Zeitpunkt, damit niemand bei null anfängt. */
function nextMorning(days = 1) {
  const d = new Date();
  d.setDate(d.getDate() + days);
  while (d.getDay() === 0 || d.getDay() === 6) d.setDate(d.getDate() + 1);
  d.setHours(8, 0, 0, 0);
  return d.toISOString();
}

const signText = (option, n) => t(option.meaning ? 'approval.sign.own' : 'approval.sign.text', { count: n, step: shownName(option.step) });

/** Die Dateien, um die es geht: bei einer nur der Name, sonst eine kurze Liste mit Bildern vorher und nachher. */
function itemList(items) {
  if (items.length === 1) return h('p', { class: 'dlg-text' }, h('strong', {}, items[0].name), ' · ', t('library.revision', { number: items[0].revision }));
  return h('ul', { class: ['decide-files', items.length > 6 && 'is-long'] }, items.map((x) => {
    const file = { id: x.fileId, kind: x.kind, name: x.name, contentSha256: x.contentSha256 };
    return h('li', {}, h('span', { class: 'decide-pair' }, x.releasedRevision ? [thumb({ ...file, contentSha256: x.releasedRevision }, 160, { revision: x.releasedRevision }), icon('arrowRight', { size: 14 })] : null, thumb(file, 160, { revision: x.revision })),
      h('span', { class: 'decide-text' }, h('a', { href: reviewHref(x.fileId), target: '_blank', rel: 'noopener', title: t('approval.compare') }, x.name), h('span', { class: 'muted small' }, x.releasedRevision ? t('approval.replaces', { number: x.revision, released: x.releasedRevision }) : t('approval.first', { number: x.revision }))));
  }));
}

const LEFT = { 'approval.otherPerson': 'approval.left.otherPerson', 'approval.roleMissing': 'approval.left.roleMissing' };
const namesOf = (items) => items.map(x => x.name).join(', ');

/** Markierte Dateien, für die der gewählte Wechsel nicht offensteht, nach Gründen. left: [{ item, refusal }] */
function leftOut(left) {
  if (!left?.length) return null;
  const keyOf = (x) => LEFT[x.refusal?.key] || 'approval.left.other';
  return notice('info', [...new Set(left.map(keyOf))].map((key) => { const list = left.filter(x => keyOf(x) === key); return h('p', {}, t(key, { count: list.length, names: namesOf(list.map(x => x.item)) })); }));
}

/** Was die Freigabe dieser Vorlagen nicht umfasst; wenige Anfragen zugleich. Merkt sich je Vorlage, welche Bilder und Daten zu sehen waren. */
async function warnings(items) {
  const found = [];
  for (let i = 0; i < items.length; i += 6) found.push(...await Promise.all(items.slice(i, i + 6).map(async (x) => { const r = await revisionFiles(x.revisionId); x.filesStamp ??= r.stamp; return { name: x.name, files: r }; })));
  return releaseWarning(found);
}

/**
 * Eine Entscheidung zu Fassungen, die im selben Schritt stehen.
 * @param {{items: object[], options: object[], to?: string, part?: string, omitted?: object[]}} o items: { fileId, revisionId, revision, name, kind,
 *   contentSha256, step, workflow, releasedRevision, filesStamp? (gezeigte Bilder und Daten) }; options: mögliche Wechsel (TransitionOption), mit items und left, wenn sie nicht für alle
 *   gelten; to: schon gewählter; part: „1 von 2“, wenn weitere folgen; omitted: markierte Dateien, für die gar nichts offensteht
 * @returns {Promise<{done: string[]}|null>} Kennungen der Fassungen, bei denen es geklappt hat; null bei Abbruch
 */
export async function decide(o) {
  const files = h('div', { class: 'stack' });
  const host = h('div', { class: 'stack' });
  let ways = o.options;
  let option = ways.find(x => x.to === o.to) || (ways.length === 1 ? ways[0] : null);
  /** Fassung des Ablaufs, die hier zu sehen ist: Unterschrieben wird nur, was der Dialog zeigt. */
  let version = o.items[0].workflow.version;
  const chosen = () => option?.items || o.items;
  let f = null;
  let sign = null;
  let box = null;
  /** Abfrage der Bilder und Daten; vor ihr geht keine Freigabe hinaus. */
  let checked = null;
  let asking = false;
  const says = h('div', { class: 'stack' });
  let people = null;
  let kept = {};
  let run = 0;
  const choice = ways.length > 1 && !o.to ? h('div', { class: 'way-cards', role: 'radiogroup', 'aria-label': t('approval.decision') }) : null;

  function drawChoice() {
    if (!choice) return;
    replace(choice, ways.map(x => h('button', { type: 'button', role: 'radio', class: ['way-card', x === option && 'is-on'], 'aria-checked': String(x === option), 'data-to': x.to, onclick: () => { option = x; drawChoice(); /** @type {HTMLElement} */ (choice.querySelector('[data-to="' + x.to + '"]')).focus(); draw(); } },
      icon(isReturn(x) ? 'undo' : x.step.status === 'published' ? 'check' : 'arrowRight', { size: 20 }), h('span', {}, h('strong', {}, shownName(x)), h('span', { class: 'muted small' }, t('approval.goesTo', { step: shownName(x.step) })), x.left?.length ? h('span', { class: 'way-part small' }, t('approval.forSome', { number: x.items.length, count: o.items.length })) : null))));
  }

  /** Felder zum gewählten Wechsel; was schon eingegeben ist, bleibt. */
  async function draw() {
    const mine = ++run;
    if (f) kept = { ...kept, ...f.raw() };
    sign?.dispose();
    sign = null;
    box = null;
    checked = null;
    asking = false;
    people = null;
    const send = dlg.buttons.send;
    send.querySelector('.btn-label').textContent = option ? shownName(option) : t('approval.decide');
    send.disabled = !option;
    send.dataset.disabled = option ? '0' : '1';
    replace(files, itemList(chosen()), leftOut(option?.left));
    if (!option) { replace(host); return; }
    const follow = option.follow[0];
    const later = (v) => v.when === 'later';
    f = form({
      values: { when: 'now', dueAt: nextMorning(), followAt: nextMorning(30), ...kept },
      fields: [
        { name: 'comment', type: 'textarea', label: isReturn(option) && option.commentRequired ? 'approval.field.reason' : 'approval.field.comment', rows: 3, maxLength: 2000, optional: !option.commentRequired, help: isReturn(option) ? 'approval.field.reasonHelp' : undefined },
        option.timed ? { name: 'when', type: 'radio', label: 'approval.field.when', options: [{ value: 'now', label: 'approval.when.now' }, { value: 'later', label: 'approval.when.later' }] } : null,
        option.timed ? { name: 'dueAt', type: 'datetime', label: 'approval.field.dueAt', helpText: t('approval.field.zone', { zone: Intl.DateTimeFormat().resolvedOptions().timeZone }), visibleIf: later, validate: (v) => (v && new Date(v) <= new Date() ? 'approval.check.past' : null) } : null,
        follow ? { name: 'follow', type: 'bool', text: t('approval.field.follow', { action: shownName(follow) }), help: 'approval.field.followHelp' } : null,
        follow ? { name: 'followAt', type: 'datetime', label: 'approval.field.followAt', visibleIf: (v) => v.follow, validate: (v, all) => (v && new Date(v) <= new Date(later(all) ? all.dueAt : Date.now()) ? 'approval.check.order' : null) } : null,
      ],
      onChange: (name) => { if (name === 'follow') drawSign(mine); },
    });
    if (option.recipientsOpen) people = personPicker({ values: [], free: freeAddress, paste: false, labelledBy: 'decide-people', search: (q, signal) => api.get('/approval/recipients', { query: { q }, signal }) });
    replace(host, f, people ? h('div', { class: 'field' }, h('span', { class: 'field-label', id: 'decide-people' }, t('approval.field.recipients')), people, h('div', { class: 'field-help' }, t('approval.field.recipientsHelp'))) : null);
    drawSign(mine);
    const templates = option.step.status === 'published' && o.items[0].step.status !== 'published' ? chosen().filter(x => x.kind === 'template') : [];
    if (!templates.length) return;
    try {
      checked = warnings(templates);
      const hint = await checked;
      if (hint && mine === run) (box?.isConnected ? box : host).before(hint);
    } catch (e) { if (!isAbort(e) && mine === run) host.append(errorNotice(e, draw)); }
  }

  /** Was mit dem gewählten Wechsel unterschrieben wird: er selbst und, wenn angekreuzt, was gleich danach geplant ist. */
  const signed = () => [option, ...(f?.raw().follow ? option.follow.slice(0, 1) : [])].filter(x => x?.signature);

  /** Unterschrift mit allen Sätzen, für die sie gilt. */
  async function drawSign(mine) {
    const list = signed();
    if (box) box.hidden = !list.length;
    if (!list.length) return;
    if (!box) { box = h('section', { class: 'sign-box', 'aria-label': t('approval.sign.title') }, h('h3', { class: 'section-label' }, t('approval.sign.title')), says); host.append(box); }
    replace(says, list.map(x => [x.meaning ? h('blockquote', { class: 'quote' }, x.meaning) : null, h('p', { class: 'muted small' }, signText(x, chosen().length))]));
    if (sign || asking) return;
    asking = true;
    try {
      const input = await confirmationInput();
      if (mine !== run) { input.dispose(); return; }
      sign = input;
      box.append(input.el);
    } catch (e) { if (!isAbort(e) && mine === run) box.append(errorNotice(e, draw)); } finally { if (mine === run) asking = false; }
  }

  /** Der Ablauf wurde geändert, während der Dialog offen war: zeigen, was jetzt gilt. */
  async function reread() {
    const x = chosen()[0];
    const now = await api.get('/approval/files/' + seg(x.fileId));
    const a = [now.draft, now.released].find(r => r?.revisionId === x.revisionId);
    version = a?.workflow.version ?? version;
    const open = new Map((a?.transitions || []).filter(w => !w.refusal).map(w => [w.to, w]));
    ways = ways.filter(w => open.has(w.to)).map(w => ({ ...w, ...open.get(w.to) }));
    option = ways.find(w => w.to === option.to) || null;
    drawChoice();
    draw();
  }

  async function send(ctrl) {
    const v = f.getValues();
    if (!v.ok) return false;
    const items = chosen();
    const needed = signed().length > 0;
    if (needed && !sign) return false;
    const proof = needed ? sign.proof() : {};
    if (!proof) return false;
    try { await checked; } catch { return false; } // der Fehler steht schon im Dialog
    const typed = people?.getValues() || [];
    let r;
    try {
      r = await api.post('/approval/changes', {
        items: items.map(x => ({ fileId: x.fileId, revisionId: x.revisionId, stepId: x.step.id, filesStamp: x.filesStamp })), to: option.to, workflowVersion: version, comment: v.values.comment || null, dueAt: v.values.when === 'later' ? v.values.dueAt : null,
        follow: v.values.follow ? [{ to: option.follow[0].to, dueAt: v.values.followAt }] : [], recipients: typed.length ? toRecipients(typed) : null, password: proof.password,
      });
    } catch (e) {
      sign?.failed();
      if (e.code === 'SET-2527') { await reread(); throw e; }
      if (e.fields?.['follow.0.dueAt']) e.fields.followAt = e.fields['follow.0.dueAt'];
      if (e.key === 'common.invalid' && !f.setErrors(e).length) return false;
      throw e;
    }
    const done = r.results.filter(x => x.ok).map(x => x.id);
    for (const x of r.results) if (x.error?.code === 'SET-2528') items.find(i => i.revisionId === x.id).filesStamp = undefined; // der nächste Versuch gilt dem, was dann zu sehen ist
    if (items.length === 1 && !done.length) { sign?.failed(); if (r.results[0].error.code === 'SET-2528') draw(); ctrl.setError(r.results[0].error); return false; }
    if (done.length < items.length) showBulkResult(r, (id) => items.find(x => x.revisionId === id)?.name || id, 'approval.done.many');
    else toast(items.length > 1 ? t('approval.done.many', { count: done.length }) : v.values.when === 'later' ? t('approval.done.planned', { action: shownName(option), at: fmt.dateTimeShort(v.values.dueAt) }) : t('approval.done.one', { name: items[0].name, step: shownName(option.step) }), 'success');
    return { done };
  }

  const dlg = dialog({
    title: (choice ? t('approval.decideTitle', { count: o.items.length }) : shownName(option)) + (o.part ? ' · ' + o.part : ''), icon: choice ? 'check' : stepIcon(option, o.items.every(x => x.step?.status === 'published')), size: o.items.length > 1 ? 'wide' : 'normal', className: 'dlg-decide',
    body: h('div', { class: 'stack' }, o.omitted?.length ? notice('info', t('approval.omitted', { count: o.omitted.length, names: namesOf(o.omitted) })) : null, choice ? [choice, files] : files, host),
    actions: [{ label: 'ui.common.cancel', value: null }, { id: 'send', label: 'approval.decide', kind: 'primary', submit: true, onClick: send }],
    initialFocus: choice ? '.way-card' : undefined, onClose: () => { run++; sign?.dispose(); },
  });
  drawChoice();
  draw();
  if (!choice) (f?.input('comment'))?.focus();
  return await dlg.closed || null;
}

/**
 * Sammelentscheidung: Fassungen in verschiedenen Schritten kommen nacheinander dran, weil es dort um Verschiedenes geht.
 * @param {object[]} tasks Zeilen der Aufgabenliste
 */
export async function decideAll(tasks) {
  const { groups, omitted } = chunkByStep(tasks);
  if (!groups.length) { toast(t('approval.nothingAllowed'), 'warning'); return; }
  for (const [i, group] of groups.entries()) {
    if (!await decide({ ...group, part: groups.length > 1 ? t('approval.part', { number: i + 1, count: groups.length }) : undefined, omitted: i ? undefined : omitted })) return;
  }
}

/** Symbol eines Wechsels; leaving: weg von der freigegebenen Fassung. */
const stepIcon = (x, leaving) => (isReturn(x) ? 'undo' : x.step.status === 'published' ? 'check' : x.step.status === 'locked' && leaving ? 'block' : 'arrowRight');

/** Knöpfe für die Wechsel, die der Person offenstehen; der wichtigste zuerst. */
export function transitionButtons(a, item, o = {}) {
  const open = a.transitions.filter(x => !x.refusal);
  const rank = (x) => (isReturn(x) ? 2 : x.step.status === 'published' ? 0 : 1);
  const leaving = a.step.status === 'published'; // Zurücknehmen ist nie der Vorschlag
  return [...open].sort((x, y) => rank(x) - rank(y)).map((x, i) => button({
    text: shownName(x), kind: i === 0 && !leaving && !isReturn(x) ? 'primary' : undefined, size: o.size, icon: stepIcon(x, leaving), focus: 'go:' + x.to,
    onClick: async () => { const r = await decide({ items: [item], options: [x], to: x.to }); if (r) o.onDone?.(r); },
  }));
}

/** Bringt eine freigegebene Vorlage mit den jetzigen Bildern und Daten noch einmal zur Freigabe; null, wenn das hier nicht geht. */
export function againButton(approval, file, a) {
  if (!approval.required || approval.draft || a.step.status !== 'published' || file.actions?.rollback) return null;
  return button({ label: 'approval.files.again', icon: 'edit', size: 'small', focus: 'files-again', onClick: () => rollback(file, a.revision, { title: t('approval.files.againTitle'), text: t('approval.files.againText', { name: file.name }), confirm: 'approval.files.again', icon: 'edit' }) });
}

/** Warum gerade nichts zu tun ist: Rolle fehlt oder die Vier-Augen-Regel greift. */
export function refusalNote(a) {
  if (a.step.status === 'published' || a.transitions.some(x => !x.refusal)) return null;
  const other = a.transitions.find(x => x.refusal?.key === 'approval.otherPerson');
  return other ? notice('info', t('approval.otherPersonHelp')) : null;
}

/** Wer als Nächstes dran ist; nichts, wenn man es selbst ist. */
export function waitingFor(a) {
  if (a.step.status !== 'locked' || a.schedules.length || a.transitions.some(x => !x.refusal && x.step.status !== 'inWork')) return null;
  const names = a.next.map(x => x.name);
  return names.length ? t('approval.waitsFor', { names: names.slice(0, 3).join(', '), more: Math.max(0, names.length - 3) }) : null;
}
