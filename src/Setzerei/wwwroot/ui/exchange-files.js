// SPDX-License-Identifier: MIT
// Dateien für eine Übernahme zurechtlegen; ohne Oberfläche, damit es sich prüfen lässt.

const INDEX = '.setzerei/archiv.json';

/**
 * Ein entpacktes Archiv bringt den Namen seines Ordners mit; im Verzeichnis steht er nicht. Nimmt ihn weg und nennt das Verzeichnis.
 * @param {{file: File, path: string}[]} files
 */
export function asArchive(files) {
  const own = files.find(x => x.path === INDEX);
  if (own) return own;
  const index = files.find(x => x.path.endsWith('/' + INDEX));
  const top = index?.path.slice(0, -INDEX.length);
  if (!top || top.indexOf('/') !== top.length - 1 || !files.every(x => x.path.startsWith(top))) return null;
  for (const x of files) x.path = x.path.slice(top.length);
  return index;
}
