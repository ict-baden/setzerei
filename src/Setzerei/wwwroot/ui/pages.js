// SPDX-License-Identifier: MIT
// Alle Seiten der Oberfläche. Ein Modul trägt hier seine Dateien ein; die Datei liefert als Vorgabe eine Seite oder eine Liste
// (Form in ARCHITEKTUR.md Abschnitt 10, Beispiel in KIT.md). Beim Laden meldet sie auch Kacheln, Suchquellen und Befehle an.

import overview from './pages/overview.js';
import printers from './pages/printers-list.js';
import printer from './pages/printers-detail.js';
import printerGroups from './pages/printers-groups.js';
import printProfiles from './pages/printers-profiles.js';
import addPrinter from './pages/printers-add.js';
import computers from './pages/computers-list.js';
import computer from './pages/computers-detail.js';
import './pages/overview-print.js';
import account from './pages/security-account.js';
import users from './pages/security-users.js';
import groups from './pages/security-groups.js';
import roles from './pages/security-roles.js';
import sessions from './pages/security-sessions.js';
import apiClients from './pages/security-api-clients.js';
import library from './pages/library.js';
import watched from './pages/clients-watch.js';
import connect from './pages/clients-connect.js';
import approvalTasks from './pages/approval-tasks.js';
import workflows from './pages/approval-workflows.js';
import './pages/approval-file.js';
import './pages/exchange-file.js';
import sync from './pages/exchange-sync.js';
import syncRun from './pages/exchange-run.js';
import imports from './pages/exchange-import.js';
import providers from './pages/security-providers.js';
import programs from './pages/security-programs.js';
import variables from './pages/variables-globals.js';
import connections from './pages/variables-connections.js';
import replacements from './pages/variables-replacements.js';
import printing from './pages/printing-print.js';
import printJobs from './pages/printing-jobs.js';
import printQueues from './pages/printing-queues.js';
import webApps from './pages/webapps-list.js';
import webApp from './pages/webapps-detail.js';
import stations from './pages/webapps-stations.js';
import runWebApp from './pages/webapps-run.js';
import './pages/webapps-panel.js';
import automations from './pages/automation-list.js';
import newAutomation from './pages/automation-new.js';
import automation from './pages/automation-detail.js';
import automationRuns from './pages/automation-runs.js';
import audit from './pages/audit.js';
import jobs from './pages/history-jobs.js';
import events from './pages/history-events.js';
import activities from './pages/history-activities.js';
import alertHistory from './pages/history-alerts.js';
import printList from './pages/history-print.js';
import archive from './pages/history-archive.js';
import reports from './pages/reports.js';
import printerUse from './pages/reports-printers.js';
import settings from './pages/operations-settings.js';
import alerts from './pages/operations-alerts.js';
import mail from './pages/operations-mail.js';
import announcements from './pages/operations-announcements.js';
import tasks from './pages/operations-tasks.js';
import storage from './pages/operations-storage.js';
import system from './pages/operations-system.js';
import about from './pages/about.js';

/** Bereiche der Seitenleiste in ihrer Reihenfolge. Bereiche ohne sichtbare Seite erscheinen nicht. */
export const SECTIONS = [
  { id: 'overview', label: 'ui.nav.overview', icon: 'home' },
  { id: 'templates', label: 'ui.nav.templates', icon: 'template' },
  { id: 'print', label: 'ui.nav.print', icon: 'print' },
  { id: 'printers', label: 'ui.nav.printers', icon: 'printer' },
  { id: 'history', label: 'ui.nav.history', icon: 'history' },
  { id: 'reports', label: 'ui.nav.reports', icon: 'report' },
  { id: 'data', label: 'ui.nav.data', icon: 'layers' },
  { id: 'automation', label: 'ui.nav.automation', icon: 'automation' },
  { id: 'users', label: 'ui.nav.users', icon: 'users' },
  { id: 'operations', label: 'ui.nav.operations', icon: 'settings' },
];

/** Alle Seiten. */
export const PAGES = [
  overview, library, watched, connect, approvalTasks, workflows, imports, printing, printJobs, printQueues, webApps, webApp, stations, runWebApp, printers, addPrinter, printerGroups, printProfiles, printer, computers, computer, variables, connections, replacements,
  automations, newAutomation, automation, automationRuns,
  jobs, events, activities, alertHistory, printList, archive, reports, printerUse,
  account, users, groups, roles, sessions, programs, apiClients, providers, audit, settings, alerts, mail, announcements, tasks, sync, syncRun, storage, system, about,
].flat();
