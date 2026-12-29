// SPDX-License-Identifier: MIT
// Bedienseite der Web-Anwendungen: Anwendung und Vorlage wählen, Maske ausfüllen, Datensätze wählen, drucken. Ohne Rahmen, mit großen Feldern, für
// Finger, Tastatur und Barcodescanner. Was erlaubt ist, entscheidet bei jeder Anfrage der Server; die Seite zeigt nur an.

import { t, h, replace, ago, api, seg, button, chip, debounce, dialog, emptyState, errorNotice, errorText, fmt, form, icon, isAbort, isLimited, isShared, keepFocus, loading, notice, preview, registerTile, sameValue, setBusy, statusDot, store, toast, uniqueId } from '../kit.js';
import { idleTime, signOut } from '../session.js';
import { fold } from '../util.js';
import { counterStarts, formatDay, readDay, withLabels } from '../printing-input.js';
import { inputLog, isRepeated, isScan, presets, queueScan, templateFor, withoutCode } from '../webapps-input.js';
import { inputOf, labelPager } from './printing-print.js';
import { OPEN_STATES, jobState, newKey, previewProblem, printerState, requestKey } from './printing-common.js';

export const runHref = (app, template) => '#/drucken/' + seg(app) + (template ? '/' + seg(template) : '');
const RUN = '/webapps/run';

/** Ergebnis des letzten Auftrags: Es bleibt sichtbar, wenn die Seite danach zur Auswahl zurückgeht. */
let lastResult = null;

const fine = () => matchMedia('(pointer: fine)').matches;

/** In diesem Browser wurde schon einmal gescannt: Dann ist auch an einem PC zu sehen, wohin der nächste Scan geht. */
let scannerSeen = false;

// ---------- Druck, der ein Neuladen überlebt ----------

const RUNNING = 'setzerei.run';
/** Danach fragt niemand mehr, ob ein Druck angekommen ist. */
const RUNNING_AGE = 10 * 60_000;
const DONE_AGE = 2 * 60_000;

/** Merkt sich den Druck vor dem Abschicken: Lädt jemand die Seite neu, bevor die Antwort da ist, weiß sie danach, wonach sie fragen muss. */
function keepRunning(value) {
  try { if (value) sessionStorage.setItem(RUNNING, JSON.stringify({ ...value, user: store.me.id, at: Date.now() })); else sessionStorage.removeItem(RUNNING); } catch { /* Speicher gesperrt: dann bleibt die Liste der Aufträge */ }
}

/** @returns {{app: string, template: string, base: string, key: string, done: boolean, at: number}|null} */
function runningOf(app) {
  try {
    const value = JSON.parse(sessionStorage.getItem(RUNNING) || 'null');
    return value && value.user === store.me.id && value.app === app && Date.now() - value.at < (value.done ? DONE_AGE : RUNNING_AGE) ? value : null;
  } catch { return null; }
}

// ohne Browser (Tests) gibt es kein Fenster
globalThis.window?.addEventListener('setzerei:leave', () => keepRunning(null));

/** Auftrag zu einem Druck, dessen Antwort verloren ging; null, wenn er nie ankam. Er kann noch unterwegs sein, deshalb mehrmals. */
async function findRunning(ctx, value) {
  for (let i = 0; ; i++) {
    const [job] = (await api.get(RUN + '/' + seg(value.app) + '/jobs', { query: { key: value.key }, signal: ctx.signal, background: true })).items;
    if (job || value.done || i === 3) return job || null;
    await new Promise(r => setTimeout(r, 700));
  }
}

// ---------- Rahmen der Bedienseite ----------

/** Kopf mit Zurück, Name, Person und Abmelden. */
function frame(ctx, o) {
  const { me } = store;
  const body = h('div', { class: 'run-body' }, o.body || null);
  const el = h('div', { class: 'run' },
    h('header', { class: 'run-head' },
      o.back ? button({ icon: 'arrowLeft', title: o.backLabel || 'ui.common.back', size: 'large', kind: 'quiet', className: 'run-back', onClick: () => ctx.navigate(o.back) }) : null,
      h('div', { class: 'run-title' }, h('h1', {}, o.title), o.sub ? h('p', { class: 'muted' }, o.sub) : null),
      h('span', { class: 'run-user' }, icon('user', { size: 16 }), h('span', {}, me.displayName)),
      isLimited() ? null : idleTime(),
      isLimited() || isShared() ? button({ label: 'ui.user.signOut', icon: 'logout', size: 'large', onClick: () => signOut() }) : null,
      isLimited() ? null : button({ label: 'webapps.run.leave', title: 'webapps.run.leave', icon: 'close', size: 'large', kind: 'quiet', className: 'run-leave', onClick: () => ctx.navigate('#/uebersicht') })),
    body);
  return { el, body };
}

/** Bedienseiten haben keinen Rahmen: Auch ein Fehler braucht einen Weg zurück. */
function failed(ctx, el, e, back) {
  if (isAbort(e)) return;
  if (!e?.code) console.error(e);
  const f = frame(ctx, { title: t('webapps.run.title'), back });
  const gone = e?.status === 404 || e?.key === 'webapps.notPublished';
  replace(f.body, gone ? emptyState({ icon: 'lock', title: t('webapps.run.gone'), text: t('webapps.run.goneText'), actions: [{ label: 'webapps.run.toApps', kind: 'primary', size: 'large', onClick: () => ctx.navigate('#/drucken') }] })
    : errorNotice(e, () => location.reload()));
  replace(el, f.el);
}

// ---------- Auswahl ----------

const appTile = (a) => h('a', { class: 'run-tile', href: runHref(a.id), 'data-focus': 'app:' + a.id }, icon('print', { size: 26 }), h('span', { class: 'run-tile-text' }, h('strong', {}, a.name), a.description ? h('span', { class: 'muted' }, a.description) : null));

function drawApps(ctx, el, apps) {
  const f = frame(ctx, { title: t('webapps.run.title'), sub: t('webapps.run.choose') });
  let shown = apps;
  const draw = () => keepFocus(f.body, () => replace(f.body, shown.length ? h('div', { class: 'run-tiles' }, shown.map(appTile)) : emptyState({ icon: 'print', title: t('webapps.run.none'), text: t('webapps.run.noneText') })));
  /** Neue und zurückgezogene Anwendungen erscheinen ohne Neuladen; Bediener bekommen darüber keine Ereignisse. */
  async function refresh() {
    if (document.hidden) return;
    try {
      const fresh = (await api.get(RUN, { signal: ctx.signal, background: true })).apps;
      if (!sameValue(fresh, shown)) { shown = fresh; draw(); }
    } catch (e) { if (!isAbort(e)) console.warn(e); }
  }
  const poll = setInterval(refresh, 10_000);
  document.addEventListener('visibilitychange', refresh);
  ctx.onDispose(() => { clearInterval(poll); document.removeEventListener('visibilitychange', refresh); });
  draw();
  replace(el, f.el);
}

const templateTile = (app, x) => h('a', { class: 'run-tile run-template', href: runHref(app.id, x.id) },
  h('span', { class: 'run-picture', 'aria-hidden': 'true' }, app.options.preview ? h('img', { src: api_(app.id) + '/image?template=' + seg(x.id) + '&maxSize=320&revision=' + seg(x.revision), alt: '', loading: 'lazy', onerror: (e) => e.target.replaceWith(icon('template', { size: 30 })) }) : icon('template', { size: 30 })),
  h('span', { class: 'run-tile-text' }, h('strong', {}, x.name), x.folder ? h('span', { class: 'muted small' }, x.folder) : null, x.draft ? chip(t('webapps.run.draft'), { tone: 'warning' }) : null));
const api_ = (app) => '/api/v1' + RUN + '/' + seg(app);

/** Warum eine erwartete Vorlage fehlt: stillgelegt, nicht freigegeben oder zurückgenommen. */
const blockedNotes = (app) => app.blocked.map(x => notice('warning', errorText(x.reason)));

