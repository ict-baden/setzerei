// SPDX-License-Identifier: MIT
// Gemeinsames der Seiten „Automatisierung“: Zustände, Verweise, Aktionen, Schlüssel des HTTP-Eingangs.

import { t, h, api, seg, fmt, statusDot, chip, confirm, confirmDangerous, copyButton, dialog, errorText, form, notice, prompt, toast } from '../kit.js';
import { curlOf } from '../automation-model.js';
import { throwRest } from './security-users.js';

export const LIST = '/automatisierung';
export const RUNS = '/automatisierung-ausfuehrungen';
export const NEW = '/automatisierung-neu';
export const automationHref = (id) => '#' + LIST + '/' + seg(id);
export const runHref = (id) => '#' + RUNS + '/' + seg(id);

const AUTOMATION_DOT = { draft: 'unknown', stopped: 'off', running: 'good', problem: 'critical' };
const RUN_DOT = { queued: 'unknown', running: 'busy', printing: 'busy', done: 'good', empty: 'off', duplicate: 'off', failed: 'critical', unclear: 'critical', canceled: 'off' };
export const AUTOMATION_STATES = ['running', 'problem', 'stopped', 'draft'];
export const RUN_STATES = Object.keys(RUN_DOT);

/** Zustand einer Automatik; im Probebetrieb druckt sie nicht. */
export const automationState = (a) => (a.trial && ['running', 'problem'].includes(a.state)
  ? h('span', { class: 'row' }, statusDot(a.state === 'problem' ? 'critical' : 'warning', t(a.state === 'problem' ? 'automation.state.problem' : 'automation.state.trial'), { title: t('automation.trialHelp') }))
  : statusDot(AUTOMATION_DOT[a.state] || 'unknown', t('automation.state.' + a.state), { title: a.problem ? errorText(a.problem) : undefined }));

export const runState = (r) => statusDot(RUN_DOT[r.state] || 'unknown', t('automation.run.state.' + r.state), { title: r.error ? errorSummary(r.error) : undefined });
export const trialChip = (r) => (r.trial ? chip(t('automation.trial'), { tone: 'warning', title: t('automation.trialHelp') }) : null);
export const sourceName = (kind) => t('automation.source.' + kind);
/** Langer Pfad auf seine letzten Teile gekürzt; der volle steht im Titel. */
const shortPath = (path) => { const parts = path.split(/[\\/]/); return parts.length > 4 ? '…/' + parts.slice(-3).join('/') : path; };
export const sourceLine = (a) => [sourceName(a.source), a.sourceText && (a.source === 'folder' ? shortPath(a.sourceText) : a.sourceText)].filter(Boolean).join(' · ');

/** „Bitte die markierten Eingaben prüfen“ passt zu einem Formular, nicht zu einer Datei: Hier geht es um Werte und Vorlage. */
function headline(error) {
  const text = error.fields && error.error.code === 'SET-1003' ? t('automation.valuesInvalid') : errorText(error.error);
  return error.error.args?.record ? t('automation.record', { number: error.error.args.record }) + ': ' + text : text;
}

/** Meldungen zu einem Feld; viele nennen es selbst schon. */
export function fieldText(name, list) {
  const text = list.map(x => t(x.key, x.args)).join(' ');
  return text.toLowerCase().includes(name.toLowerCase()) ? text : `${name}: ${text}`;
}

/** Ein Fehler in einer Zeile: das erste betroffene Feld sagt mehr als die Überschrift. */
export function errorSummary(error) {
  const [name, list] = Object.entries(error.fields || {})[0] || [];
  return name ? fieldText(name, list) : errorText(error.error);
}

/** Meldungen eines Fehlers samt Einzelheiten: ein Satz, darunter je Feld einer. */
export function errorLines(error) {
  if (!error) return null;
  const fields = Object.entries(error.fields || {});
  return [h('p', {}, headline(error)), fields.length ? h('ul', { class: 'plain-list small' }, fields.slice(0, 10).map(([name, list]) => h('li', {}, fieldText(name, list)))) : null];
}

/** Dauer in Worten, solange sie kurz ist. */
export function duration(from, to) {
  if (!from || !to) return null;
  const ms = Math.max(100, new Date(to).getTime() - new Date(from).getTime());
  return ms < 60_000 ? t('automation.seconds', { count: fmt.number(ms < 10_000 ? Math.round(ms / 100) / 10 : Math.round(ms / 1000)) }) : t('automation.minutes', { count: Math.round(ms / 60_000) });
}

// ---------- Aktionen ----------

/** Starten, Anhalten, Quittieren. Liefert den neuen Stand oder null. */
export async function control(automation, action, body = {}) {
  try {
    const next = await api.post('/automations/' + seg(automation.id) + '/' + action, body);
    toast(t('automation.done.' + (action === 'start' && body.trial ? 'trial' : action), { name: automation.name }), 'success');
    return next;
  } catch (e) { toast(e); return null; }
}

