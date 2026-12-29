// SPDX-License-Identifier: MIT
// Gemeinsames der Druckseiten: Zustände von Aufträgen und Druckern, Aktionen auf einen Auftrag, Druckerwahl, Nachdruckdialog.

import { t, h, api, seg, can, button, confirm, dialog, errorText, fmt, form, notice, registerJobAction, statusDot, toast } from '../kit.js';
import { byFit, parseLabels } from '../printing-input.js';
import { controlText, printerPath, printerStatus } from './printers-common.js';
import { throwRest } from './security-users.js';

// ---------- Zustände ----------

const JOB_DOT = { queued: 'unknown', held: 'off', waiting: 'warning', sending: 'busy', sent: 'good', printed: 'good', unclear: 'critical', failed: 'critical', canceled: 'off' };

/** Alle Zustände eines Auftrags in der Reihenfolge ihres Ablaufs. */
export const JOB_STATES = Object.keys(JOB_DOT);

/** Zustände, in denen noch etwas zu tun ist: Aufträge auf dem Weg zum Drucker und solche, bei denen jemand nachsehen muss. */
export const OPEN_STATES = ['queued', 'held', 'waiting', 'sending', 'unclear'];

/** Wer Warteschlangen sehen darf: Eines dieser Rechte genügt. */
export const QUEUE_RIGHTS = ['print.submit', 'history.viewOwn', 'history.viewAll', 'printers.manage'];

/** Herkunft eines Auftrags. */
export const SOURCES = ['web', 'webApp', 'api', 'automation', 'client', 'reprint', 'test'];

/** Zustand eines Auftrags; der Fehler steht im Titel. */
export const jobState = (job) => statusDot(JOB_DOT[job.state] || 'unknown', t('printing.state.' + job.state), { title: job.error ? errorText(job.error) : undefined });

/** Name einer Vorlage ohne Dateiendung. */
export const templateName = (name) => name.replace(/\.plakette$/i, '');

/** Name eines Auftrags: eigener, sonst der der Vorlage. */
export const jobName = (job) => job.name || (job.template?.name ? templateName(job.template.name) : t(job.reported ? 'printing.unnamed' : 'printing.rawJob'));

/** Warum es kein Vorschaubild gibt: die Meldungen zu den Werten, sonst der Fehler selbst. */
export function previewProblem(e) {
  const list = [...new Set(Object.values(e.fields || {}).flat().map(x => t(x.key, x.args)))];
  return h('span', { class: 'muted' }, list.length ? list.slice(0, 3).map(x => h('div', {}, x)) : errorText(e));
}

/** Seite eines Auftrags, solange an ihm noch etwas zu tun ist. */
export const jobHref = (id) => '#/auftraege/' + seg(id);
/** Seite eines Auftrags im Verlauf, mit den Werten jedes Etiketts. */
export const jobHistoryHref = (id) => '#/verlauf/auftraege/' + seg(id);
export const queueHref = (id) => '#/warteschlangen/' + seg(id);
export const printHref = (id) => '#/druck/' + seg(id);

/** Name eines Druckers als Verweis auf seine Seite. */
export const printerLink = (p) => h('a', { href: printerPath(p.id) }, p.name);

/** Zustand eines Druckers samt Warteschlange. p: Eintrag aus /print/queues oder /print/printers; dort stehen nur Drucker in Betrieb. */
export const printerState = (p) => (p.held ? statusDot('off', t('printers.held')) : printerStatus({ enabled: true, status: p.status || { health: 'unknown', reasons: [] } }));

/**
 * Drucker und Verbünde, auf denen der Benutzer drucken darf.
 * @param {AbortSignal} [signal]
 * @param {{widthMm: number, heightMm?: number|null}} [paper] Platz, den das Etikett braucht: Dann steht an jedem Drucker, ob es auf das
 *   eingelegte Material passt (fits), und die passenden kommen zuerst
 */
export async function loadTargets(signal, paper) {
  if (!can('print.submit')) return [];
  const { items } = await api.get('/print/printers', { query: paper ? { width: paper.widthMm, height: paper.heightMm ?? undefined } : undefined, signal, background: true });
  return paper ? byFit(items) : items;
}