function drawTemplates(ctx, el, app, several) {
  const f = frame(ctx, { title: app.name, sub: app.description || t('webapps.run.chooseTemplate'), back: several ? '#/drucken' : null, backLabel: 'webapps.run.toApps' });
  const result = h('div', { class: 'run-outcome' });
  const lists = h('div', { class: 'stack' });
  const input = /** @type {HTMLInputElement} */ (h('input', { type: 'search', class: 'input run-search', placeholder: t('webapps.run.search'), 'aria-label': t('webapps.run.search'), autocomplete: 'off' }));
  let shown = app.templates;
  function draw(q) {
    const recent = q ? [] : shown.filter(x => x.recent);
    replace(lists, recent.length && shown.length > recent.length ? [h('h2', { class: 'run-label' }, t('webapps.run.recent')), h('div', { class: 'run-tiles' }, recent.map(x => templateTile(app, x))), h('h2', { class: 'run-label' }, t('webapps.run.all'))] : null,
      shown.length ? h('div', { class: 'run-tiles' }, shown.map(x => templateTile(app, x))) : emptyState({ icon: 'search', title: t(q ? 'webapps.run.noMatch' : 'webapps.run.noTemplates'), text: q || app.blocked.length ? undefined : t('webapps.run.noTemplatesText') }),
      app.more && !q ? h('p', { class: 'muted' }, t('webapps.run.more')) : null);
  }
  async function find(q) {
    if (app.more && q) {
      try { shown = (await api.get(RUN + '/' + seg(app.id), { query: { q }, signal: ctx.signal })).templates; } catch (e) { if (!isAbort(e)) toast(e); return; }
      if (input.value.trim() !== q) return;
    } else shown = app.templates.filter(x => fold(q).split(/\s+/).every(w => fold(x.folder + ' ' + x.name).includes(w)));
    draw(q);
  }
  const later = debounce(() => find(input.value.trim()), app.more ? 250 : 60);
  ctx.onDispose(() => later.cancel());
  input.addEventListener('input', later);
  input.addEventListener('keydown', async (e) => {
    if (e.key !== 'Enter' || !input.value.trim()) return;
    e.preventDefault();
    later.cancel();
    const q = input.value.trim();
    await find(q);
    const hit = templateFor(shown, q) || (shown.length === 1 ? shown[0] : null);
    if (hit) ctx.navigate(runHref(app.id, hit.id)); else input.select();
  });
  draw('');
  const jobs = jobsCard(ctx, app, result);
  if (lastResult?.app === app.id) result.append(resultCard(ctx, app, lastResult.job, () => jobs.load()).el);
  replace(f.body, result, blockedNotes(app), app.templates.length > 6 || app.more ? h('div', { class: 'run-find' }, icon('search', { size: 20 }), input) : null, lists, jobs.el);
  replace(el, f.el);
  if (input.isConnected && fine()) input.focus();
}

// ---------- Aufträge ----------

/** Auftrag nach dem Abschicken; sein Zustand läuft mit, bis er feststeht. changed: läuft bei jedem neuen Zustand. */
function resultCard(ctx, app, first, onChange) {
  let job = first;
  let over = false;
  const box = h('div', { class: 'run-result', role: 'status' });
  const draw = () => {
    const bad = job.state === 'failed' || job.state === 'unclear';
    const wait = job.state === 'waiting' && job.error;
    box.className = 'run-result' + (bad ? ' is-bad' : wait ? ' is-waiting' : ' is-good');
    replace(box, icon(bad ? 'error' : wait ? 'clock' : 'check', { size: 26 }), h('div', { class: 'grow' },
      h('strong', {}, t('webapps.run.result', { count: job.labels, printer: job.printer })), h('div', { class: 'run-result-line' }, jobState(job), job.template ? h('span', { class: 'muted' }, job.template) : null),
      job.error && (bad || wait) ? h('p', {}, errorText(job.error)) : null, bad ? h('p', {}, t(job.state === 'unclear' ? 'webapps.run.lookAtPrinter' : 'webapps.run.askForHelp')) : null));
  };
  (async () => {
    // der Server antwortet erst, wenn der Auftrag fertig ist oder die Zeit um ist
    for (let i = 0; !over && OPEN_STATES.includes(job.state) && job.state !== 'unclear' && i < 60; i++) {
      try {
        const next = await api.get(RUN + '/' + seg(app.id) + '/jobs/' + seg(job.id), { query: { wait: 20 }, signal: ctx.signal, background: true });
        if (over) return;
        const changed = next.state !== job.state;
        job = next;
        if (lastResult?.job.id === job.id) lastResult.job = job;
        if (changed) { draw(); onChange?.(); }
      } catch (e) { if (isAbort(e) || e.status === 404) return; }
      await new Promise(r => setTimeout(r, 1000));
    }
  })();
  draw();
  return { el: box, dispose: () => { over = true; } };
}

/** Eigene letzte Aufträge; mit Nachdruck, wenn die Anwendung ihn erlaubt. */
function jobsCard(ctx, app, outcome) {
  const list = h('ul', { class: 'run-jobs' });
  const el = h('section', { class: 'run-card', hidden: true }, h('h2', { class: 'run-label' }, t('webapps.run.jobs')), list);
  async function load() {
    try {
      const { items } = await api.get(RUN + '/' + seg(app.id) + '/jobs', { signal: ctx.signal, background: true });
      el.hidden = !items.length;
      replace(list, items.map(j => h('li', {}, h('div', { class: 'grow' }, h('strong', {}, j.template || t('printing.unnamed')), h('div', { class: 'run-result-line' }, jobState(j), h('span', { class: 'muted' }, t('webapps.run.jobLine', { count: j.labels, printer: j.printer })), ago(j.createdAt))),
        j.canReprint ? button({ label: 'webapps.run.again', icon: 'refresh', size: 'large', onClick: () => again(j) }) : null)));
    } catch (e) { if (!isAbort(e)) console.warn(e); }
  }
  async function again(j) {
    const f = app.reasonRequired ? form({ fields: [{ name: 'reason', type: 'text', label: 'printing.field.reason', maxLength: 500 }] }) : null;
    const key = newKey();
    const made = await dialog({
      title: t('webapps.run.againTitle'), icon: 'refresh', size: 'small', className: 'run-dialog', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('webapps.run.againText', { count: j.labels, name: j.template || t('printing.unnamed'), printer: j.printer })), f),
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'printing.action.print', icon: 'print', kind: 'primary', submit: true, onClick: async () => {
        const v = f?.getValues();
        if (v && !v.ok) return false;
        return api.post(RUN + '/' + seg(app.id) + '/jobs/' + seg(j.id) + '/reprint', { reason: v?.values.reason ?? null }, { idempotencyKey: key });
      } }],
    }).closed;
    if (!made) return;
    replace(outcome, resultCard(ctx, app, made, load).el);
    outcome.scrollIntoView({ block: 'nearest' });
    load();
  }
  load();
  return { el, load };
}

// ---------- Eingabemaske ----------