/** Fragt, ob gedruckt oder nur geprobt werden soll. */
export function askMode(o) {
  return dialog({
    title: o.title, icon: 'play', size: 'small', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, o.text), notice('info', t('automation.trialExplain'))),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'automation.action.trial', value: 'trial' }, { label: 'automation.action.startNow', kind: 'primary', submit: true, value: 'start' }],
  }).closed;
}

export async function copyAutomation(automation, ctx) {
  const name = await prompt({ title: t('automation.copyTitle', { name: automation.name }), label: 'automation.field.name', value: t('automation.copyName', { name: automation.name }), maxLength: 100, confirmLabel: 'automation.action.copy' });
  if (!name) return;
  try {
    const made = await api.post('/automations/' + seg(automation.id) + '/copy', { name });
    toast(t('automation.done.copy', { name: made.name }), 'success');
    ctx.navigate(automationHref(made.id));
  } catch (e) { toast(e); }
}

/** Löscht nach Rückfrage; eine laufende muss vorher angehalten werden. */
export async function deleteAutomation(automation) {
  if (automation.state === 'running' || automation.state === 'problem') { toast(t('automation.stopFirst'), 'warning'); return false; }
  const waiting = automation.waiting ? ' ' + t(automation.source === 'folder' ? 'automation.deleteWaitingFiles' : 'automation.deleteWaiting', { count: automation.waiting }) : '';
  const ask = automation.activeNumber ? confirmDangerous({ title: t('automation.delete'), text: t('automation.deleteText') + waiting, typeToConfirm: automation.name, confirmLabel: 'ui.common.delete' })
    : confirm({ title: t('automation.delete'), text: t('automation.deleteDraft', { name: automation.name }) + waiting, confirmLabel: 'ui.common.delete', danger: true });
  if (!await ask) return false;
  const remove = (query) => api.del('/automations/' + seg(automation.id), { version: automation.version, query });
  try {
    try { await remove(); } catch (e) {
      // Dateien ließen sich nicht zurücklegen: Ob sie im Arbeitsordner bleiben dürfen, entscheidet der Mensch.
      if (e.code !== 'SET-6135' || !await confirm({ title: t('automation.delete'), text: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t(e.key, e.args)), h('p', { class: 'dlg-text' }, t('automation.deleteLeaveText'))), confirmLabel: 'automation.deleteLeave', danger: true })) throw e;
      await remove({ leaveFiles: true });
    }
    toast(t('automation.done.delete', { name: automation.name }), 'success');
    return true;
  } catch (e) { if (e.code !== 'SET-6135') toast(e); return false; }
}

// ---------- HTTP-Eingang ----------

export const inputUrl = (id) => location.origin + '/api/v1/inputs/' + seg(id);

/** Zeigt einen neuen Schlüssel; er ist nur dieses eine Mal zu sehen. */
export function showKey(automation, key) {
  const curl = curlOf(inputUrl(automation.id), key, automation.definition.format.kind);
  return dialog({
    title: t('automation.key.title', { name: automation.name }), icon: 'key', dismissable: false, isDirty: () => true,
    body: h('div', { class: 'stack' }, notice('warning', t('automation.key.once')), h('div', { class: 'secret-box' }, h('code', { class: 'mono', dataset: { secret: 'automation' } }, key), copyButton(key)),
      h('p', { class: 'small' }, t('automation.key.example')), h('div', { class: 'secret-box' }, h('code', { class: 'mono small' }, curl), copyButton(curl)), h('p', { class: 'muted small' }, t('automation.key.use'))),
    actions: [{ label: 'automation.key.saved', kind: 'primary', submit: true, value: true }],
  }).closed;
}

/** Erzeugt einen Schlüssel. Ein vorhandener gilt auf Wunsch noch eine Weile, damit Programme mit dem alten nicht sofort draußen stehen. */
export async function newKey(automation) {
  const url = '/automations/' + seg(automation.id) + '/key';
  let made;
  if (automation.keyStart) {
    const g = form({ fields: [{ name: 'graceHours', type: 'int', label: 'automation.key.grace', help: 'automation.key.graceHelp', min: 0, max: 720, default: 24, unit: t('common.unit.hours'), width: 'short' }] });
    made = await dialog({
      title: t('automation.key.renew'), icon: 'key', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('automation.key.renewText')), g),
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'automation.key.renew', kind: 'primary', submit: true, onClick: async () => {
        const v = g.getValues();
        if (!v.ok) return false;
        try { return await api.post(url, v.values); } catch (e) { return throwRest(g, e); }
      } }],
    }).closed;
  } else {
    try { made = await api.post(url); } catch (e) { toast(e); }
  }
  if (!made) return null;
  await showKey(made.automation, made.key);
  return made.automation;
}
