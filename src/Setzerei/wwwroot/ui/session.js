// SPDX-License-Identifier: MIT
// Anmeldung, erneute Anmeldung über der offenen Seite, Pflicht zur Kennwortänderung, Abmelden, Sprache und Design des Browsers.

import { LANGUAGES, fmt, getLanguage, has, loadLanguage, onLangChange, resolveLanguage, t } from './i18n.js';
import { appIcon, icon } from './icons.js';
import { api, isAbort, setSignedOutHandler } from './api.js';
import { live } from './live.js';
import { isShared, setMe, store } from './store.js';
import { h, replace } from './kit/dom.js';
import { button, errorNotice, notice, setBusy } from './kit/controls.js';
import { dialog, toast } from './kit/dialog.js';
import { form } from './kit/form.js';
import { passwordRules } from './kit/password.js';

// ---------- Sprache und Design dieses Browsers ----------

function remember(key, value) {
  try { if (value) localStorage.setItem('setzerei.' + key, value); else localStorage.removeItem('setzerei.' + key); } catch { /* Speicher gesperrt */ }
}

function recall(key) {
  try { return localStorage.getItem('setzerei.' + key); } catch { return null; }
}

/** Zuletzt gewählte Sprache dieses Browsers oder null. */
export function savedLanguage() {
  return recall('language');
}

/** Zuletzt geladene Sprache. Anfangs keine, auch nicht Englisch. */
let loaded = null;

/** Schaltet die Sprache um und merkt sie sich für die Anmeldeseite; keep false: nur für jetzt, an einem gemeinsamen Gerät. */
export async function applyLanguage(language, keep = true) {
  if (keep) remember('language', language);
  if (language !== loaded) { await loadLanguage(language); loaded = language; }
  document.documentElement.lang = language;
}

/** Sprache nach einer Änderung am Konto; ohne feste Sprache gilt wieder die des Browsers. */
export function applyAccountLanguage(me) {
  return applyLanguage(me.language || resolveLanguage([...navigator.languages, store.info?.defaultLanguage].filter(Boolean)));
}

/** Setzt das Design: system, light oder dark. keep false: nur für jetzt. */
export function applyTheme(theme, keep = true) {
  const fixed = theme === 'light' || theme === 'dark' ? theme : null;
  if (keep) remember('theme', fixed);
  if (fixed) document.documentElement.dataset.theme = fixed; else delete document.documentElement.dataset.theme;
}

/** Auswahl der Sprache für Seiten ohne Anmeldung. */
export function languageSelect() {
  const el = /** @type {HTMLSelectElement} */ (h('select', { class: 'input input-lang', 'aria-label': t('ui.common.language') }, LANGUAGES.map(l => h('option', { value: l, lang: l }, fmt.languageName(l)))));
  el.value = getLanguage();
  el.addEventListener('change', () => applyLanguage(el.value).catch(e => toast(e)));
  return el;
}

/** Rahmen für Seiten ohne Seitenleiste (Anmeldung, Einrichtung). */
export function gate(root, content, o = {}) {
  const env = store.info?.environment;
  const main = h('main', { class: ['gate-card', o.wide && 'gate-wide'], id: 'main', tabindex: '-1' }, content);
  const marked = isMarked(env) && !store.info.setupRequired;
  replace(root, h('div', { class: ['gate', marked && 'has-env'], style: marked ? { '--env': environmentColor(env) || 'transparent' } : undefined },
    h('header', { class: 'gate-head' }, appIcon(40), h('div', { class: 'grow' }, h('strong', { class: 'gate-name' }, store.info?.product || 'Setzerei'),
      o.name !== false && store.info?.instanceName && store.info.instanceName !== store.info.product ? h('div', { class: 'muted' }, store.info.instanceName) : null),
    marked ? environmentBadge(env) : null, languageSelect()),
    store.info?.insecureTransport ? notice('error', t('operations.notice.insecure')) : null, main));
  return main;
}

/** Farbe je Zweck, solange der Verwalter keine wählt: Ohne Farbe übersieht man leicht, auf welchem Server man arbeitet. */
const ENV_COLORS = { test: '#c77700', development: '#7c3aed', other: '#0b7285' };

/** Die Umgebung verlangt ein Kennzeichen: alles außer einem Produktivbetrieb ohne eigenen Namen. */
export const isMarked = (env) => !!env && !!(env.name || env.kind !== 'production');

/** Farbe der Umgebung oder null. */
export const environmentColor = (env) => env?.color || ENV_COLORS[env?.kind] || null;

/** Name der Umgebung. */
export const environmentName = (env) => env.name || t('settings.operations.general.environmentKind.' + env.kind);

