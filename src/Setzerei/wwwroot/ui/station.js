// SPDX-License-Identifier: MIT
// Arbeitsplatz: Anmeldung am gemeinsamen Gerät mit Kurzcode, Ausweis oder Kennwort, Einrichten eines Geräts, Einmal-Links aus anderen Programmen.

import { fmt, getLanguage, has, onLangChange, t } from './i18n.js';
import { icon } from './icons.js';
import { api, isAbort } from './api.js';
import { hashFor, parseHash } from './util.js';
import { h, replace } from './kit/dom.js';
import { button, errorNotice, notice, setBusy } from './kit/controls.js';
import { form } from './kit/form.js';
import { gate, signIn, signInForm, windowTitle } from './session.js';

/** Ein angefangener Code verschwindet nach dieser Zeit: Der Nächste soll nicht weitertippen, wo jemand aufgehört hat. */
const FORGET_AFTER = 20_000;

/** Wer nach der Anmeldung am Gerät angemeldet ist. */
const whoIsHere = async () => (await api.get('/session', { reLogin: false, background: true })).me;

/**
 * Löst einen Einmal-Link ein, wenn einer in der Adresse steht, und nimmt ihn heraus; andere Angaben bleiben.
 * @returns {Promise<string|null>} Schlüssel der Meldung, wenn er nicht mehr gilt
 */
export async function followLink() {
  const { path, query: { link, ...query } } = parseHash(location.hash);
  if (!link) return null;
  history.replaceState(null, '', hashFor(path, query));
  try { await api.post('/webapps/hand-over/redeem', { key: link }, { reLogin: false }); return null; } catch (e) { return e.key || 'ui.err.unexpected'; }
}

/**
 * Anmeldung an diesem Gerät: am Arbeitsplatz mit Kurzcode oder Ausweis, sonst die gewöhnliche.
 * @param {HTMLElement} root
 * @param {{errorKey?: string|null}} [o]
 * @returns {Promise<object>} der angemeldete Benutzer
 */
export async function signInHere(root, o = {}) {
  const info = await api.get('/webapps/station', { reLogin: false, background: true }).catch(() => null);
  if (!info?.paired || !(info.codeSignIn || info.passwordSignIn)) return signIn(root, o);
  // eine gescheiterte Anmeldung über einen Dienst führt zurück zu dem Weg, auf dem sie begann
  return o.errorKey && info.managementSignIn ? management(root, info, o.errorKey) : stationSignIn(root, info, o.errorKey);
}

/** Anmeldung an der Verwaltung an einem gemeinsamen Gerät: Wer mit allen Rechten arbeitet, soll vorher wissen, dass der Nächste sie nicht erben darf. */
function management(root, info, errorKey) {
  return new Promise((resolve) => {
    signIn(root, { errorKey, hint: t('webapps.station.managementHint', { time: fmt.duration(info.idleSeconds * 1000) }), back: () => resolve(stationSignIn(root, info)) }).then(resolve);
  });
}

function stationSignIn(root, info, errorKey) {
  return new Promise((resolve) => {
    let byPassword = !info.codeSignIn;
    let stop = () => {};
    const off = onLangChange(() => draw());
    const done = (me) => { stop(); off(); resolve(me); };
    const send = async (values) => { await api.post('/webapps/station/session', values, { reLogin: false }); return whoIsHere(); };
    function draw() {
      stop();
      windowTitle(info.title || info.name);
      const part = byPassword ? passwordPart(send, done) : codePart(send, done);
      ({ stop } = part);
      gate(root, h('div', { class: 'stack station-gate' },
        h('div', {}, h('h1', { class: 'gate-title' }, info.title || t('webapps.station.welcome')), h('p', { class: 'muted station-name' }, icon('monitor', { size: 15 }), info.name)),
        errorKey ? notice('error', t(has(errorKey) ? errorKey : 'security.externalSignInFailed')) : null, part.el,
        info.notice ? h('p', { class: 'station-notice' }, info.notice) : null,
        h('div', { class: 'station-ways' },
          info.codeSignIn && info.passwordSignIn ? button({ label: byPassword ? 'webapps.station.useCode' : 'webapps.station.usePassword', icon: byPassword ? 'keyboard' : 'user', kind: 'quiet', onClick: () => { byPassword = !byPassword; draw(); } }) : null,
          info.managementSignIn ? button({ label: 'webapps.station.otherSignIn', kind: 'ghost', size: 'small', onClick: () => { stop(); off(); resolve(management(root, info)); } }) : null)));
      part.focus();
    }
    draw();
  });
}

function passwordPart(send, done) {
  const f = signInForm({ send, provider: '' });
  const go = button({ label: 'ui.login.signIn', kind: 'primary', size: 'large', type: 'submit', className: 'btn-block' });
  const el = h('form', { class: 'stack', novalidate: true }, f.error, f.fields || h('p', { class: 'muted' }, t('webapps.station.noPassword')), f.fields ? go : null);
  el.addEventListener('submit', async (e) => {
    e.preventDefault();
    setBusy(go, true);
    const me = await f.submit();
    setBusy(go, false);
    if (me) done(me);
  });
  return { el, stop() {}, focus: () => f.fields?.input('userName').focus() };
}