/** Drucker für einen vorhandenen Auftrag, verglichen mit seinem Etikett, solange es die Vorlage noch gibt. */
async function targetsFor(job) {
  const form = job.template && can('print.submit') ? await api.get('/print/form', { query: { template: job.template.id, revision: job.revision || undefined }, background: true }).catch(() => null) : null;
  return loadTargets(undefined, form?.paper);
}

/** Drucker als Auswahl: Zustand und falsches Material stehen hinter dem Namen, wenn etwas vom Normalen abweicht. */
export function targetOptions(targets) {
  return targets.map((p) => {
    const health = p.status?.health;
    const notes = [p.held ? t('printers.held') : health && !['ready', 'unknown'].includes(health) ? t('printers.health.' + health) : p.connection === 'group' ? t('printing.pool') : '', p.fits === false ? t('printing.media.other') : ''].filter(Boolean);
    return { value: p.id, text: [p.name, notes.join(', ')].filter(Boolean).join(' – ') };
  });
}

/** Satz zur Umleitung eines Druckers; das Ziel nennt der Server nur, wenn der Benutzer es sehen darf. */
export const redirectedText = (p) => (p.redirectTo ? t('printing.redirectedTo', { printer: p.redirectTo.name }) : p.redirected ? t('printing.redirectedElsewhere') : null);

// ---------- Aktionen ----------

const ACTION_ICON = { hold: 'pause', release: 'play', retry: 'refresh', cancel: 'stop', confirmPrinted: 'check', confirmNotPrinted: 'close', move: 'arrowRight', reprint: 'print' };

async function control(item, action, done) {
  const { job } = item;
  if (action === 'cancel' && !await confirm({ title: t('printing.cancelTitle'), text: t('printing.cancelText', { name: jobName(job), count: job.labels }), confirmLabel: 'printing.action.cancel', danger: true })) return;
  if (action === 'confirmNotPrinted' && !await confirm({ title: t('printing.action.confirmNotPrinted'), text: t('printing.notPrintedText'), confirmLabel: 'printing.action.confirmNotPrinted' })) return;
  try {
    await api.post('/print/jobs/' + seg(job.id) + '/control', { action });
    toast(t('printing.done.' + action, { name: jobName(job) }), 'success');
  } catch (e) { toast(e); }
  done?.();
}

/**
 * Aktionen, die der Server für diesen Auftrag erlaubt, als Beschreibungen für Knöpfe und Zeilenmenüs.
 * @param {{job: object, actions: string[]}} item
 * @param {{done?: () => void, open?: (id: string) => void, only?: string[]}} [o] done: danach; open: zum neuen Auftrag eines Nachdrucks
 */
export function jobActions(item, o = {}) {
  const run = {
    move: () => moveDialog(item, o.done),
    reprint: () => reprintDialog(item.job.id, o),
  };
  return ['release', 'retry', 'hold', 'move', 'reprint', 'confirmPrinted', 'confirmNotPrinted', 'cancel']
    .filter(a => item.actions.includes(a) && (!o.only || o.only.includes(a)))
    .map(a => ({ id: a, label: 'printing.action.' + a, icon: ACTION_ICON[a], danger: a === 'cancel', onClick: run[a] || (() => control(item, a, o.done)) }));
}

/** Verschiebt einen wartenden Auftrag auf einen anderen Drucker. */
async function moveDialog(item, done) {
  const { job } = item;
  try {
    const targets = (await targetsFor(job)).filter(p => p.id !== job.printer.id && p.connection !== 'group');
    if (!targets.length) { toast(t('printing.noOtherPrinter'), 'warning'); return; }
    const f = form({ fields: [{ name: 'printer', type: 'select', label: 'printing.field.printer', help: 'printing.moveHelp', options: targetOptions(targets) }] });
    const moved = await dialog({
      title: t('printing.moveTitle', { name: jobName(job) }), icon: 'arrowRight', body: f,
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'printing.action.move', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        try { return await api.post('/print/jobs/' + seg(job.id) + '/move', v.values); } catch (e) { return throwRest(f, e); }
      } }],
    }).closed;
    if (moved) toast(t('printing.done.move', { name: jobName(moved), printer: moved.printer.name }), 'success');
  } catch (e) { toast(e); }
  done?.();
}