/** Kennzeichen der Umgebung (Test, Entwicklung …) in ihrer Farbe. */
export function environmentBadge(env) {
  const color = environmentColor(env);
  return h('span', { class: ['badge', 'badge-env'], style: color ? { '--env': color } : undefined }, environmentName(env));
}

let title = '';
/** Titel im Browserfenster; das Kennzeichen steht vorn, damit es auch im schmalen Reiter zu sehen ist. */
export function windowTitle(text) {
  title = text;
  const env = store.info?.environment;
  document.title = (isMarked(env) && !store.info.setupRequired ? '[' + environmentName(env) + '] ' : '') + text + ' – ' + (store.info?.instanceName || 'Setzerei');
}

/** Derselbe Titel mit dem neuen Namen oder der neuen Umgebung des Servers. */
export const refreshTitle = () => windowTitle(title);

// ---------- Anmelden ----------

const PLACE = 'setzerei.place';

/** Merkt sich vor dem Weg über einen Anmeldedienst, wohin die Person wollte. */
function keepPlace() {
  try { sessionStorage.setItem(PLACE, location.hash); } catch { /* Speicher gesperrt: dann geht es auf der Übersicht weiter */ }
}

/** Nach der Rückkehr von einem Anmeldedienst: die gemerkte Seite, einmal. */
export function returnToPlace() {
  try {
    const place = sessionStorage.getItem(PLACE);
    sessionStorage.removeItem(PLACE);
    if (place?.startsWith('#/') && ['', '#', '#/'].includes(location.hash)) history.replaceState(null, '', place);
  } catch { /* Speicher gesperrt */ }
}

/**
 * Formular mit Name und Kennwort.
 * @param {{error?: Node|null, userName?: string, provider?: string, send?: (values: object) => Promise<object>}} o send: meldet an und liefert
 *   den Benutzer; ohne Angabe die gewöhnliche Anmeldung
 */
export function signInForm(o) {
  const login = store.info?.login || { local: true, providers: [] };
  const direct = [...(login.local ? [{ value: '', text: t('security.source.local') }] : []), ...login.providers.filter(p => p.kind === 'password').map(p => ({ value: p.id, text: p.name }))];
  const redirects = o.userName ? [] : login.providers.filter(p => p.kind === 'redirect');
  const error = h('div', { 'aria-live': 'assertive' }, o.error || null);
  const fields = direct.length ? form({
    fields: [
      { name: 'userName', type: 'text', label: 'ui.login.userName', autocomplete: 'username', default: o.userName || '', locked: !!o.userName, lockedHint: 'ui.login.sameUser' },
      { name: 'password', type: 'password', label: 'ui.login.password', autocomplete: 'current-password' },
      direct.length > 1 ? { name: 'provider', type: 'select', label: 'ui.login.provider', options: direct, default: direct.find(d => d.value === (o.provider ?? recall('provider')))?.value ?? direct[0].value } : null,
    ],
  }) : null;
  async function submit() {
    replace(error);
    const v = fields.getValues();
    if (!v.ok) return null;
    try {
      const send = o.send || ((values) => api.post('/session', values, { reLogin: false }));
      const me = await send({ userName: v.values.userName, password: v.values.password, provider: v.values.provider || null });
      if (direct.length > 1) remember('provider', v.values.provider);
      return me;
    } catch (e) {
      if (isAbort(e)) return null;
      replace(error, errorNotice(e));
      fields.setValues({ password: '' });
      fields.input('password').focus();
      return null;
    }
  }
  return { error, fields, redirects, submit };
}

/**
 * Anmeldeseite. Endet mit dem angemeldeten Benutzer.
 * @param {HTMLElement} root
 * @param {{errorKey?: string|null, back?: () => void, hint?: string}} [o] errorKey: Grund, aus dem man (wieder) hier ist, etwa eine gescheiterte
 *   Anmeldung über einen Dienst; back: zurück zur Anmeldung am Arbeitsplatz; hint: was man vorher wissen muss
 * @returns {Promise<object>}
 */
export function signIn(root, o = {}) {
  windowTitle(t('ui.login.title'));
  return new Promise((resolve) => {
    /** Das Formular; Eingaben überstehen einen Sprachwechsel. */
    let fields = null;
    const draw = () => {
      const known = o.errorKey && has(o.errorKey);
      const f = signInForm({ error: o.errorKey ? notice('error', t(known ? o.errorKey : 'security.externalSignInFailed')) : null });
      const go = button({ label: 'ui.login.signIn', kind: 'primary', size: 'large', type: 'submit', className: 'btn-block' });
      const el = h('form', { class: 'stack', novalidate: true }, h('h1', { class: 'gate-title' }, t('ui.login.title')), o.hint ? notice('warning', o.hint) : null, f.error, f.fields, f.fields ? go : null,
        f.redirects.length ? h('div', { class: 'stack' }, f.fields ? h('div', { class: 'or' }, t('ui.login.or')) : null,
          f.redirects.map(p => h('a', { class: 'btn btn-large btn-block', href: p.startUrl, onclick: keepPlace }, icon('login'), h('span', {}, t('ui.login.with', { name: p.name }))))) : null,
        o.back ? button({ label: 'webapps.station.backToSignIn', icon: 'arrowLeft', kind: 'ghost', onClick: () => { off(); o.back(); } }) : null);
      el.addEventListener('submit', async (e) => {
        e.preventDefault();
        setBusy(go, true);
        const me = await f.submit();
        setBusy(go, false);
        if (me) { off(); resolve(me); }
      });
      if (fields) f.fields?.setRaw(fields.raw());
      ({ fields } = f);
      gate(root, el);
      fields?.input(fields.raw().userName ? 'password' : 'userName')?.focus();
    };
    const off = onLangChange(draw);
    draw();
  });
}

