// SPDX-License-Identifier: MIT
// „Meine Aufgaben“: was auf eine Entscheidung wartet, eigene Entwürfe, vorgemerkte Wechsel, alles Offene. Dazu die Seite, auf der man
// eine Fassung neben der freigegebenen sieht und entscheidet, und die Kachel der Übersicht.

import { t, h, replace, api, seg, ago, breadcrumb, button, card, dataList, debounce, emptyState, fmt, isAbort, keepFocus, live, loading, notice, pageHeader, person, registerCommand, registerTile, shownName, statusDot, tabs } from '../kit.js';
import { fileHref, thumb } from '../library.js';
import { filePreview } from './library-file.js';
import { comparison } from './library-compare.js';
import { filesSection, revisionFiles } from './approval-files.js';
import { TASKS, againButton, decide, decideAll, lastChange, progressLine, refusalNote, reviewHref, scheduleList, stepChip, transitionButtons, waitingFor } from './approval-common.js';

const VIEWS = [{ id: 'mine', icon: 'check' }, { id: 'drafts', icon: 'edit' }, { id: 'scheduled', icon: 'clock' }, { id: 'open', icon: 'list' }];
const EMPTY = { mine: 'check', drafts: 'edit', scheduled: 'clock', open: 'check' };
/** Was vorgemerkt ist und wann. */
const planned = (x) => (x.schedule ? h('span', { class: 'muted small' }, t('approval.schedule.line', { action: shownName(x.schedule), at: fmt.dateTimeShort(x.schedule.dueAt) })) : null);
const folderOf = (x) => x.path.slice(0, Math.max(0, x.path.length - x.name.length - 1)) || t('library.root');

/** Ruft bei jeder Änderung an Freigaben auf, gebündelt. */
function keepCurrent(ctx, fn, wait = 400) {
  const again = debounce(() => Promise.resolve(fn()).catch(e => { if (!isAbort(e)) console.warn(e); }), wait);
  ctx.onDispose(live.on('approval', again));
  ctx.onDispose(live.onResync(again));
  ctx.onDispose(() => again.cancel());
}

const list = {
  id: 'approval.tasks', route: '/aufgaben', nav: { section: 'templates', label: 'approval.tasks.title', icon: 'check', order: 20, permission: 'approval.view' },
  async render(el, ctx) {
    const summary = () => api.get('/approval/summary', { signal: ctx.signal, background: true });
    let numbers = await summary();
    let view = VIEWS.some(v => v.id === ctx.query.show) ? ctx.query.show : 'mine';
    const head = h('div');
    const intro = h('p', { class: 'muted view-intro' });
    const drawTabs = () => keepFocus(head, () => {
      replace(head, tabs({ items: VIEWS.map(v => ({ id: v.id, label: 'approval.view.' + v.id, icon: v.icon, badge: numbers[v.id] || null })), active: view, label: t('approval.tasks.title'), onChange: (id) => { view = id; ctx.setQuery({ ...ctx.query, show: id === 'mine' ? null : id }); intro.textContent = t('approval.view.' + view + 'Help'); rows.restart(); } }));
      intro.textContent = t('approval.view.' + view + 'Help');
    });
    const rows = dataList({
      id: 'approvals', ctx, live: 'approval', key: (x) => x.revisionId, name: (x) => x.name, href: (x) => reviewHref(x.fileId, x.step.status === 'published'), label: t('approval.tasks.title'), search: 'approval.tasks.search',
      load: (query, signal) => api.get('/approval/tasks', { query: { ...query, view }, signal }),
      columns: [
        { key: 'name', label: 'library.field.name', primary: true, sort: true, minWidth: 240, render: (x) => h('span', { class: 'file-cell' }, thumb({ id: x.fileId, kind: x.kind, contentSha256: x.contentSha256 }, 160, { revision: x.revision }), h('span', { class: 'file-cell-text' }, h('span', { class: 'file-name' }, x.name), h('span', { class: 'cell-under' }, folderOf(x)))) },
        { key: 'revision', label: 'library.field.revision', width: 150, hideBelow: 700, render: (x) => h('span', { class: 'cell-lines' }, h('span', { class: 'mono' }, x.revision), x.step.status === 'published' ? null : h('span', { class: 'muted small' }, x.releasedRevision ? t('approval.replacesShort', { released: x.releasedRevision }) : t('approval.firstShort'))) },
        { key: 'step', label: 'approval.field.step', width: 200, hideBelow: 540, render: (x) => h('span', { class: 'cell-lines' }, stepChip(x.step), planned(x)), under: (x) => h('span', { class: 'cell-lines' }, stepChip(x.step), planned(x)) },
        { key: 'comment', label: 'approval.field.comment', minWidth: 160, wrap: true, hideBelow: 1000, render: (x) => x.comment || x.revisionComment },
        { key: 'changedBy', label: 'approval.field.from', width: 180, hideBelow: 860, render: (x) => person(x.changedBy || x.author) },
        { key: 'since', label: 'approval.field.since', width: 140, sort: true, hideBelow: 620, render: (x) => ago(x.since), under: (x) => ago(x.since) },
      ],
      filters: [{ name: 'since', type: 'period', label: 'approval.field.since' }, { name: 'author', type: 'person', kind: 'user', label: 'approval.field.author' }],
      rowActions: (x) => [
        { label: 'approval.review', icon: 'layers', onClick: () => ctx.navigate(reviewHref(x.fileId, x.step.status === 'published')) },
        ...x.transitions.map(o => ({ text: shownName(o), icon: o.step.status === 'inWork' ? 'undo' : 'arrowRight', onClick: () => decide({ items: [x], options: [o], to: o.to }) })),
        { label: 'approval.toFile', icon: 'file', onClick: () => ctx.navigate(fileHref(x.fileId)) },
      ],
      bulk: [{ id: 'decide', label: 'approval.decideMany', icon: 'check', run: (_ids, some) => decideAll(some).then(() => null) }],
      empty: () => ({ icon: EMPTY[view], title: t('approval.empty.' + view), text: t('approval.empty.' + view + 'Text') }),
    });
    ctx.onQuery((query) => {
      const next = VIEWS.some(v => v.id === query.show) ? query.show : 'mine';
      if (next !== view) { view = next; drawTabs(); rows.restart(); }
      rows.applyQuery(query);
    });
    keepCurrent(ctx, async () => { numbers = await summary(); drawTabs(); });
    drawTabs();
    el.append(pageHeader({ title: t('approval.tasks.title'), subtitle: t('approval.tasks.intro') }), head, intro, rows);
  },
};

