// SPDX-License-Identifier: MIT
// Anmeldestellen für Module: Kacheln der Übersicht, Abschnitte der Einstellungen, Suchquellen und Befehle.
// Ein Modul ruft sie beim Laden seiner Seitendatei auf (ui/pages/<modul>.js). Beispiele: ui/KIT.md.

const tiles = new Map();
const settingsViews = new Map();
const searches = new Map();
const commands = new Map();
const fileActions = new Map();
const folderActions = new Map();
const printerPanels = new Map();
const filePanels = new Map();
const jobActions = new Map();
const principalPanels = new Map();

function put(map, item) {
  if (!item?.id) throw new Error('registry: id fehlt');
  if (map.has(item.id)) console.warn('Setzerei: doppelt angemeldet: ' + item.id);
  map.set(item.id, item);
}

const byOrder = (a, b) => (a.order ?? 100) - (b.order ?? 100);

/**
 * Kachel der Übersicht.
 * @param {{id: string, order?: number, size?: 'small'|'medium'|'wide', permission?: string|string[],
 *   visible?: () => boolean, render: (el: HTMLElement, ctx: object) => void|Promise<void>}} tile render füllt el; ctx wie bei Seiten
 */
export function registerTile(tile) { put(tiles, tile); }

/** Alle Kacheln in ihrer Reihenfolge. */
export function getTiles() { return [...tiles.values()].sort(byOrder); }

/**
 * Eigene Ansicht für einen Abschnitt der Einstellungen (id = Schlüssel wie „operations.mail“) oder eine zusätzliche Seite
 * dort. Ohne Anmeldung zeichnet der Rahmen ein Formular aus der Beschreibung des Servers.
 * @param {{id: string, module?: string, label?: string, permission?: string|string[],
 *   extra?: (el: HTMLElement, ctx: object, setting: object, form: object) => void, render?: (el: HTMLElement, ctx: object, setting: object|null) => void|Promise<void>,
 *   fields?: Record<string, object>}} view label: Sprachschlüssel (nur für Seiten ohne eigenen Schlüssel auf dem Server);
 *   die Reihenfolge der Abschnitte steht in ui/pages/operations-settings.js; render ersetzt das Formular, extra ergänzt es darunter (form: das Formular mit den Eingaben, auch ungespeicherten), fields überschreibt einzelne Feldbeschreibungen
 */
export function registerSettings(view) { put(settingsViews, view); }

/** Ansicht zu einem Abschnitt der Einstellungen oder undefined. */
export function getSettingsView(id) { return settingsViews.get(id); }

/** Alle angemeldeten Ansichten der Einstellungen. */
export function getSettingsViews() { return [...settingsViews.values()]; }

/**
 * Quelle der globalen Suche.
 * @param {{id: string, order?: number, label: string, icon?: string, permission?: string|string[],
 *   search: (q: string, signal: AbortSignal) => Promise<Array<{title: string, sub?: string, icon?: string, href: string}>>}} source
 *   label: Sprachschlüssel der Überschrift
 */
export function registerSearch(source) { put(searches, source); }

/** Alle Suchquellen. */
export function getSearches() { return [...searches.values()].sort(byOrder); }

/**
 * Aktion an einer Datei der Ablage, in ihrem Menü und auf ihrer Seite, z. B. „Drucken“ oder „Zur Freigabe vorlegen“.
 * @param {{id: string, order?: number, label: string, icon?: string, permission?: string|string[], primary?: boolean, quiet?: boolean,
 *   visible?: (file: object) => boolean, href?: (file: object) => string, run?: (file: object) => void|Promise<void>}} action
 *   primary: auf der Seite der Datei ein eigener Knopf statt eines Eintrags im Menü, mit quiet ohne Hervorhebung; file: wie /library/files, auf der Seite mit
 *   den Einzelheiten samt actions
 */
export function registerFileAction(action) { put(fileActions, action); }

/** Alle Aktionen an Dateien. */
export function getFileActions() { return [...fileActions.values()].sort(byOrder); }