/**
 * Nachdruck: Drucker, unverändert oder neu erzeugt, alle oder einzelne Etiketten, Kopien, Grund.
 * @param {string} id früherer Auftrag
 * @param {{done?: () => void, open?: (id: string) => void}} [o]
 */
export async function reprintDialog(id, o = {}) {
  const expired = (name) => dialog({ title: name ? t('printing.reprintTitle', { name }) : t('printing.action.reprint'), icon: 'history', size: 'small', body: h('p', { class: 'dlg-text' }, t('printing.reprintExpired')), actions: [{ label: 'ui.common.close', value: null }] }).closed;
  try {
    // Der Verlauf reicht weiter zurück als die Aufträge selbst: Dann gibt es hier nichts mehr
    const detail = await api.get('/print/jobs/' + seg(id)).catch(e => { if (e.status === 404) return null; throw e; });
    if (!detail) return void await expired();
    const { job } = detail.item;
    const targets = await targetsFor(job).catch(() => []);
    const wanted = detail.requestedPrinter;
    const options = targetOptions(targets);
    if (!options.some(x => x.value === wanted.id)) options.unshift({ value: wanted.id, text: wanted.name });
    const canRegenerate = !!job.template && detail.hasValues;
    if (!detail.hasData && !canRegenerate) {
      await expired(jobName(job));
      return;
    }
    const many = detail.quantity > 1;
    // Kommen die Datensätze aus einer Datenbank, steht beim neuen Erzeugen erst danach fest, welche Etiketten es gibt
    const parts = (v) => !(v.mode === 'new' && detail.drivenByData);
    const part = (v) => many && v.which === 'some' && parts(v);
    const f = form({
      values: { printer: wanted.id, mode: detail.hasData ? 'same' : 'new', which: 'all', copies: job.copies, reason: null },
      fields: [
        { name: 'mode', type: 'radio', label: 'printing.reprint.mode', cards: true, options: [
          { value: 'same', label: 'printing.reprint.same', help: detail.hasData ? 'printing.reprint.sameHelp' : 'printing.dataExpired', disabled: !detail.hasData },
          { value: 'new', label: 'printing.reprint.new', help: !job.template ? 'printing.rawNotRegenerable' : detail.hasValues ? 'printing.reprint.newHelp' : 'printing.valuesExpired', disabled: !canRegenerate },
        ] },
        { name: 'printer', type: 'select', label: 'printing.field.printer', options },
        many && { name: 'which', type: 'radio', visibleIf: parts, label: 'printing.reprint.which', options: [{ value: 'all', text: t('printing.reprint.all', { count: detail.quantity }) }, { value: 'some', label: 'printing.reprint.some' }] },
        many && { name: 'labels', type: 'text', label: 'printing.reprint.labels', helpText: t('printing.reprint.labelsHelp', { max: detail.quantity }), example: '1-3, 5', visibleIf: part, width: 'half',
          validate: (v) => (parseLabels(v, detail.quantity) ? null : { key: 'printing.labelRange', args: { max: detail.quantity } }) },
        { name: 'copies', type: 'int', label: 'printing.field.copies', min: 1, max: 10_000, width: 'small' },
        { name: 'reason', type: 'text', label: 'printing.field.reason', maxLength: 500, optional: !detail.reasonRequired, help: 'printing.reprint.reasonHelp' },
      ],
    });
    const key = newKey();
    const made = await dialog({
      title: t('printing.reprintTitle', { name: jobName(job) }), icon: 'history', body: f,
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'printing.action.reprint', icon: 'print', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        const { mode, printer, which, labels, copies, reason } = v.values;
        const body = { printer, regenerate: mode === 'new', reason, copies: copies === job.copies ? null : copies, labels: part(v.values) ? parseLabels(labels, detail.quantity) : null };
        try { return await api.post('/print/jobs/' + seg(id) + '/reprint', body, { idempotencyKey: requestKey(key, body) }); } catch (e) { return throwRest(f, e); }
      } }],
    }).closed;
    if (made) toast(t('printing.done.reprint', { printer: made.printer.name, count: made.labels }), 'success', o.open ? { action: { label: 'printing.showJob', onClick: () => o.open(made.id) } } : {});
  } catch (e) { toast(e); }
  o.done?.();
}

