// SPDX-License-Identifier: MIT
// Freigabe an der Datei: Leiste mit Stand und Entscheidungen über der Vorschau, dazu der Reiter mit dem Verlauf aller Fassungen.

import { t, h, replace, api, seg, ago, button, chip, emptyState, fmt, icon, kv, notice, person, registerFilePanel, shownName } from '../kit.js';
import { STEP_TONE } from '../library.js';
import { changedFiles, filesSection, revisionFiles } from './approval-files.js';
import { STATUS_ICON, againButton, lastChange, progressLine, refusalNote, reviewHref, scheduleList, stepChip, transitionButtons, waitingFor } from './approval-common.js';

const read = (file, ctx) => api.get('/approval/files/' + seg(file.id), { signal: ctx.signal, background: true });
const item = (approval, file, a) => ({ fileId: file.id, revisionId: a.revisionId, revision: a.revision, name: file.name, kind: file.kind, contentSha256: file.contentSha256, step: a.step, workflow: a.workflow, releasedRevision: approval.released?.revision });

/** Leiste für eine Fassung, an der noch gearbeitet wird. */
function draftBar(approval, file, a, ctx) {
  const wait = waitingFor(a);
  const compare = approval.released && ['template', 'image'].includes(file.kind);
  const buttons = transitionButtons(a, item(approval, file, a));
  const look = a.step.status === 'locked' && (compare || a.transitions.some(x => !x.refusal && x.step.status !== 'inWork'));
  const prints = file.kind !== 'template' ? null : approval.released ? t('approval.prints.released', { number: approval.released.revision }) : t('approval.prints.none');
  return h('section', { class: ['approval-bar', 'tone-' + a.step.status], 'aria-label': t('approval.bar') },
    h('div', { class: 'approval-main' }, progressLine(a), wait || a.comment || a.changedBy ? h('div', { class: 'approval-note' }, wait ? h('p', { class: 'muted' }, wait) : null, a.step.status === 'locked' || a.comment ? lastChange(a) : null) : null, prints ? h('p', { class: 'muted small' }, prints) : null, refusalNote(a), scheduleList(a.schedules)),
    buttons.length || look ? h('div', { class: 'approval-actions' }, buttons, look ? button({ label: compare ? 'approval.compare' : 'approval.review', icon: 'layers', focus: 'review', onClick: () => ctx.navigate(reviewHref(file.id)) }) : null) : null);
}

/** Leiste für die freigegebene Fassung: nur, wenn es etwas zu tun oder zu wissen gibt. */
function releasedBar(approval, file, a, small, changed) {
  const buttons = transitionButtons(a, item(approval, file, a), { size: small ? 'small' : undefined });
  if (!buttons.length && !a.schedules.length && !changed.length) return null;
  return h('section', { class: 'approval-bar tone-published', 'aria-label': t('approval.releasedBar') },
    h('div', { class: 'approval-main' }, h('p', { class: 'row' }, stepChip(a.step), h('span', {}, t('approval.releasedSince', { number: a.revision, at: fmt.dateTimeShort(a.since) }))), scheduleList(a.schedules),
      changed.length ? notice('info', t('approval.files.changedHelp', { count: changed.length }), againButton(approval, file, a)) : null),
    buttons.length ? h('div', { class: 'approval-actions' }, buttons) : null);
}

registerFilePanel({
  id: 'approval.bar', bar: true, order: 10, visible: (f) => !!f.state || !!f.publishedRevision,
  async render(el, ctx, file) {
    const approval = await read(file, ctx);
    const changed = file.kind === 'template' && approval.released ? changedFiles(await revisionFiles(approval.released.revisionId, ctx.signal)) : [];
    replace(el, approval.draft ? draftBar(approval, file, approval.draft, ctx) : null, approval.released ? releasedBar(approval, file, approval.released, !!approval.draft, changed) : null);
  },
});

const TONE = { published: 'good', locked: 'accent' };

/** Was ein Eintrag des Verlaufs sagt. */
function headline(e) {
  if (e.kind === 'changed') return e.action ? shownName(e.action) : e.to ? shownName(e.to) : t('approval.event.changed');
  if (e.kind === 'scheduled') return t('approval.event.scheduled', { action: shownName(e.action || e.to), at: fmt.dateTimeShort(e.dueAt) });
  if (e.kind === 'scheduleCanceled') return t('approval.event.scheduleCanceled', { action: shownName(e.action || e.to) });
  return t('approval.event.' + e.kind);
}

/** Unterschrift mit allem, woran sie hängt. */
function signature(e) {
  const s = e.signature;
  return h('div', { class: 'signature' }, icon('edit', { size: 16 }), h('div', {}, h('p', {}, h('strong', {}, t('approval.signature.by', { name: s.by.name })), h('span', { class: 'muted' }, ' · ', fmt.dateTime(e.at))), s.meaning ? h('p', {}, s.meaning) : null,
    h('details', { class: 'help' }, h('summary', {}, t('approval.signature.details')), kv([[t('approval.signature.method'), t('approval.signature.' + s.method)], [t('library.field.checksum'), h('span', { class: 'hash' }, s.contentSha256), { mono: true, copy: s.contentSha256 }]]))));
}

registerFilePanel({
  id: 'approval', label: 'approval.history', icon: 'check', order: 20, visible: (f) => !!f.state || !!f.publishedRevision,
  async render(el, ctx, file) {
    const approval = await read(file, ctx);
    const { history, required } = approval;
    const a = approval.draft || approval.released;
    const links = a && file.kind === 'template' ? filesSection(await revisionFiles(a.revisionId, ctx.signal), { quiet: true }) : null;
    if (!history.length) { replace(el, emptyState({ icon: 'check', title: t(required ? 'approval.historyEmpty' : 'approval.historyNone'), compact: true })); return; }
    // je Fassung ein Block, neueste Fassung zuerst; die Ablösung einer alten Fassung steht bei ihr, nicht über der neuen
    const runs = new Map();
    for (const e of history) { if (!runs.has(e.revisionId)) runs.set(e.revisionId, { revision: e.revision, events: [] }); runs.get(e.revisionId).events.push(e); }
    const groups = [...runs.values()].sort((a, b) => b.revision.localeCompare(a.revision, 'en', { numeric: true }));
    replace(el, links ? h('section', { class: 'approval-linked' }, h('h3', { class: 'section-label' }, t('approval.files.title')), links) : null, groups.map(g => h('section', { class: 'approval-run' }, h('h3', { class: 'section-label' }, t('library.revision', { number: g.revision })),
      h('ol', { class: 'steps' }, g.events.map(e => h('li', { class: e.toStatus ? 'tone-' + e.toStatus : undefined },
        h('span', { class: 'row steps-state' }, headline(e), e.kind === 'changed' && e.to ? chip(shownName(e.to), { tone: TONE[e.toStatus] || STEP_TONE[e.toStatus], icon: STATUS_ICON[e.toStatus] }) : null, e.late ? chip(t('approval.event.late'), { tone: 'warning', title: t('approval.event.lateHelp') }) : null),
        h('span', { class: 'row small' }, e.by ? person(e.by) : null, h('span', { class: 'muted' }, ago(e.at)), e.plannedBy ? h('span', { class: 'muted' }, t('approval.event.plannedBy', { name: e.plannedBy.name })) : null),
        e.reason ? h('p', { class: 'small' }, t(e.reason)) : null, e.comment ? h('blockquote', { class: 'quote' }, e.comment) : null, e.signature ? signature(e) : null))))));
  },
});