/** Fragt bei abgelaufener Sitzung die Anmeldung über der offenen Seite ab. true, wenn derselbe Benutzer wieder da ist. */
async function signInAgain() {
  const before = store.me;
  if (!before) return false;
  live.stop();
  const f = signInForm({ userName: before.userName, provider: before.source === 'local' ? '' : before.source });
  const external = !f.fields || before.source !== 'local' && !store.info.login.providers.some(p => p.id === before.source && p.kind === 'password');
  const r = await dialog({
    title: t('ui.login.again'), icon: 'lock', size: 'small',
    body: external ? h('p', { class: 'dlg-text' }, t('ui.login.againExternal')) : h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('ui.login.againText')), f.error, f.fields),
    actions: [{ label: 'ui.login.leave', value: null }, external ? { label: 'ui.login.reload', kind: 'primary', submit: true, value: null } : { label: 'ui.login.signIn', kind: 'primary', submit: true, onClick: async () => await f.submit() || false }],
    dismissable: false, initialFocus: external ? undefined : f.fields.input('password'),
  }).closed;
  if (!r) { leave(); return false; }
  setMe(r);
  if (r.passwordChangeRequired) location.reload();
  live.start();
  return true;
}

/** Verlässt die Seite nach dem Ende der Sitzung; die Adresse bleibt, damit man nach der Anmeldung dort weitermacht. */
function leave() {
  setMe(null);
  window.dispatchEvent(new Event('setzerei:leave'));
  location.reload();
}

/** Meldet die Behandlung abgelaufener Sitzungen an. */
export function watchSession() {
  let running = null;
  const again = () => (running ??= signInAgain().finally(() => { running = null; }));
  setSignedOutHandler(again);
  // der Ereignisstrom endet mit der Sitzung: gleich nachsehen, statt erst bei der nächsten Aktion
  live.onSessionEnd(async () => {
    const s = await api.get('/session', { reLogin: false, background: true }).catch(() => null);
    if (s && !s.authenticated) again(); else live.start();
  });
}