/** Auswahl aus einer Datenverbindung: tippen, scannen oder aufklappen. Der Server liefert die Einträge, die zu den übrigen Werten passen. */
function lookupInput(o) {
  const listId = uniqueId('lk');
  let items = [];
  let at = -1;
  let chosen = null; // gewählter Eintrag; null: Der Text im Feld gehört noch zu keinem
  let missed = null; // Text, zu dem es keinen Eintrag gibt
  let running = null;
  const input = /** @type {HTMLInputElement} */ (h('input', { type: 'text', class: 'input', id: o.id, role: 'combobox', 'aria-expanded': 'false', 'aria-autocomplete': 'list', 'aria-controls': listId, 'aria-labelledby': o.id + '-label', 'aria-describedby': o.describedBy, autocomplete: 'off', spellcheck: 'false' }));
  input.value = o.value || '';
  const label = h('div', { class: 'run-picked', 'aria-live': 'polite' });
  const list = h('ul', { class: 'pick-list run-picks', id: listId, role: 'listbox', 'aria-labelledby': o.id + '-label', popover: 'manual' });
  const open = button({ icon: 'chevronDown', title: 'webapps.run.showList', className: 'run-open', attrs: { tabindex: '-1' }, onClick: () => { if (list.matches(':popover-open')) hide(); else show(''); } });
  const root = /** @type {any} */ (h('div', { class: 'run-lookup' }, h('div', { class: 'run-lookup-row' }, input, open), label, list));
  const text = () => input.value.trim();
  function hide() {
    running?.abort();
    at = -1;
    input.setAttribute('aria-expanded', 'false');
    input.removeAttribute('aria-activedescendant');
    if (list.matches(':popover-open')) list.hidePopover();
  }
  function place() {
    if (!list.matches(':popover-open')) list.showPopover();
    input.setAttribute('aria-expanded', 'true');
    const r = input.getBoundingClientRect();
    const below = innerHeight - r.bottom - 12;
    const up = below < 220 && r.top > below;
    list.style.width = Math.min(Math.max(r.width + 48, 260), innerWidth - 16) + 'px';
    list.style.left = Math.min(r.left, Math.max(8, innerWidth - 16 - list.offsetWidth)) + 'px';
    list.style.maxHeight = Math.min(420, up ? r.top - 12 : below) + 'px';
    list.style.top = (up ? r.top - 4 - list.offsetHeight : r.bottom + 4) + 'px';
  }
  function mark() {
    [...list.querySelectorAll('[role=option]')].forEach((li, i) => { li.setAttribute('aria-selected', String(i === at)); if (i === at) { input.setAttribute('aria-activedescendant', li.id); li.scrollIntoView({ block: 'nearest' }); } });
  }
  /** Was einen Eintrag von anderen mit demselben Wert und derselben Erklärung unterscheidet. */
  const details = (x) => (items.some(y => y !== x && y.value === x.value && y.label === x.label) ? Object.values(x.fill).filter(v => v && v !== x.value && v !== x.label).join(', ') : '');
  function draw(note) {
    replace(list, note ? h('li', { class: 'pick-note', role: 'presentation' }, note) : null,
      items.map((x, i) => h('li', { role: 'option', id: listId + '-' + i, class: 'pick-item', onpointerdown: (e) => e.preventDefault(), onclick: () => { take(x, true); hide(); o.picked(); } }, h('span', { class: 'person-text' }, h('strong', {}, x.value), [x.label, details(x)].filter(Boolean).map(d => h('span', { class: 'person-detail' }, d))))));
    place();
    mark();
  }
  async function show(q) {
    running?.abort();
    running = new AbortController();
    const { signal } = running;
    try {
      const r = await o.load(q, { signal });
      if (signal.aborted) return;
      items = r.items;
      draw(r.filterMissing ? t('webapps.run.filterMissing') : !items.length ? t('webapps.run.noMatch') : null);
      if (r.more) list.append(h('li', { class: 'pick-note', role: 'presentation' }, t('webapps.run.moreChoices')));
    } catch (e) { if (!isAbort(e)) { hide(); toast(e); } }
  }
  /** Übernimmt einen Eintrag samt den Feldern, die er ausfüllt. byHand: Die Person hat ihn gewählt. */
  function take(x, byHand) {
    if (input.value !== x.value) {
      const whole = document.activeElement === input && input.selectionStart === 0 && input.selectionEnd === input.value.length;
      input.value = x.value;
      if (whole && !byHand) input.select(); // sonst hängte der nächste Scan sich an den Wert an
    }
    chosen = x;
    missed = null;
    label.textContent = x.label || '';
    if (byHand) o.changed();
    o.fill(x.fill);
  }
  function forget() { chosen = null; missed = null; label.textContent = ''; }
  const later = debounce(() => show(text()), 220);
  input.addEventListener('input', () => { forget(); o.changed(); later(); });
  input.addEventListener('blur', () => { later.cancel(); hide(); o.left(); });
  input.addEventListener('keydown', (e) => {
    const isOpen = list.matches(':popover-open');
    if (e.key === 'ArrowDown') { e.preventDefault(); if (isOpen) { at = Math.min(items.length - 1, at + 1); mark(); } else show(''); }
    else if (e.key === 'ArrowUp' && isOpen) { e.preventDefault(); at = Math.max(0, at - 1); mark(); }
    else if (e.key === 'Escape' && isOpen) { e.preventDefault(); e.stopPropagation(); hide(); }
    else if (e.key === 'Enter' && isOpen && items[at]) { const x = items[at]; take(x, true); }
  });
  /**
   * Ordnet den Text im Feld einem Eintrag zu und füllt die Felder, die er mitbringt; egal, ob er getippt, gescannt oder vorgegeben ist.
   * @returns {Promise<'ok'|'unknown'|'several'|'filter'>} unknown: Es gibt ihn nicht, und nur Werte der Liste sind erlaubt; several: Er kommt mehrmals vor
   */
  root.settle = async (signal) => {
    const wanted = text();
    if (!wanted) { forget(); o.clear(); return 'ok'; }
    if (chosen?.value === wanted || missed === wanted) return 'ok';
    later.cancel();
    const r = await o.load(wanted, { exact: true, signal });
    let found = r.items;
    // wer die Erklärung daneben abtippt, meint denselben Eintrag
    if (!found.length && !r.filterMissing) found = (await o.load(wanted, { signal })).items.filter(x => x.label?.toLowerCase() === wanted.toLowerCase());
    if (text() !== wanted || chosen) return root.settle(signal); // inzwischen weitergetippt oder gewählt
    if (found.length === 1) { hide(); take(found[0], false); return 'ok'; }
    if (found.length) { items = found; o.clear(true); return 'several'; }
    o.clear(!!r.filterMissing || o.strict);
    if (r.filterMissing) return 'filter';
    if (o.strict) return 'unknown';
    missed = wanted;
    return 'ok';
  };
  /** Ein Feld, von dem die Liste abhängt, ist anders: Was nicht mehr passt, verschwindet; bleibt nur ein Eintrag, ist er gewählt. */
  root.dependsChanged = async (signal) => {
    const before = chosen;
    const wanted = text();
    const same = wanted ? (await o.load(wanted, { exact: true, signal })).items : [];
    if (text() !== wanted || chosen !== before) return;
    if (before && same.some(x => x.row === before.row && x.value === before.value && x.label === before.label)) return;
    if (same.length) { forget(); o.rechosen(); if (same.length === 1) take(same[0], false); return; }
    const r = await o.load('', { signal });
    if (text() !== wanted || chosen !== before) return;
    if (r.items.length === 1 && !r.more) { o.rechosen(); take(r.items[0], false); return; }
    if (!wanted || (!before && !o.strict)) return;
    input.value = '';
    forget();
    o.clear();
  };
  /** Zeigt die Einträge, zwischen denen settle() nicht entscheiden konnte. */
  root.ask = () => { input.focus(); draw(t('webapps.run.chooseRow')); };
  root.forget = forget;
  /** Liefert eine Funktion, die Text und gewählten Eintrag von jetzt wiederherstellt. */
  root.keep = () => { const was = { value: input.value, chosen, missed, label: label.textContent }; return () => { later.cancel(); input.value = was.value; ({ chosen, missed } = was); label.textContent = was.label; }; };
  root.isSettled = () => !text() || !!chosen || missed === text();
  root.row = () => (chosen ? chosen.row : null);
  root.isChosen = () => !!chosen;
  root.getValue = text;
  root.setValue = (v) => { input.value = v ?? ''; forget(); };
  root.setDisabled = (b) => { input.disabled = b; open.disabled = b; };
  root.field = input;
  if (o.disabled) root.setDisabled(true);
  return root;
}

const PROBLEMS = { unknown: 'webapps.valueUnknown', several: 'webapps.run.chooseRowOf', filter: 'webapps.filterMissing' };

/**
 * Eingabemaske einer Vorlage nach den Angaben der Anwendung.
 * @param {object} info Antwort von GET /webapps/run/{id}/form
 * @param {{lookup: (body: object, signal: AbortSignal) => Promise<object>, onChange: () => void, onInput: (name: string) => void, picked: (name: string) => void, signal: AbortSignal}} o
 *   onChange: Es steht etwas anderes da; onInput: Jemand hat etwas eingegeben
 */
