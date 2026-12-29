// SPDX-License-Identifier: MIT
// Baut einen Server, dessen Beispieldaten englisch sind – nur für englische Bilder und Videos. Die Demo selbst bleibt, wie sie ist.
//
//   node tools/screenshots/english-demo.mjs <ordner>
//
// Kopiert die Quellen nach <ordner>, ersetzt in den Beispieldaten (*Demo.cs) die Texte nach demo-en.txt und baut dort. Die letzte Zeile nennt die
// setzerei.dll; sie gehört in SETZEREI_DLL.

import { spawnSync } from 'node:child_process';
import { cpSync, globSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { basename, dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = dirname(fileURLToPath(import.meta.url));
const ROOT = join(HERE, '..', '..');

/** Ersetzt ganze Wörter und Wendungen, längere zuerst; Kommentare bleiben. */
export function translator(list) {
  const pairs = list.split(/\r?\n/).filter(l => l && !l.startsWith('#')).map(l => l.split(' = ')).sort((a, b) => b[0].length - a[0].length);
  const map = new Map(pairs);
  const quoted = pairs.map(([de]) => de.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|');
  const words = new RegExp(`(?<![\\p{L}\\p{N}_-])(?:${quoted})(?![\\p{L}\\p{N}_])`, 'gu');
  return text => text.split('\n').map(line => /^\s*\/\//.test(line) ? line : line.replace(words, m => map.get(m))).join('\n');
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  if (!process.argv[2]) { console.error('Aufruf: node tools/screenshots/english-demo.mjs <ordner>'); process.exit(2); }
  const target = resolve(process.argv[2]);
  mkdirSync(target, { recursive: true });
  const skip = new Set(['bin', 'obj', 'node_modules', '.git', 'tests', 'docs', 'installer']);
  for (const entry of ['src', 'external', 'docs', 'Directory.Build.props', 'global.json', 'LICENSE', 'THIRD-PARTY-NOTICES.txt']) {
    cpSync(join(ROOT, entry), join(target, entry), { recursive: true, force: true, filter: path => path === join(ROOT, entry) || !skip.has(basename(path)) });
  }
  const translate = translator(readFileSync(join(HERE, 'demo-en.txt'), 'utf8'));
  for (const file of globSync('src/Setzerei.Core/**/*Demo.cs', { cwd: target })) {
    const path = join(target, file);
    writeFileSync(path, translate(readFileSync(path, 'utf8')));
  }
  const built = spawnSync('dotnet', ['build', join(target, 'src/Setzerei/Setzerei.csproj'), '-c', 'Release', '-v', 'q', '--nologo'], { stdio: 'inherit' });
  if (built.status) process.exit(built.status);
  console.log(join(target, 'src/Setzerei/bin/Release/net10.0/setzerei.dll'));
}