/** Abmelden. */
export async function signOut() {
  live.stop();
  let elsewhere = null;
  try {
    elsewhere = (await api.del('/session', { reLogin: false }))?.signOutUrl;
  } catch (e) {
    if (e?.status !== 401) { toast(e); live.start(); return; }
  }
  window.dispatchEvent(new Event('setzerei:leave'));
  history.replaceState(null, '', '#/');
  // Der Anbieter meldet auch bei sich ab und schickt danach hierher zurück.
  if (elsewhere && /^https?:\/\//i.test(elsewhere)) location.assign(elsewhere); else location.reload();
}

// ---------- Gemeinsames Gerät ----------

let idleText = '';

/** Anzeige der Zeit bis zur Abmeldung für den Kopf einer Seite; null, wenn das Gerät kein gemeinsames ist. */
export function idleTime() {
  return isShared() ? h('span', { class: 'run-idle muted', 'data-idle': '', title: t('webapps.station.sharedHint') }, idleText) : null;
}

/**
 * Meldet an einem gemeinsamen Gerät ab, wenn niemand mehr da ist, und fragt kurz vorher nach; auch wer dort die Verwaltung benutzt. Tätigkeit auf der
 * Seite hält die Sitzung am Server wach.
 */
export function watchIdle() {
  if (!isShared()) return;
  const total = store.me.session.idleSeconds * 1000;
  const warn = Math.min(20_000, total / 3);
  let last = Date.now();
  let contact = Date.now();
  let box = null;
  const active = () => { if (!box) last = Date.now(); };
  const text = h('p', { class: 'dlg-text', role: 'timer' });
  for (const e of ['pointerdown', 'keydown', 'wheel', 'touchmove']) window.addEventListener(e, active, { capture: true, passive: true });
  const timer = setInterval(() => {
    const now = Date.now();
    if (last > contact && now - contact > total / 4 + 200) { contact = now; api.get('/session', { reLogin: false }).catch(e => { if (!isAbort(e)) console.warn(e); }); }
    const left = Math.ceil((last + total - now) / 1000);
    if (left <= 0) { clearInterval(timer); signOut(); return; }
    idleText = t('webapps.station.idleLeft', { time: `${Math.floor(left / 60)}:${String(left % 60).padStart(2, '0')}` });
    for (const el of document.querySelectorAll('[data-idle]')) el.textContent = idleText;
    if (left * 1000 > warn) return;
    text.textContent = t('webapps.run.idleText', { count: left });
    if (box) return;
    box = dialog({ title: t('webapps.run.idleTitle'), icon: 'clock', size: 'small', body: text, dismissable: false, className: 'run-dialog', actions: [{ label: 'ui.user.signOut', value: 'out' }, { label: 'webapps.run.stay', kind: 'primary', submit: true, value: 'stay' }] });
    box.closed.then((v) => { box = null; last = Date.now(); if (v === 'out') signOut(); });
  }, 1000);
}

// ---------- Kennwort ----------

/**
 * Formular „Kennwort ändern“ mit den Regeln des Servers.
 * @param {{policy: object, onDone: (me: object) => void, onSignedOut?: () => void, submitLabel?: string}} o onSignedOut: Die Sitzung ist
 *   zu Ende, und es gibt keine Seite, über der man sich neu anmelden könnte
 * @returns {HTMLElement & {isDirty: () => boolean, raw: () => object, setRaw: (v: object) => void}}
 */
export function passwordForm(o) {
  const rules = passwordRules(o.policy);
  const error = h('div', { 'aria-live': 'assertive' });
  const f = form({
    fields: [
      { name: 'currentPassword', type: 'password', label: 'ui.password.current', autocomplete: 'current-password' },
      { name: 'newPassword', type: 'password', label: 'ui.password.new', autocomplete: 'new-password' },
      { name: 'repeat', type: 'password', label: 'ui.password.repeat', autocomplete: 'new-password', validate: (v, all) => (v === all.newPassword ? null : 'ui.password.mismatch') },
    ],
    onChange: (_, v) => rules.update(v.newPassword, store.me?.userName),
  });
  const go = button({ label: o.submitLabel || 'ui.password.change', kind: 'primary', type: 'submit' });
  const el = /** @type {any} */ (h('form', { class: 'stack', novalidate: true }, h('input', { type: 'text', class: 'sr-only', autocomplete: 'username', value: store.me?.userName || '', tabindex: '-1', 'aria-hidden': 'true', readonly: true }), error, f, rules, h('div', { class: 'row' }, go)));
  el.isDirty = f.isDirty;
  el.raw = f.raw;
  el.setRaw = (v) => { f.setRaw(v); rules.update(v.newPassword, store.me?.userName); };
  f.input('newPassword').closest('.field').after(rules);
  el.addEventListener('submit', async (e) => {
    e.preventDefault();
    replace(error);
    const v = f.getValues();
    if (!v.ok) return;
    setBusy(go, true);
    try {
      const me = await api.put('/me/password', { currentPassword: v.values.currentPassword, newPassword: v.values.newPassword });
      f.reset();
      rules.update('');
      o.onDone(me);
    } catch (err) {
      if (err?.status === 401 && o.onSignedOut) { o.onSignedOut(); return; }
      const rest = f.setErrors(err);
      if (!err.fields || rest.length) replace(error, errorNotice(rest.length ? rest.join(' ') : err));
    } finally {
      setBusy(go, false);
    }
  });
  return el;
}

/**
 * Seite „Kennwort ändern“, solange der Server nichts anderes erlaubt.
 * @param {HTMLElement} root
 * @returns {Promise<object|null>} der Benutzer danach; null, wenn die Sitzung vorher endet
 */
export async function forcePassword(root) {
  let policy;
  try { policy = await api.get('/password-policy'); } catch (e) { if (e?.status === 401) return null; throw e; }
  return new Promise((resolve) => {
    /** Das Formular; Eingaben überstehen einen Sprachwechsel. */
    let fields = null;
    const end = (me) => { off(); resolve(me); };
    const draw = () => {
      const next = passwordForm({ policy, onDone: end, onSignedOut: () => end(null) });
      if (fields) next.setRaw(fields.raw());
      fields = next;
      windowTitle(t('ui.password.title'));
      gate(root, h('div', { class: 'stack' }, h('h1', { class: 'gate-title' }, t('ui.password.title')), h('p', { class: 'muted' }, t('ui.password.forced')),
        fields, button({ label: 'ui.user.signOut', icon: 'logout', kind: 'ghost', onClick: signOut })));
      root.querySelector('input[type=password]')?.focus();
    };
    const off = onLangChange(draw);
    draw();
  });
}