function mask(info, o) {
  const fields = info.fields.map(x => ({ ...x, field: { ...x.field, description: x.help ?? x.field.description } }));
  const lookups = new Map(); // Name im Formular → Auswahlfeld
  const log = inputLog();
  let f = null;
  const indexOf = (field) => fields.findIndex(x => x.field.name === field);
  const nameOf = (field) => 'v' + indexOf(field);
  const edited = (field) => { log.edit(field); dirty.add(field); settleLater(); o.onInput(field); o.onChange(); };
  const inputs = fields.map((x, i) => {
    const made = inputOf(x.field, i);
    if (x.readOnly) return { ...made, spec: { ...made.spec, optional: false, locked: true, lockedHint: 'webapps.run.fixed' } };
    if (!x.lookup) return made;
    const { name } = x.field;
    const targets = x.lookup.fills.filter(n => n !== name);
    /** Trägt Werte eines Eintrags ein; null: wieder leer, Festes wie vorgegeben. */
    const write = (names, valueOf) => {
      if (!names.length) return;
      f.setValues(Object.fromEntries(names.map(n => [nameOf(n), shownValue(n, valueOf(n))])));
      for (const n of names) { f.setError(nameOf(n), null); dirty.add(n); }
      o.onChange();
    };
    const control = (c) => {
      const el = lookupInput({
        ...c, strict: x.lookup.strict, picked: () => o.picked('v' + i), left: () => settleLater(), rechosen: () => log.choose(name),
        load: (search, { exact = false, signal } = {}) => o.lookup({ field: name, search, exact, ...input() }, signal || o.signal),
        fill: (values) => { dirty.add(name); write(log.fill(name, targets), n => values[n] ?? ''); f.setError('v' + i, null); o.onChange(); },
        // blank: So wird nichts gedruckt; auch eine Vorgabe daneben sähe aus, als gehörte sie zu diesem Wert
        clear: (blank) => write(log.clear(name, targets), n => (fields[indexOf(n)].readOnly && !blank ? fields[indexOf(n)].field.default : '')),
      });
      lookups.set('v' + i, el);
      return el;
    };
    return { ...made, spec: { name: 'v' + i, field: made.spec.field, text: x.field.label, helpText: made.spec.helpText, optional: made.spec.optional, default: x.field.default, type: 'custom', control } };
  });
  /** Wert der Vorlage in der Form des Eingabefelds; nur Datumsfelder unterscheiden sich. */
  function shownValue(name, value) {
    const i = indexOf(name);
    return inputs[i].spec.type === 'date' ? readDay(value, fields[i].field.format) : value;
  }
  const dirty = new Set(); // Felder, deren Änderung die Listen anderer Felder noch nicht kennen
  let work = Promise.resolve();
  /**
   * Ordnet alle nachzuschlagenden Felder ihren Einträgen zu, bis alles zusammenpasst. Läuft immer nur einmal zur gleichen Zeit.
   * @param {boolean} [quiet] nebenbei: lässt das Feld in Ruhe, in dem gerade jemand schreibt
   * @returns {Promise<Map<string, string>>} Name im Formular → was noch fehlt
   */
  function settle(quiet) {
    const next = work.catch(() => {}).then(() => settleNow(quiet));
    work = next;
    return next;
  }
  async function settleNow(quiet) {
    const problems = new Map();
    // jede Runde kann Felder füllen, von denen andere Listen abhängen; mehr als eine Runde je Feld braucht es nicht
    for (let round = 0; round <= lookups.size; round++) {
      const names = [...dirty];
      dirty.clear();
      problems.clear();
      for (const [key, el] of lookups) {
        const x = fields[Number(key.slice(1))];
        if (names.some(n => n !== x.field.name && x.lookup.dependsOn.includes(n))) await el.dependsChanged(o.signal);
        if (quiet && document.activeElement === el.field && (!log.isOpen(x.field.name) || el.field.getAttribute('aria-expanded') === 'true')) continue;
        const state = await el.settle(o.signal);
        if (state !== 'ok') problems.set(key, state);
      }
      if (!dirty.size && (quiet || [...lookups].every(([k, el]) => el.isSettled() || problems.has(k)))) break;
    }
    return problems;
  }
  const settleLater = debounce(() => settle(true).catch(e => { if (!isAbort(e)) console.warn(e); }), 250);
  const show = (key, state) => f.setError(key, t(PROBLEMS[state], { name: fields[Number(key.slice(1))].field.label, value: lookups.get(key).getValue() }));
  f = form({ columns: 2, fields: inputs.map(x => x.spec), onChange: (name) => edited(fields[Number(name.slice(1))].field.name) });
  inputs.forEach((x, i) => {
    const control = f.input('v' + i);
    if (fields[i].lookup && !fields[i].readOnly) return;
    if (x.inputmode) control.setAttribute('inputmode', x.inputmode);
    if (!x.suggestions?.length) return;
    const list = h('datalist', { id: uniqueId('choices') }, x.suggestions.map(value => h('option', { value })));
    control.setAttribute('list', list.id);
    control.after(list);
  });
  const starts = counterStarts(fields.filter(x => !x.readOnly).map(x => x.field));
  function current() {
    const raw = f.raw();
    return Object.fromEntries(fields.map((x, i) => [x, i]).filter(([x]) => !x.readOnly).map(([x, i]) => [x.field.name, inputs[i].read(raw['v' + i])]));
  }
  /**
   * Eingaben für den Server. Zähler, an denen niemand etwas geändert hat, bestimmt er selbst, und was ein gewählter Eintrag ausfüllt, nimmt er aus der
   * Tabelle: Mitgeschickt gälte es als eigene Eingabe. rows sagt ihm, welche Zeile gemeint ist, wenn ein Wert mehrmals vorkommt.
   */
  function input() {
    const values = starts.wanted(current());
    for (const name of Object.keys(values)) if (lookups.get(nameOf(log.source(name)))?.isChosen()) delete values[name];
    return { values, rows: Object.fromEntries([...lookups].filter(([, el]) => el.row()).map(([key, el]) => [fields[Number(key.slice(1))].field.name, el.row()])) };
  }
  const showCounters = (values) => f.setValues(Object.fromEntries(Object.entries(values).map(([n, v]) => [nameOf(n), v])));
  if ([...lookups.values()].some(el => !el.isSettled())) settleLater();
  return {
    form: f, fields: fields.map(x => x.field), input,
    /** Vor dem Drucken: Jeder Wert gehört zu einem Eintrag. false: Etwas fehlt; der Fokus steht dort. */
    async ready() {
      settleLater.cancel();
      const problems = await settle();
      for (const [key, state] of problems) show(key, state);
      const [first] = problems;
      if (!first) return true;
      const el = lookups.get(first[0]);
      if (first[1] === 'several') el.ask(); else { el.field.focus(); el.field.select(); }
      return false;
    },
    /** Setzt Werte in der Schreibweise der Vorlage, etwa aus der Adresse, und füllt aus, was dazugehört. */
    async set(values) {
      f.setValues(Object.fromEntries(Object.entries(values).map(([n, v]) => [nameOf(n), shownValue(n, v)])));
      // Was ausdrücklich dabeisteht, geht vor dem, was ein Eintrag mitbringt; deshalb zuletzt.
      const names = Object.keys(values);
      const targets = new Set(names.flatMap(n => fields[indexOf(n)].lookup?.fills.filter(x => x !== n) || []));
      for (const n of [...names.filter(x => !targets.has(x)), ...names.filter(x => targets.has(x))]) { log.edit(n); dirty.add(n); }
      settleLater.cancel();
      const problems = await settle();
      for (const [key, state] of problems) if (names.includes(fields[Number(key.slice(1))].field.name)) show(key, state);
    },
    /** Wieder die Vorgaben. */
    reset() { f.reset(); log.reset(); showCounters(starts.defaults()); dirty.clear(); if (lookups.size) settleLater(); },
    /** Es wurde gedruckt, die Eingaben bleiben; nur eine eingegebene Nummer war für diesen einen Druck. */
    printed(sent) { log.printed(); showCounters(starts.printed(sent, current())); },
    /** Der Server kennt einen gewählten Eintrag nicht mehr so: neu nachsehen. */
    recheck() { for (const el of lookups.values()) el.forget(); return settle(); },
    /** Zähler laufen nach dem Drucken weiter. */
    counters: (fresh) => showCounters(starts.refresh(fresh.fields.map(x => x.field), current())),
    /** Schritte für Eingabetaste und Scanner. */
    steps: () => fields.map((x, i) => ({ x, i })).filter(({ x }) => !x.readOnly).map(({ x, i }) => {
      const name = 'v' + i;
      const lookup = lookups.get(name);
      const { type } = inputs[i].spec;
      const control = lookup ? lookup.field : f.input(name);
      const empty = () => !String(f.raw()[name] ?? '').trim();
      return {
        name, control, empty, whole: !!lookup,
        /** Steht noch aus: von niemandem ausgefüllt, höchstens vorgegeben. */
        open: () => log.isOpen(x.field.name) || (empty() && log.source(x.field.name) !== null) || !!(lookup && !lookup.isSettled()),
        keep: () => lookup?.keep() ?? null,
        filled: () => log.source(x.field.name) !== null && !empty(),
        anyText: type !== 'select' && type !== 'date',
        settle: async () => {
          if (!lookup) return true;
          settleLater.cancel();
          const state = (await settle()).get(name);
          if (!state) return true;
          show(name, state);
          if (state === 'several') lookup.ask();
          return false;
        },
        /** Übernimmt einen gescannten Text; false, wenn er zu diesem Feld nicht passt. */
        put(text) {
          if (type === 'select') { const hit = x.field.choices.find(c => c === text) ?? x.field.choices.find(c => c.toLowerCase() === text.toLowerCase()); if (hit == null) return false; f.setValues({ [name]: hit }); }
          else if (type === 'date') { const day = readDay(text, x.field.format) || (/^\d{4}-\d\d-\d\d$/.test(text) ? readDay(formatDay(text, x.field.format), x.field.format) : null); if (!day) return false; f.setValues({ [name]: day }); }
          else f.setValues({ [name]: text });
          f.setError(name, null);
          edited(x.field.name);
          return true;
        },
      };
    }),
    dispose: () => settleLater.cancel(),
  };
}

// ---------- Datensätze ----------

/**
 * Datensätze mit Haken und Menge. Die Auswahl bleibt beim Suchen stehen.
 * @param {{columns: string[]}} info
 * @param {{load: (search: string, exact: boolean, signal: AbortSignal) => Promise<object>, onChange: () => void, signal: AbortSignal, ask: boolean}} o ask: Die Person bestimmt die Menge; sonst steht sie fest
 */