/** Eine Fassung prüfen: Stand im Ablauf, Vergleich mit der freigegebenen, Entscheidung. */
const review = {
  id: 'approval.review', parent: 'approval.tasks', route: '/aufgaben/:id',
  async render(el, ctx) {
    const { id } = ctx.params;
    const read = (background) => Promise.all([api.get('/approval/files/' + seg(id), { signal: ctx.signal, background }), api.get('/library/files/' + seg(id), { signal: ctx.signal, background })]);
    let [approval, file] = await read(false);
    /** Bilder und Daten der gezeigten Fassung. */
    let links = null;
    const shownRevision = () => (ctx.query.released === '1' ? approval.released || approval.draft : approval.draft || approval.released);
    const readLinks = async () => { const a = shownRevision(); links = a && file.kind === 'template' ? await revisionFiles(a.revisionId, ctx.signal) : null; };
    await readLinks();
    const head = h('div');
    const side = h('div', { class: 'aside-cards' });
    const main = h('div', { class: 'stack compare' });
    let shown = '';
    let body = null;
    ctx.title(approval.name);

    /** Links das Bild: neben der freigegebenen Fassung, wenn es eine gibt. */
    function drawPicture(a) {
      const old = approval.released;
      const key = [a.revision, old?.revision, links?.stamp].join('/'); // auch ein ausgetauschtes Bild zeigt sich sofort
      if (key === shown) return;
      shown = key;
      const compare = old && old.revisionId !== a.revisionId && ['template', 'image'].includes(file.kind);
      if (compare) {
        body = comparison(ctx, { file, height: 'clamp(200px, 58vw, 340px)' });
        replace(main, body);
        body.load({ from: old.revision, to: a.revision });
        return;
      }
      const picture = filePreview(ctx, { height: 'min(60vh, 600px)', open: true });
      replace(main, old && old.revisionId === a.revisionId ? null : notice('info', t('approval.firstHelp')), h('section', { class: 'card', 'aria-label': t('library.tab.preview') }, picture));
      picture.show(file, a.revision);
    }

    function draw() {
      const a = shownRevision();
      const crumbs = breadcrumb([{ text: t('approval.tasks.title'), href: ctx.listHref(TASKS.slice(1)) }, { text: approval.name }]);
      if (!a) {
        shown = '';
        replace(head, crumbs, pageHeader({ title: approval.name, icon: 'template' }));
        replace(side);
        replace(main, emptyState({ icon: 'check', title: t('approval.nothingOpen'), text: t('approval.nothingOpenText'), action: { label: 'approval.toFile', onClick: () => ctx.navigate(fileHref(id)) } }));
        return;
      }
      const item = { fileId: id, revisionId: a.revisionId, revision: a.revision, name: approval.name, kind: approval.kind, contentSha256: file.contentSha256, step: a.step, workflow: a.workflow, releasedRevision: approval.released?.revision, filesStamp: links?.stamp };
      const wait = waitingFor(a);
      const section = links && filesSection(links, { again: againButton(approval, file, a) });
      replace(head, crumbs, pageHeader({ title: approval.name, icon: approval.kind === 'image' ? 'image' : 'template', subtitle: h('span', { class: 'row' }, t('library.revision', { number: a.revision }), stepChip(a.step), h('span', { class: 'muted' }, folderOf(approval))),
        actions: [button({ label: 'approval.toFile', icon: 'file', focus: 'file', onClick: () => ctx.navigate(fileHref(id)) })] }));
      replace(side,
        card({ title: t('approval.decision'), body: h('div', { class: 'stack' },
          h('div', { class: 'decide-actions' }, transitionButtons(a, item, { onDone: () => ctx.navigate(ctx.listHref(TASKS.slice(1))) })),
          refusalNote(a), wait ? h('p', { class: 'muted' }, wait) : null, scheduleList(a.schedules), a.step.status === 'published' && !a.transitions.length ? h('p', { class: 'muted' }, t('approval.releasedHelp')) : null) }),
        section ? card({ title: t('approval.files.title'), body: section }) : null,
        card({ title: t('approval.about'), body: h('div', { class: 'stack' }, progressLine(a, true), lastChange(a),
          file.comment && file.revision === a.revision && file.comment !== a.comment ? h('div', {}, h('h3', { class: 'section-label' }, t('approval.revisionComment')), h('p', { class: 'file-text' }, file.comment)) : null,
          a.author ? h('p', { class: 'row small' }, h('span', { class: 'muted' }, t('approval.field.author')), person(a.author)) : null) }));
      drawPicture(a);
    }
    const refresh = async () => {
      try { [approval, file] = await read(true); await readLinks(); keepFocus(el, draw); } catch (e) { if (e.status === 404 || e.status === 403) ctx.missing(); else throw e; }
    };
    keepCurrent(ctx, refresh);
    ctx.onDispose(live.on('library', debounce(() => refresh().catch(e => { if (!isAbort(e)) console.warn(e); }), 800))); // ein ersetztes Bild
    el.append(head, h('div', { class: 'with-aside aside-wide review' }, main, side));
    replace(main, loading());
    draw();
  },
};

