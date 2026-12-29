// SPDX-License-Identifier: MIT
// Adressen des Netzlaufwerks: Jedes Betriebssystem schreibt sie anders.

/** Die Betriebssysteme mit eigener Anleitung. */
export const SYSTEMS = ['windows', 'mac', 'linux'];

/** Pfad des Netzlaufwerks auf dem Server, wie in Hosting/WebDav.cs. */
const ROOT = 'dav';

/**
 * Das Betriebssystem dieses Rechners; ein Telefon oder Unbekanntes gilt als Windows, denn dort steht Plakette meistens.
 * @param {string} [agent]
 */
export function systemOf(agent = navigator.userAgent) {
  if (/Macintosh|Mac OS X/.test(agent) && !/iPhone|iPad/.test(agent)) return 'mac';
  return /Linux|X11|CrOS/.test(agent) && !/Android/.test(agent) ? 'linux' : 'windows';
}

const encoded = (path) => path.split('/').map(encodeURIComponent).join('/');

/**
 * Adresse zum Verbinden des Laufwerks.
 * @param {string} system
 * @param {{protocol: string, host: string}} [at] Adresse des Servers
 */
export function driveAddress(system, at = location) {
  return system === 'linux' ? linux(at) : `${at.protocol}//${at.host}/${ROOT}`;
}

const linux = (at, scheme = 'dav') => `${scheme}${at.protocol === 'https:' ? 's' : ''}://${at.host}/${ROOT}/`;

/** Dieselbe Adresse in der Schreibweise von KDE. */
export const kdeAddress = (at = location) => linux(at, 'webdav');

/**
 * Adresse einer Datei, wie ein Programm sie beim Öffnen annimmt.
 * @param {string} system
 * @param {string} path Pfad in der Ablage, mit Schrägstrichen
 * @param {{protocol: string, hostname: string, port: string, host: string}} [at]
 */
export function fileAddress(system, path, at = location) {
  if (system === 'mac') return `/Volumes/${ROOT}/${path}`;
  if (system === 'linux') return linux(at) + encoded(path);
  // Die Netzwerkadresse gilt auch, wenn dem Laufwerk kein Buchstabe zugewiesen ist.
  return '\\\\' + at.hostname + (at.protocol === 'https:' ? '@SSL' : '') + (at.port ? '@' + at.port : '') + `\\DavWWWRoot\\${ROOT}\\` + path.replaceAll('/', '\\');
}