function recordPicker(info, o) {
  const picks = new Map(); // Schlüssel → { record, quantity }
  const rows = new WeakMap(); // Mengenfeld → Schlüssel
  let shown = { columns: info.columns, items: [], more: false };
  let latest = null; // zuletzt gescannter oder gesuchter Satz
  const input = /** @type {HTMLInputElement} */ (h('input', { type: 'search', class: 'input run-search', placeholder: t('webapps.run.searchRecords'), 'aria-label': t('webapps.run.searchRecords'), autocomplete: 'off' }));
  const box = h('div', { class: 'run-records' }, loading());
  const total = h('p', { class: 'run-total' });
  const last = h('p', { class: 'run-latest', role: 'status', hidden: true });
  const error = h('div', { class: 'field-error', hidden: true, role: 'alert' });
  const el = h('div', { class: 'stack field' }, h('div', { class: 'run-find' }, icon('search', { size: 20 }), input), error, last, box, total);
  const count = () => [...picks.values()].reduce((n, p) => n + p.quantity, 0);
  /** Vorgeschlagene Menge; 0 nur, wenn sie feststeht: Dann lässt sich der Satz nicht drucken. */
  const amount = (r) => (o.ask ? Math.max(1, r.quantity) : r.quantity);
  const nameOf = (r) => [...new Set([r.key, ...r.cells])].filter(Boolean).slice(0, 2).join(', ');
  const put = (r, quantity) => picks.set(r.key, { record: r, quantity });
  function changed() {
    error.hidden = true;
    total.textContent = t('webapps.run.picked', { records: picks.size, labels: count() });
    if (latest && !picks.has(latest)) latest = null;
    const pick = picks.get(latest);
    last.hidden = !pick;
    last.classList.remove('is-bad');
    if (pick) replace(last, icon('check', { size: 18 }), h('span', {}, t('webapps.run.latest', { name: nameOf(pick.record), count: pick.quantity })));
    o.onChange();
  }
  /** Sagt an der Stelle des gewählten Satzes, warum nichts gewählt wurde: Der alte dort sähe aus, als hätte der Scan ihn getroffen. */
  function miss(text) {
    latest = null;
    for (const line of box.querySelectorAll('.is-latest')) line.classList.remove('is-latest');
    last.hidden = false;
    last.classList.add('is-bad');
    replace(last, icon('alert', { size: 18 }), h('span', {}, text));
    last.scrollIntoView({ block: 'nearest' });
  }
  function row(r) {
    const id = uniqueId('rec');
    const none = amount(r) === 0;
    const check = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', id, checked: picks.has(r.key), disabled: none }));
    const quantity = o.ask ? /** @type {HTMLInputElement} */ (h('input', { type: 'text', inputmode: 'numeric', class: 'input input-num', 'aria-label': t('webapps.run.quantityOf', { name: r.cells[0] || r.key }), maxlength: '5' })) : null;
    const line = h('tr', { class: none ? 'is-off' : undefined }, h('td', { class: 'run-record-check' }, check), r.cells.map((c, i) => h('td', { dataset: { label: shown.columns[i] } }, h('label', { for: id }, c || '–'))),
      h('td', { class: 'run-record-quantity', dataset: { label: t('webapps.run.quantity') } }, quantity || h('span', { class: 'run-record-fixed', title: none ? t('webapps.run.noQuantity') : undefined }, fmt.integer(r.quantity))));
    const drawRow = () => { line.classList.toggle('is-selected', picks.has(r.key)); line.classList.toggle('is-latest', latest === r.key); check.checked = picks.has(r.key); if (quantity) quantity.value = String(picks.get(r.key)?.quantity ?? amount(r)); };
    check.addEventListener('change', () => { if (check.checked) put(r, Number(quantity?.value) || amount(r)); else picks.delete(r.key); changed(); drawRow(); });
    if (quantity) {
      rows.set(quantity, r.key);
      // wer eine Menge einträgt, will den Satz auch drucken; 0 heißt nicht
      quantity.addEventListener('input', () => { const n = /^\d+$/.test(quantity.value.trim()) ? Number(quantity.value) : NaN; if (n > 0) put(r, n); else picks.delete(r.key); check.checked = picks.has(r.key); line.classList.toggle('is-selected', picks.has(r.key)); changed(); });
      quantity.addEventListener('blur', drawRow);
      quantity.addEventListener('focus', () => quantity.select());
    }
    drawRow();
    return line;
  }
  function draw() {
    // Der gerade gescannte Satz ist immer zu sehen, auch wenn die Liste ihn sonst nicht zeigt.
    const pick = picks.get(latest);
    const items = pick && !input.value.trim() && !shown.items.some(r => r.key === latest) ? [pick.record, ...shown.items] : shown.items;
    if (!items.length) { replace(box, emptyState({ icon: 'search', title: t(shown.filterMissing ? 'webapps.run.filterMissing' : input.value.trim() ? 'webapps.run.noMatch' : 'webapps.run.noRecords'), compact: true })); return; }
    const free = items.filter(r => amount(r) > 0);
    const every = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', 'aria-label': t('webapps.run.pickAll'), checked: !!free.length && free.every(r => picks.has(r.key)), disabled: !free.length }));
    every.addEventListener('change', () => { for (const r of free) if (!every.checked) picks.delete(r.key); else if (!picks.has(r.key)) put(r, amount(r)); draw(); changed(); });
    replace(box, h('table', { class: 'run-table' }, h('thead', {}, h('tr', {}, h('th', { scope: 'col', class: 'run-record-check' }, h('label', {}, every, h('span', { class: 'run-all', 'aria-hidden': 'true' }, t('webapps.run.pickAll')))), shown.columns.map(c => h('th', { scope: 'col' }, c)), h('th', { scope: 'col', class: 'run-record-quantity' }, t('webapps.run.quantity')))), h('tbody', {}, items.map(row))),
      shown.more ? h('p', { class: 'muted run-note' }, t('webapps.run.moreRecords', { count: shown.items.length })) : null);
  }
  let running = null;
  async function load() {
    running?.abort();
    running = new AbortController();
    try {
      shown = await o.load(input.value.trim(), false, AbortSignal.any([running.signal, o.signal]));
      draw();
    } catch (e) { if (!isAbort(e)) replace(box, errorNotice(e, load)); }
  }
  const later = debounce(load, 250);
  input.addEventListener('input', later);
  async function choose(r) {
    if (!amount(r)) { miss(t('webapps.run.noQuantityOf', { name: nameOf(r) })); return; }
    // ein zweites Mal gescannt heißt eins mehr, außer die Menge steht fest
    put(r, picks.has(r.key) ? picks.get(r.key).quantity + (o.ask ? 1 : 0) : amount(r));
    latest = r.key;
    input.value = '';
    later.cancel();
    await load();
    changed();
    box.querySelector('.is-latest')?.scrollIntoView({ block: 'nearest' });
  }
  /**
   * Wählt den Satz, dessen Schlüssel oder eine Spalte genau so lautet. Ein Teil davon genügt nicht: Das wäre ein fremdes Etikett.
   * @returns {Promise<boolean>} false: gibt es nicht
   */
  async function pick(text) {
    later.cancel();
    const r = await o.load(text, true, o.signal);
    const hits = r.items.filter(x => x.key.toLowerCase() === text.toLowerCase());
    const [hit, second] = hits.length ? hits : r.items;
    if (!hit) return false;
    if (!second) { await choose(hit); return true; }
    input.value = text;
    shown = { ...shown, items: r.items, more: r.more };
    draw();
    miss(t('webapps.run.severalRecords', { text }));
    return true;
  }
  /** Eingabetaste im Suchfeld: der genaue Treffer, sonst der einzige, der übrig bleibt. */
  async function find() {
    const text = input.value.trim();
    if (!text) return;
    try {
      if (await pick(text)) return;
      await load();
      if (shown.items.length === 1) { await choose(shown.items[0]); return; }
      if (!shown.items.length) miss(t('webapps.run.scanNotFound', { text }));
      input.select();
    } catch (e) { if (!isAbort(e)) toast(e); }
  }
  load();
  total.textContent = t('webapps.run.picked', { records: 0, labels: 0 });
  return {
    el, input, pick, find, miss, first: () => [...picks.keys()][0], values: () => [...picks].map(([key, p]) => (o.ask ? { key, quantity: p.quantity } : { key })),
    /** Gehört das Feld zu einer Zeile? Liefert eine Funktion, die ihre Auswahl von jetzt wiederherstellt. */
    keep(field) {
      const key = rows.get(field);
      if (!key) return null;
      const before = picks.get(key);
      return () => { if (before) picks.set(key, before); else picks.delete(key); draw(); changed(); };
    },
    /** Mengenfeld der nächsten Zeile. */
    after(field) { const all = [...box.querySelectorAll('.run-record-quantity .input')]; return /** @type {HTMLInputElement|undefined} */ (all[all.indexOf(field) + 1]); },
    clear() { picks.clear(); latest = null; input.value = ''; load(); changed(); },
    /** Die Liste gilt für andere Werte als bisher: Was dafür gewählt war, passt nicht mehr. */
    refilter() { if (picks.size) { picks.clear(); latest = null; changed(); toast(t('webapps.run.picksCleared'), 'warning'); } load(); },
    drop(keys) { for (const k of keys) picks.delete(k); load(); changed(); },
    setError(text) { error.textContent = text || ''; error.hidden = !text; },
    dispose: () => { later.cancel(); running?.abort(); },
  };
}