/** Zu viele falsche Eingaben: wann es weitergeht, und wie es sofort geht. */
const locked = ({ until, password }) => {
  const today = new Date(until).toDateString() === new Date().toDateString();
  return notice('warning', t('webapps.station.lockedUntil', { time: today ? fmt.time(until) : fmt.dateTimeShort(until) }) + ' ' + t(password ? 'webapps.station.lockedPassword' : 'webapps.station.lockedHelp'));
};

/** Kurzcode über Zahlenfeld oder Tastatur, Ausweis über den Scanner: Beides endet mit der Eingabetaste. */
function codePart(send, done) {
  const error = h('div', { 'aria-live': 'assertive' });
  // inputmode none: Das Zahlenfeld darunter ersetzt die Bildschirmtastatur
  const input = /** @type {HTMLInputElement} */ (h('input', { type: 'password', class: 'input station-code', inputmode: 'none', autocomplete: 'off', maxlength: '200', 'aria-label': t('webapps.station.code') }));
  const go = button({ label: 'ui.login.signIn', icon: 'login', kind: 'primary', size: 'large', type: 'submit', className: 'btn-block station-go' });
  let busy = false;
  let forget = null;
  const touched = () => { clearTimeout(forget); forget = setTimeout(() => { input.value = ''; }, FORGET_AFTER); };
  const type = (text) => { input.value += text; replace(error); touched(); input.focus({ preventScroll: true }); };
  const key = (text) => h('button', { type: 'button', class: 'btn keypad-key', onclick: () => type(text) }, text);
  const tool = (ic, title, run) => button({ icon: ic, title, className: 'keypad-key', onClick: () => { run(); touched(); input.focus({ preventScroll: true }); } });
  const el = h('form', { class: 'stack', novalidate: true }, h('p', { class: 'station-hint' }, t('webapps.station.codeHint')), error, input,
    h('div', { class: 'keypad', role: 'group', 'aria-label': t('webapps.station.keypad') }, ['1', '2', '3', '4', '5', '6', '7', '8', '9'].map(key), tool('close', 'webapps.station.clear', () => { input.value = ''; }), key('0'), tool('arrowLeft', 'webapps.station.back', () => { input.value = input.value.slice(0, -1); })), go);
  input.addEventListener('input', () => { replace(error); touched(); });
  el.addEventListener('submit', async (e) => {
    e.preventDefault();
    const code = input.value;
    if (busy || !code.trim()) { input.focus(); return; }
    busy = true;
    input.value = '';
    setBusy(go, true);
    try { done(await send({ code })); } catch (x) { if (!isAbort(x)) replace(error, x.key === 'webapps.codesLocked' ? locked(x.args) : errorNotice(x)); } finally { busy = false; setBusy(go, false); input.focus({ preventScroll: true }); }
  });
  // ein Ausweis zählt auch, wenn gerade nichts den Fokus hat
  const anywhere = (e) => {
    if (e.defaultPrevented || e.ctrlKey || e.altKey || e.metaKey || e.key.length !== 1 || e.target.matches?.('input, select, textarea')) return;
    if (e.key === ' ' && e.target.matches?.('button, a')) return;
    input.focus({ preventScroll: true });
  };
  document.addEventListener('keydown', anywhere);
  return { el, stop: () => { clearTimeout(forget); document.removeEventListener('keydown', anywhere); }, focus: () => input.focus() };
}

/**
 * Macht dieses Gerät mit dem Code aus der Verwaltung zum Arbeitsplatz. Danach ist hier niemand mehr angemeldet.
 * @param {HTMLElement} root
 * @param {string} [code] schon aus der Adresse bekannt
 */
export function pairStation(root, code) {
  return new Promise((resolve) => {
    let fields = null;
    const off = onLangChange(() => draw());
    const end = (path) => { off(); history.replaceState(null, '', path); resolve(null); };
    function draw() {
      windowTitle(t('webapps.station.pairTitle'));
      const error = h('div', { 'aria-live': 'assertive' });
      const next = form({ fields: [{ name: 'code', type: 'text', mono: true, label: 'webapps.station.pairCode', maxLength: 20, default: code || '' }] });
      if (fields) next.setRaw(fields.raw());
      fields = next;
      fields.input('code').classList.add('input-code');
      const go = button({ label: 'webapps.station.pair', icon: 'monitor', kind: 'primary', size: 'large', type: 'submit', className: 'btn-block' });
      const el = h('form', { class: 'stack', novalidate: true, lang: getLanguage() }, h('h1', { class: 'gate-title' }, t('webapps.station.pairTitle')), h('p', { class: 'muted' }, t('webapps.station.pairIntro')), error, fields, go,
        button({ label: 'ui.common.cancel', kind: 'ghost', onClick: () => end('#/') }));
      el.addEventListener('submit', async (e) => {
        e.preventDefault();
        const v = fields.getValues();
        if (!v.ok) return;
        setBusy(go, true);
        try {
          await api.post('/webapps/station/pair', v.values, { reLogin: false });
          await api.del('/session', { reLogin: false }).catch(() => {}); // wer das Gerät eingerichtet hat, lässt es nicht mit seinen Rechten stehen
          end('#/drucken');
        } catch (x) { replace(error, errorNotice(x)); } finally { setBusy(go, false); }
      });
      gate(root, el);
      fields.focusFirst();
    }
    draw();
  });
}