/**
 * Aktion an einem Ordner der Ablage, in seinem Menü.
 * @param {{id: string, order?: number, label: string, icon?: string, permission?: string|string[], visible?: (folder: object) => boolean,
 *   run: (folder: object) => void|Promise<void>}} action folder: wie /library/folders, samt rights; die Ablage selbst bekommt keine
 */
export function registerFolderAction(action) { put(folderActions, action); }

/** Alle Aktionen an Ordnern. */
export function getFolderActions() { return [...folderActions.values()].sort(byOrder); }

/**
 * Befehl der Suche, z. B. „Benutzer anlegen“.
 * @param {{id: string, order?: number, label: string, words?: string, icon?: string, permission?: string|string[], href?: string, run?: () => void}} command words: Sprachschlüssel mit weiteren Suchwörtern
 */
export function registerCommand(command) { put(commands, command); }

/** Alle Befehle. */
export function getCommands() { return [...commands.values()].sort(byOrder); }

/**
 * Zusatz zur Seite einer Datei: ein Reiter neben „Fassungen“ oder mit bar: true eine Leiste über der Vorschau, auch im Detailbereich der Ablage.
 * Der Inhalt wird bei jeder Änderung der Datei neu geholt; eine Leiste, die nichts zu sagen hat, lässt ihr Element leer.
 * @param {{id: string, label?: string, icon?: string, order?: number, bar?: boolean, permission?: string|string[], visible?: (file: object) => boolean,
 *   render: (el: HTMLElement, ctx: object, file: object) => any}} panel
 */
export function registerFilePanel(panel) { put(filePanels, panel); }

/** Alle Zusätze zur Seite einer Datei. */
export function getFilePanels() { return [...filePanels.values()].sort(byOrder); }

/**
 * Reiter auf der Detailseite eines Druckers, z. B. seine Warteschlange.
 * @param {{id: string, order?: number, label: string, icon?: string, permission?: string|string[], right?: 'see'|'print'|'jobs'|'control'|'manage',
 *   visible?: (printer: object) => boolean, render: (el: HTMLElement, ctx: object, printer: object) => void|Promise<void>}} panel label: Sprachschlüssel;
 *   right: nötiges Recht an der Druckergruppe; render läuft beim ersten Öffnen des Reiters. „Zustand“ hat order 10, „Verlauf“ 80, „Einstellungen“ 90.
 */
export function registerPrinterPanel(panel) { put(printerPanels, panel); }

/** Alle zusätzlichen Reiter der Druckerseite. */
export function getPrinterPanels() { return [...printerPanels.values()].sort(byOrder); }

/**
 * Aktion an einem Druckauftrag im Verlauf, z. B. „Nachdrucken“. Erscheint auf der Seite des Auftrags und im Menü der Zeile.
 * @param {{id: string, order?: number, label: string, icon?: string, kind?: 'primary'|'danger', permission?: string|string[],
 *   visible?: (job: object) => boolean, run: (job: object, ctx: object) => void|Promise<void>}} action job wie in GET /history/jobs
 */
export function registerJobAction(action) { put(jobActions, action); }

/** Alle Aktionen an Druckaufträgen. */
export function getJobActions() { return [...jobActions.values()].sort(byOrder); }

/**
 * Reiter auf der Seite eines Benutzers oder einer Gruppe, z. B. die Web-Anwendungen, die er benutzen darf.
 * @param {{id: string, order?: number, label: string, icon?: string, kinds: Array<'user'|'group'>, permission?: string|string[],
 *   render: (el: HTMLElement, ctx: object, principal: {kind: 'user'|'group', id: string, name: string}) => void|Promise<void>}} panel label:
 *   Sprachschlüssel; render läuft bei jedem Öffnen des Reiters
 */
export function registerPrincipalPanel(panel) { put(principalPanels, panel); }

/** Zusätzliche Reiter für diese Art. */
export function getPrincipalPanels(kind) { return [...principalPanels.values()].filter(p => p.kinds.includes(kind)).sort(byOrder); }