// ---------- Drucker ----------

/** Bis zu sechs Drucker als große Schaltflächen mit ihrem Zustand, sonst eine Auswahlliste. */
function printerPicker(printers, start, onChange) {
  const error = h('div', { class: 'field-error', hidden: true, role: 'alert' });
  const state = h('div', { class: 'print-target' });
  let value = start && printers.some(p => p.id === start) ? start : printers.length === 1 ? printers[0].id : null;
  const states = new Map();
  const pick = (id) => { value = id; error.hidden = true; draw(); onChange(); };
  const few = printers.length <= 6;
  const name = uniqueId('printer');
  const select = few ? null : /** @type {HTMLSelectElement} */ (h('select', { class: 'input', 'aria-labelledby': name + '-l', onchange: () => pick(select.value || null) }, h('option', { value: '' }, t('ui.form.choose')), printers.map(p => h('option', { value: p.id }, p.name))));
  const el = h('div', { class: 'field field-wide' }, h('div', { class: 'field-label', id: name + '-l' }, t('printing.field.printer')),
    few ? h('div', { class: 'run-printers', role: 'radiogroup', 'aria-labelledby': name + '-l' }, printers.map((p) => {
      const line = h('span', { class: 'run-printer-state' });
      states.set(p.id, line);
      return h('label', { class: 'run-printer' }, h('input', { type: 'radio', name, value: p.id, checked: p.id === value, onchange: () => pick(p.id) }), h('span', { class: 'grow' }, h('strong', {}, p.name), line));
    })) : [select, state], error);
  const describe = (p) => [printerState(p), p.fits === false ? statusDot('warning', t('printing.media.other')) : null, p.waiting ? h('span', { class: 'muted' }, t('printing.waitingBefore', { count: p.waiting })) : null];
  function draw() {
    if (few) { for (const p of printers) replace(states.get(p.id), describe(p)); return; }
    select.value = value || '';
    const p = printers.find(x => x.id === value);
    replace(state, p ? describe(p) : null);
  }
  draw();
  return {
    el, get: () => value, setError(text) { error.textContent = text || ''; error.hidden = !text; }, focus: () => /** @type {HTMLElement} */ (el.querySelector('input:checked, input, select'))?.focus(),
    /** Neuer Zustand; die Auswahl bleibt, wie sie ist. */
    update(fresh) { printers = printers.map(p => fresh.find(x => x.id === p.id) || p); draw(); },
  };
}

/** Zahl mit großen Knöpfen für weniger und mehr. */
function stepper(o) {
  const id = uniqueId('n');
  const input = /** @type {HTMLInputElement} */ (h('input', { type: 'text', inputmode: 'numeric', class: 'input input-num run-number', id, maxlength: '6', autocomplete: 'off' }));
  const error = h('div', { class: 'field-error', hidden: true, role: 'alert' });
  const get = () => (/^\d{1,6}$/.test(input.value.trim()) ? Number(input.value) : NaN);
  const set = (n) => { input.value = String(n); setError(null); o.onChange(); };
  const setError = (text) => { error.textContent = text || ''; error.hidden = !text; input.toggleAttribute('aria-invalid', !!text); };
  const add = (d) => set(Math.min(Math.max(1, (get() || 0) + d), o.max));
  input.value = String(o.value);
  input.addEventListener('input', () => { setError(null); o.onChange(); });
  input.addEventListener('focus', () => input.select());
  const el = h('div', { class: 'field run-stepper' }, h('label', { class: 'field-label', for: id }, t(o.label)), h('div', { class: 'run-step' }, button({ icon: 'minus', title: 'webapps.run.less', size: 'large', onClick: () => add(-1) }), input, button({ icon: 'plus', title: 'webapps.run.moreOne', size: 'large', onClick: () => add(1) })), error);
  return { el, input, set, get, setError, check() { const n = get(); const ok = n >= 1 && n <= o.max; setError(ok ? null : t('common.outOfRange', { min: 1, max: o.max })); return ok; } };
}

// ---------- Drucken ----------