registerCommand({ id: 'approval.tasks', label: 'approval.tasks.title', icon: 'check', permission: 'approval.view', href: TASKS });

registerTile({
  id: 'approval.open', order: 15, size: 'medium', permission: 'approval.view',
  async render(el, ctx) {
    const draw = async () => {
      const [numbers, mine] = await Promise.all([api.get('/approval/summary', { signal: ctx.signal, background: true }), api.get('/approval/tasks', { query: { view: 'mine', limit: 5 }, signal: ctx.signal, background: true })]);
      const others = Math.max(0, numbers.open - numbers.mine);
      replace(el, h('div', { class: 'tile-head' }, h('h2', { class: 'card-title' }, t('approval.tile.title')), numbers.mine ? statusDot('warning', t('approval.tile.mine', { count: numbers.mine })) : null),
        mine.items.length ? h('ul', { class: 'feed' }, mine.items.map(x => h('li', {}, h('span', { class: 'feed-text' }, h('a', { href: reviewHref(x.fileId, x.step.status === 'published') }, x.name), h('span', { class: 'cell-under' }, [t('library.revision', { number: x.revision }), x.changedBy?.name || x.author?.name].filter(Boolean).join(' · '), ' · ', ago(x.since))), stepChip(x.step))))
          : emptyState({ icon: 'check', title: t('approval.empty.mine'), compact: true }),
        h('p', { class: 'tile-foot' }, h('a', { href: TASKS }, t('approval.tasks.title')), others ? h('a', { href: TASKS + '?show=open' }, t('approval.tile.others', { count: others })) : null));
    };
    await draw();
    keepCurrent(ctx, draw, 2000);
  },
});

export default [list, review];