registerJobAction({
  id: 'printing.reprint', order: 10, label: 'printing.action.reprint', icon: 'print', permission: 'history.reprint', visible: (job) => !job.reported && !job.archiveId && ['sent', 'printed', 'unclear', 'failed', 'canceled'].includes(job.state),
  run: (job, ctx) => reprintDialog(job.id, { open: (id) => ctx.navigate(jobHref(id)) }),
});

/** Zufälliger Schlüssel; crypto.randomUUID() gibt es nur über https und auf diesem Rechner. */
export const newKey = () => [...crypto.getRandomValues(new Uint8Array(12))].map(x => x.toString(16).padStart(2, '0')).join('');

/**
 * Wiederholschlüssel zu einem Druckwunsch: gleicher Inhalt, gleicher Schlüssel. So druckt ein zweiter Klick nach einem Netzfehler nicht doppelt,
 * eine geänderte Eingabe ist aber ein neuer Auftrag.
 * @param {string} key Schlüssel dieses Dialogs oder Formulars
 * @param {object} body
 */
export function requestKey(key, body) {
  const text = JSON.stringify(body);
  let hash = 0x811c9dc5;
  for (let i = 0; i < text.length; i++) hash = Math.imul(hash ^ text.charCodeAt(i), 0x01000193) >>> 0;
  return key + '-' + hash.toString(16);
}

/** Was einen wartenden Auftrag aufhält, als Hinweis; steht er nur in der Reihe, eine ruhige Zeile. */
function waitNotice(item, buttons) {
  const { wait } = item;
  const toQueue = h('a', { href: queueHref(item.job.printer.id) }, t('printing.wait.showQueue'));
  if (wait.reason === 'queue') return h('p', { class: 'muted' }, t('printing.wait.queue', { count: wait.before }), ' ', toQueue);
  const why = { disabled: () => t('printing.wait.disabled'), held: () => t('printing.wait.held'), blocked: () => t('printing.wait.blocked') }[wait.reason];
  if (!why) return null;
  const details = wait.reason === 'blocked' ? (wait.error ? errorText(wait.error) : null) : controlText(wait);
  return notice('warning', [h('p', {}, why(), ' ', toQueue), details ? h('p', { class: 'small' }, details) : null].filter(Boolean), buttons);
}

/** Hinweis zu einem Auftrag, der Aufmerksamkeit braucht, mit den passenden Knöpfen; sonst null. o.buttons false: nur die Frage bei „unklar“ hat Knöpfe. */
export function jobNotice(item, o) {
  const { job } = item;
  const list = (only) => jobActions(item, { ...o, only }).map(a => button({ label: a.label, icon: a.icon, size: 'small', focus: 'notice:' + a.id, onClick: a.onClick }));
  if (item.wait && (['disabled', 'held'].includes(item.wait.reason) || !job.error)) return waitNotice(item, o.buttons === false ? [] : list(['move']));
  if (job.state === 'unclear') return notice('error', [h('strong', {}, t('printing.unclearTitle')), h('p', {}, job.error ? errorText(job.error) : ''), h('p', {}, t('printing.unclearText'))], list(['confirmPrinted', 'confirmNotPrinted']));
  if (!job.error || ['sent', 'printed', 'canceled'].includes(job.state)) return null;
  const next = item.nextAttemptAt ? h('p', {}, t('printing.nextAttempt', { time: fmt.time(item.nextAttemptAt) })) : null;
  return notice(job.state === 'failed' ? 'error' : 'warning', [h('p', {}, errorText(job.error)), next], o.buttons === false ? [] : list(['retry', 'move', 'release']));
}