async function drawPrint(ctx, el, app, start, templateId, several) {
  const url = RUN + '/' + seg(app.id);
  const info = await api.get(url + '/form', { query: { template: templateId }, signal: ctx.signal });
  const { options } = app;
  const { station } = start;
  const alone = app.templates.length === 1 && !app.more && !app.blocked.length;
  const back = !alone ? runHref(app.id) : several ? '#/drucken' : null;
  const name = app.templates.find(x => x.id === templateId)?.name || info.template.name.replace(/\.plakette$/i, '');
  ctx.title(name);
  const f = frame(ctx, { title: alone ? app.name : name, sub: alone ? app.description : app.name, back, backLabel: alone ? 'webapps.run.toApps' : 'webapps.run.otherTemplate' });

  const outcome = h('div', { class: 'run-outcome' });
  const problem = h('div', { 'aria-live': 'assertive' });
  let result = null;
  let busy = false;
  const left = runningOf(app.id); // Druck, der beim Neuladen noch lief
  let key = left && !left.done && left.template === templateId ? left.base : newKey();
  let printed = null; // { at, changed }: letzter Druck auf dieser Seite

  const m = mask(info, {
    signal: ctx.signal, onChange: () => changed(), picked: (field) => next(field),
    onInput: (field) => { touched(); if (info.records?.dependsOn.includes(field)) refilter(); },
    lookup: (body, signal) => api.post(url + '/lookup', { template: templateId, ...body }, { signal }),
  });
  const records = info.records ? recordPicker(info.records, { signal: ctx.signal, ask: options.askQuantity, onChange: () => { touched(); changed(); }, load: (search, exact, signal) => api.post(url + '/records', { template: templateId, search, exact, ...m.input() }, { signal }) }) : null;
  const refilter = debounce(() => records.refilter(), 300);
  const printers = printerPicker(info.printers, info.printerId, () => { touched(); changed(); });
  const quantity = options.askQuantity && !records ? stepper({ label: 'webapps.run.labels', value: options.quantity, max: options.maxLabels, onChange: () => { touched(); changed(); } }) : null;
  const copies = options.askCopies ? stepper({ label: 'printing.field.copies', value: 1, max: options.maxLabels, onChange: () => { touched(); changed(); } }) : null;
  const go = button({ label: 'printing.action.print', icon: 'print', kind: 'primary', type: 'submit', className: 'run-go', disabled: !info.printers.length });
  const target = h('span', { class: 'run-go-target' });
  go.querySelector('.btn-label').append(target);
  const jobs = jobsCard(ctx, app, outcome);
  ctx.onDispose(() => { m.dispose(); refilter.cancel(); records?.dispose(); result?.dispose(); });

  // ----- Vorschau -----
  const view = options.preview ? preview({ alt: t('printing.previewOf', { name }), height: 'min(38vh, 340px)' }) : null;
  if (view) { ctx.onDispose(view.dispose); view.setMessage(loading()); }
  const pager = labelPager(() => changed());
  let drawing = null;
  let drawn = null;
  const picture = debounce(async () => {
    if (!view) return;
    const first = records?.first();
    if (records && !first) { drawing?.abort(); drawn = null; view.setMessage(h('span', { class: 'muted' }, t('webapps.run.pickForPreview'))); return; }
    const body = { template: templateId, printer: printers.get(), ...m.input(), quantity: quantity?.get() || options.quantity, records: first ? [{ key: first, quantity: 1 }] : null };
    const now = JSON.stringify(body);
    if (now === drawn) return;
    drawing?.abort();
    drawing = new AbortController();
    try { view.setSource(await api.blob(url + '/preview', { body, signal: AbortSignal.any([drawing.signal, ctx.signal]), background: true })); drawn = now; } catch (e) {
      if (isAbort(e)) return;
      drawn = null;
      const problems = Object.fromEntries(Object.entries(withLabels(e.fields, m.fields) || {}).map(([k, list]) => [k, list.map(x => (x.key === 'webapps.valueAmbiguous' || x.key === 'webapps.choiceChanged' ? { ...x, key: 'webapps.run.chooseRowOf' } : x))]));
      view.setMessage(previewProblem({ ...e, fields: problems }));
    }
  }, 300);
  ctx.onDispose(() => { picture.cancel(); drawing?.abort(); });
  /** Jemand hat etwas eingegeben oder gewählt: Der nächste Druck ist kein versehentlich doppelter. */
  function touched() { if (printed) printed.changed = true; }
  function changed() {
    replace(problem);
    const chosen = info.printers.find(p => p.id === printers.get());
    target.textContent = chosen ? t('webapps.run.onPrinter', { printer: chosen.name }) : '';
    picture();
    markTarget();
  }

  // ----- Reihenfolge der Eingabe -----
  const number = (name, x) => x && { name, control: x.input, numeric: true, empty: () => false, open: () => false, filled: () => false, settle: async () => x.check(), put: () => false };
  const steps = () => [...m.steps(), number('quantity', quantity), number('copies', copies)].filter(Boolean);
  const focus = (step, preventScroll = false) => { step.control.focus({ preventScroll }); step.control.select?.(); };
  /**
   * Geht vom Feld name weiter: zum nächsten, am Ende zum Druckknopf. Was ein gewählter Eintrag ausgefüllt hat, überspringt es; sonst landete der
   * nächste Scan dort. still: gescannt, ohne dass ein Feld den Fokus hat; dann bleibt er weg, sonst käme am Tablet die Bildschirmtastatur.
   */
  async function next(from, still) {
    const list = steps();
    const i = list.findIndex(s => s.name === from);
    try { if (list[i] && !await list[i].settle()) { if (!still || document.activeElement === list[i].control) focus(list[i]); else markTarget(); return; } } catch (e) { if (!isAbort(e)) toast(e); return; }
    const rest = list.slice(i + 1).filter(s => !s.filled());
    if (options.printAfterLastField && !rest.some(s => !s.numeric) && (!list[i]?.numeric || !rest.length)) { await submit(); return; }
    if (still) { markTarget(); return; }
    if (rest[0]) focus(rest[0]); else go.focus();
  }

  // ----- Scanner -----
  let buffer = '';
  let times = [];
  let before = null; // Auswahl, bevor ein Scan sie verstellen konnte
  const queue = []; // während des Druckens gescannt
  const starts = new WeakMap(); // Feld → { value, at, times, text, undo, printed }: Stand vor der laufenden Eingabe
  const collected = () => { const x = { text: buffer, fast: isScan(times) }; buffer = ''; times = []; if (x.fast) scannerSeen = true; return x; };
  const isTyped = 'input:not([type=radio]):not([type=checkbox]):not([type=date]):not([type=datetime-local]), textarea';

  /** Hierhin geht ein Scan, wenn kein Textfeld den Fokus hat. Bei Datensätzen immer zuerst in deren Liste. */
  function scanTarget() {
    const open = m.steps().filter(s => s.open());
    return records ? { control: records.input } : open.find(s => s.anyText) || open[0] || null;
  }
  const sign = h('span', { class: 'run-scan' }, icon('scan', { size: 15 }), t('webapps.run.scanHere'));
  /** Zeigt am Feld, wohin der nächste Scan geht. An einem PC ohne Scanner wäre das nur verwirrend. */
  function markTarget() {
    const useful = options.printCode || isLimited() || scannerSeen || !fine();
    const control = useful && !document.activeElement?.matches(isTyped) ? scanTarget()?.control : null;
    const field = control?.closest('.field');
    for (const x of f.el.querySelectorAll('.is-scan-target')) if (x !== field) x.classList.remove('is-scan-target');
    if (!field) { sign.remove(); return; }
    field.classList.add('is-scan-target');
    if (records) field.prepend(sign); else field.querySelector('.field-label').append(sign);
  }
  for (const e of ['focusin', 'focusout']) f.el.addEventListener(e, () => setTimeout(markTarget));

  /** Der Barcode zum Drucken: zweimal gelesen ist nicht zweimal gewollt. */
  async function printByCode() {
    if (isRepeated(printed, Date.now())) { toast(t('webapps.run.alreadyPrinted'), 'info'); return; }
    await submit();
  }

  /** Ein Scan außerhalb eines Textfelds: Druckcode, Datensatz, das gewählte Feld oder das erste, das noch niemand ausgefüllt hat. */
  async function scanned(text) {
    if (options.printCode && text === options.printCode) { await printByCode(); return; }
    try { if (records && await records.pick(text)) return; } catch (e) { if (!isAbort(e)) toast(e); return; }
    const list = m.steps();
    const here = list.find(s => s.control === document.activeElement);
    const free = list.filter(s => (records ? s.empty() : s.open()));
    for (const step of [here, ...free]) {
      if (!step?.put(text)) continue;
      const still = !here && !fine();
      if (!still) focus(step);
      await next(step.name, still);
      return;
    }
    if (records) records.miss(t('webapps.run.scanNotFound', { text }));
    else toast(t(free.length || !list.length ? 'webapps.run.scanIgnored' : 'webapps.run.scanFull', { text }), 'warning');
  }

  /** Taste in einem Textfeld. Es sammelt mit, was seit der letzten Pause kam: Nur so lässt sich ein Scan von Getipptem trennen und zurücknehmen. */
  function typing(e, target, now) {
    const seen = starts.get(target);
    if (e.key.length === 1) {
      if (!seen || now - seen.at > 400) starts.set(target, { value: target.value, at: now, times: [now], text: e.key, printed: printed && { ...printed }, undo: records?.keep(target) ?? steps().find(s => s.control === target)?.keep?.() }); else { seen.at = now; seen.times.push(now); seen.text += e.key; }
      return;
    }
    if (e.key !== 'Enter' || target.matches('textarea')) return;
    e.preventDefault();
    starts.delete(target);
    const fresh = seen && now - seen.at <= 400 ? seen : null;
    const isFast = !!fresh && isScan(fresh.times);
    if (isFast) scannerSeen = true;
    const set = (value) => { target.value = value; target.dispatchEvent(new Event('input')); };
    const plain = withoutCode(target.value, seen?.value ?? '', options.printCode);
    const ofRecord = records?.keep(target);
    if (plain != null || (isFast && options.printCode && fresh.text.endsWith(options.printCode) && target.value !== fresh.text)) {
      const value = plain ?? fresh.value;
      const same = seen && value === seen.value;
      if (same && seen.undo) seen.undo(); else set(value);
      // Der Code selbst ist keine Eingabe; sonst wirkte er gleich danach ein zweites Mal.
      if (same && printed) printed = seen.printed;
      printByCode();
      return;
    }
    if (target === records?.input) { if (isFast) { set(''); scanned(fresh.text); } else records.find(); return; }
    const step = steps().find(s => s.control === target);
    // ein Barcode in einer Menge wäre schnell ein Auftrag über tausend Etiketten
    if (isFast && (step?.numeric || ofRecord)) { if (fresh.undo) fresh.undo(); else set(fresh.value); target.blur(); scanned(fresh.text); return; }
    // ein gescannter Wert ersetzt den alten, auch wenn das Feld nicht markiert war
    if (isFast && step?.whole && target.value !== fresh.text) set(fresh.text);
    if (ofRecord) { const more = records.after(target); if (more) more.focus(); else go.focus(); } else if (step) next(step.name);
  }

  function onKey(e) {
    // Eine festgehaltene Eingabetaste ist ein Druck, nicht viele; das gilt auch für Knöpfe und Dialoge.
    if (e.key === 'Enter' && e.repeat && !e.target.matches?.('textarea')) { e.preventDefault(); e.stopPropagation(); return; }
    if (e.isComposing || document.querySelector('dialog[open]')) return;
    const now = performance.now();
    const target = /** @type {HTMLInputElement} */ (e.target);
    if (e.ctrlKey || e.metaKey || e.altKey) return;
    if (!busy && !buffer && target.matches?.(isTyped)) { if (f.el.contains(target)) typing(e, target, now); return; }
    if (buffer && now - times.at(-1) > 400 && !busy) collected();
    if (e.key.length === 1) {
      if (!buffer && target.matches?.('select')) before = { target, value: target.value };
      if (busy || buffer || (e.key !== ' ' && !target.matches?.('select, input'))) e.preventDefault();
      if (e.key === ' ' && !buffer) return;
      buffer += e.key;
      times.push(now);
      return;
    }
    if (e.key !== 'Enter') return;
    const { text, fast } = collected();
    if (busy) { e.preventDefault(); if (text) queueScan(queue, text, options.printCode); return; }
    if (!fast) {
      const step = steps().find(s => s.control === target);
      if (step) { e.preventDefault(); next(step.name); }
      return;
    }
    e.preventDefault();
    if (before?.target === target) { target.value = before.value; target.dispatchEvent(new Event('change')); }
    before = null;
    scanned(text);
  }
  document.addEventListener('keydown', onKey, true);
  ctx.onDispose(() => document.removeEventListener('keydown', onKey, true));

  // ----- Absenden -----
  async function submit() {
    if (busy || !info.printers.length) return;
    // ein Doppelklick auf den Druckknopf ist ein Auftrag
    if (isRepeated(printed, Date.now(), 800)) return;
    busy = true;
    setBusy(go, true);
    replace(problem);
    result?.dispose(); // der Erfolg von eben gehört nicht neben einen neuen Fehler; der Auftrag steht weiter in der Liste
    replace(outcome);
    let clean = false;
    try {
      if (!await m.ready()) return;
      if (!m.form.getValues().ok) return;
      const picks = records?.values();
      if (records && !picks.length) { records.setError(t('webapps.recordRequired')); records.input.focus(); return; }
      if (!printers.get()) { printers.setError(t('common.required')); printers.focus(); return; }
      if (quantity && !quantity.check()) { quantity.input.focus(); return; }
      if (copies && !copies.check()) { copies.input.focus(); return; }
      const body = { template: templateId, printer: printers.get(), ...m.input(), records: picks ?? null, quantity: quantity?.get() ?? null, copies: copies?.get() ?? null };
      const running = { app: app.id, template: templateId, base: key, key: requestKey(key, body), done: false };
      keepRunning(running);
      const job = await api.post(url + '/print', body, { idempotencyKey: running.key });
      keepRunning({ ...running, done: true });
      key = newKey();
      result?.dispose();
      result = resultCard(ctx, app, job, () => jobs.load());
      lastResult = { app: app.id, job };
      replace(outcome, result.el);
      clean = true;
      if (station?.signOutAfterPrint && isLimited()) { leaveSoon(); return; }
      if (options.afterPrint === 'choose' && !alone) { ctx.navigate(runHref(app.id)); return; }
      if (options.afterPrint === 'keep') m.printed(body.values); else { m.reset(); quantity?.set(options.quantity); copies?.set(1); records?.clear(); }
      printed = { at: Date.now(), changed: false };
      jobs.load();
      refresh();
    } catch (e) {
      if (!isAbort(e)) refused(e);
      // Nur eine Antwort des Servers heißt sicher, dass nichts gedruckt wird; ohne sie bleibt offen, was nach dem Neuladen zu klären ist.
      if (e?.status >= 400 && e.status < 500) keepRunning(null);
    } finally {
      busy = false;
      setBusy(go, false);
    }
    if (clean) again();
    else if (queue.length) { toast(t('webapps.run.scansDropped', { count: queue.length }), 'warning'); queue.length = 0; }
    while (queue.length && !ctx.signal.aborted) await scanned(queue.shift());
  }
  /** Weiter mit dem nächsten Etikett. Mit dem Finger bliebe die Bildschirmtastatur im Weg; ein Scanner findet das erste leere Feld auch so. */
  function again() {
    const narrow = matchMedia('(max-width: 900px)').matches;
    if (!fine()) markTarget();
    else {
      const [first] = steps();
      if (records) records.input.focus({ preventScroll: narrow }); else if (first) focus(first, narrow); else go.focus({ preventScroll: narrow });
    }
    if (narrow) outcome.scrollIntoView({ block: 'nearest' });
  }
  function refused(e) {
    const fields = withLabels(e.fields, m.fields) || {};
    const own = {};
    const rest = [];
    for (const [k, list] of Object.entries(fields)) {
      const text = list.map(x => t(x.key, x.args)).join(' ');
      if (k.startsWith('values.')) own[k] = list; else if (k === 'printer') printers.setError(text); else if (k === 'quantity' && quantity) quantity.setError(text); else if (k === 'copies' && copies) copies.setError(text); else if (k === 'records' && records) records.setError(text); else rest.push(text);
    }
    rest.push(...m.form.setErrors({ fields: own }));
    if (e.key === 'webapps.recordsGone') records?.drop(e.args?.keys || []);
    // Die Tabelle hat sich seit der Wahl geändert: Die Maske zeigt den neuen Stand, gedruckt wird erst auf Wunsch.
    if (Object.values(e.fields || {}).flat().some(x => x.key === 'webapps.choiceChanged' || x.key === 'webapps.valueAmbiguous')) m.recheck().catch(x => { if (!isAbort(x)) console.warn(x); });
    replace(problem, !e.fields ? errorNotice(e) : rest.length ? notice('error', rest.join(' ')) : null);
    problem.scrollIntoView({ block: 'nearest' });
  }
  async function leaveSoon() {
    const box = dialog({ title: t('webapps.run.doneTitle'), icon: 'check', size: 'small', className: 'run-dialog', dismissable: false, body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('webapps.run.result', { count: lastResult.job.labels, printer: lastResult.job.printer })), h('p', { class: 'muted' }, t('webapps.run.doneText'))), actions: [{ label: 'webapps.run.stay', value: 'stay' }, { label: 'ui.user.signOut', kind: 'primary', submit: true, value: 'out' }] });
    const timer = setTimeout(() => box.close('out'), 5000);
    const v = await box.closed;
    clearTimeout(timer);
    if (v === 'out') { signOut(); return; }
    m.reset();
    quantity?.set(options.quantity);
    copies?.set(1);
    records?.clear();
    printed = { at: Date.now(), changed: false };
    again();
  }

  /** Neue Zählerstände und Zustände der Drucker; Eingaben bleiben. */
  async function refresh() {
    try {
      const fresh = await api.get(url + '/form', { query: { template: templateId }, signal: ctx.signal, background: true });
      m.counters(fresh);
      printers.update(fresh.printers);
      drawn = null;
      picture();
    } catch (e) { if (e?.key === 'webapps.notPublished' || e?.status === 404) failed(ctx, el, e, null); else if (!isAbort(e)) console.warn(e); }
  }
  const poll = setInterval(() => { if (!document.hidden && !busy) refresh(); }, 30_000);
  ctx.onDispose(() => clearInterval(poll));

  // ----- Aufbau -----
  const fromAddress = (query) => {
    const values = presets(query, info.fields);
    if (!Object.keys(values).length) return;
    touched();
    m.set(values).then(changed).catch(e => { if (!isAbort(e)) toast(e); });
    changed();
  };
  /** Nach dem Neuladen mitten im Druck: Ist der Auftrag angekommen? */
  async function recall() {
    try {
      const job = await findRunning(ctx, left);
      if (busy || printed) return; // inzwischen wurde weitergearbeitet
      if (job) { result = resultCard(ctx, app, job, () => jobs.load()); replace(outcome, h('p', { class: 'run-recalled' }, t('webapps.run.accepted')), result.el); jobs.load(); key = newKey(); } else if (!left.done) replace(outcome, notice('warning', t('webapps.run.notArrived')));
    } catch (e) { if (!isAbort(e)) console.warn(e); }
  }
  ctx.onQuery(fromAddress);
  const main = h('form', { class: 'run-main', novalidate: true, onsubmit: (e) => { e.preventDefault(); submit(); } },
    info.draft ? notice('warning', t('webapps.run.draftText')) : null,
    records ? h('section', { class: 'run-card' }, h('h2', { class: 'run-label' }, t('webapps.run.records')), records.el) : null,
    info.fields.length ? h('section', { class: 'run-card' }, m.form) : records ? null : h('section', { class: 'run-card' }, h('p', { class: 'muted' }, t('webapps.run.noFields'))),
    h('section', { class: 'run-card run-setup' }, info.printers.length ? printers.el : notice('warning', t('webapps.noPrinter')), quantity?.el, copies?.el),
    h('div', { class: 'run-actions' }, problem, go));
  replace(f.body, outcome, h('div', { class: 'run-columns' }, main, h('aside', { class: 'run-side' }, view ? h('section', { class: 'run-card run-preview' }, view, pager.el) : null, jobs.el)));
  replace(el, f.el);
  if (lastResult?.app === app.id && alone) { result = resultCard(ctx, app, lastResult.job); replace(outcome, result.el); } else if (left && !lastResult && left.template === templateId) recall();
  fromAddress(ctx.query);
  changed();
  if (fine()) again();
}

