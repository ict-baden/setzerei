// SPDX-License-Identifier: MIT
// Verweis, mit dem der Browser eine Vorlage in Plakette öffnet. Er nennt nur Server und Datei; anmelden und prüfen muss sich das Programm selbst.

/** So lange hat das Programm Zeit, nach vorn zu kommen, bevor die Hilfe erscheint. */
const WAIT = 2000;

/** Rechner, zu denen Plakette auch unverschlüsselt spricht: nur der eigene. */
const OWN = /^(localhost|127(\.\d{1,3}){3}|\[::1\])$/;

/**
 * Verweis auf eine Datei oder null, wenn Plakette diesen Server nicht annimmt, weil er unverschlüsselt ist.
 * @param {string} server öffentliche Adresse des Servers
 * @param {string} id Kennung der Datei
 */
export function plaketteLink(server, id) {
  let at;
  try { at = new URL(server); } catch { return null; }
  if (at.protocol !== 'https:' && !(at.protocol === 'http:' && OWN.test(at.hostname))) return null;
  return 'plakette:open?server=' + encodeURIComponent(at.origin + at.pathname.replace(/\/+$/, '')) + '&file=' + encodeURIComponent(id);
}

/**
 * Übergibt den Verweis dem Betriebssystem. Ob ein Programm ihn annimmt, verrät der Browser nicht; verliert die Seite den Fokus, hat er
 * nachgefragt oder das Programm ist da.
 * @param {string} link
 * @param {number} [wait] Millisekunden
 * @returns {Promise<boolean>} hat sich etwas geöffnet?
 */
export function launch(link, wait = WAIT) {
  return new Promise((done) => {
    const finish = (opened) => {
      clearTimeout(timer);
      removeEventListener('blur', left);
      document.removeEventListener('visibilitychange', hidden);
      done(opened);
    };
    const left = () => finish(true);
    const hidden = () => { if (document.hidden) finish(true); };
    const timer = setTimeout(() => finish(false), wait);
    addEventListener('blur', left);
    document.addEventListener('visibilitychange', hidden);
    const a = document.createElement('a');
    a.href = link;
    a.hidden = true;
    document.body.append(a);
    a.click();
    a.remove();
  });
}