export default {
  id: 'webapps.run', route: '/drucken/:app?/:template?', bare: true,
  nav: { section: 'print', label: 'webapps.run.title', icon: 'tiles', order: 15, when: () => store.hasWebApps },
  async render(el, ctx) {
    ctx.title(t('webapps.run.title'));
    try {
      const start = await api.get(RUN, { signal: ctx.signal });
      const several = start.apps.length > 1;
      const id = ctx.params.app || (start.apps.length === 1 ? start.apps[0].id : null);
      if (!id) { drawApps(ctx, el, start.apps); return; }
      const app = await api.get(RUN + '/' + seg(id), { signal: ctx.signal });
      ctx.title(app.name);
      const template = ctx.params.template || (app.templates.length === 1 && !app.more && !app.blocked.length ? app.templates[0].id : null);
      if (template) await drawPrint(ctx, el, app, start, template, several); else drawTemplates(ctx, el, app, several);
    } catch (e) { failed(ctx, el, e, ctx.params.app ? '#/drucken' : null); }
  },
};

registerTile({
  id: 'webapps.mine', order: 7, size: 'wide',
  async render(el, ctx) {
    const { apps } = await api.get(RUN, { signal: ctx.signal, background: true });
    el.hidden = !apps.length;
    replace(el, h('div', { class: 'tile-head' }, h('h2', { class: 'card-title' }, t('webapps.run.title')), apps.length > 6 ? h('a', { href: '#/drucken' }, t('ui.common.showAll')) : null), h('div', { class: 'run-tiles run-tiles-small' }, apps.slice(0, 6).map(appTile)));
  },
});
