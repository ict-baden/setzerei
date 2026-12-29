// SPDX-License-Identifier: MIT
// Eine Web-Anwendung zusammenstellen: Vorlagen und Drucker, Eingabemaske, Ablauf, Berechtigte. Geändert wird der Entwurf; Bediener sehen ihn erst
// nach dem Veröffentlichen.

import { t, h, replace, fmt, api, breadcrumb, button, can, card, confirm, copyText, dialog, form, isAbort, keepFocus, live, menu, notice, pageHeader, sameValue, saveBar, seg, tabs, toast } from '../kit.js';
import { pickFile, pickFolder } from '../library.js';
import { mergeDraft } from '../webapps-input.js';
import { checked, throwRest } from './security-users.js';
import { originJobs } from './history-common.js';
import { appHref, appState, chosenList, pickPrinterGroups, pickPrinters } from './webapps-common.js';
import { maskPanel } from './webapps-mask.js';
import { membersPanel } from './webapps-members.js';
import { runHref } from './webapps-run.js';

/** Überschrift eines Teils des Entwurfs, für „noch nicht veröffentlicht: …“. */
const PARTS = { sources: 'webapps.part.sources', drafts: 'webapps.part.sources', printers: 'webapps.part.printers', fields: 'webapps.part.fields', records: 'webapps.part.records', options: 'webapps.part.options', networks: 'webapps.part.options' };
const TABS = [{ id: 'basis', label: 'webapps.tab.basis', icon: 'template' }, { id: 'maske', label: 'webapps.tab.mask', icon: 'edit' }, { id: 'ablauf', label: 'webapps.tab.behaviour', icon: 'settings' }, { id: 'personen', label: 'webapps.tab.people', icon: 'users' }];
const NOTHING = { items: [], templates: 0, unreadable: [], more: false };

export default {
  id: 'webapps.app', parent: 'webapps.apps', route: '/anwendungen/:id', permission: 'webapps.view',
  async render(el, ctx) {
    const url = '/webapps/' + seg(ctx.params.id);
    const manage = can('webapps.manage');
    let app = await api.get(url, { signal: ctx.signal });
    let draft = structuredClone(app.draft);
    let variables = NOTHING;
    /** Namen zu Kennungen, auch zu gerade erst gewählten. */
    const names = {};
    const learn = (kind, items) => { for (const x of items) names[x.id] = { kind, name: x.path || x.name, usable: x.enabled !== false && !x.retired && (kind !== 'file' || draft.drafts || !!x.publishedRevision) }; };
    const reference = (id) => app.references[id] || names[id];
    let connections;
    /** Datenverbindungen; null, wenn man sie nicht sehen darf. */
    const loadConnections = async () => {
      if (!can('variables.connections')) return null;
      connections ??= await api.all('/connections', { query: { sort: 'name' } });
      learn('connection', connections);
      return connections;
    };
    ctx.title(app.name);

    // ----- Angaben und Ablauf als Formulare -----
    const basics = (a) => ({ name: a.name, description: a.description });
    const about = form({ values: basics(app), disabled: !manage, onChange: () => bar.update(), fields: [
      { name: 'name', type: 'text', label: 'webapps.field.name', maxLength: 100 }, { name: 'description', type: 'textarea', label: 'webapps.field.description', help: 'webapps.descriptionHelp', maxLength: 500, rows: 2, optional: true, hideOptional: true }] });
    const behaviour = (d) => ({ ...d.options, fromNetworks: !!d.networks, networks: d.networks || [] });
    const flow = form({ columns: 2, values: behaviour(draft), disabled: !manage, onChange: takeFlow, fields: [
      { type: 'heading', label: 'webapps.options.quantityTitle' },
      { name: 'askQuantity', type: 'bool', label: 'webapps.options.askQuantity', help: 'webapps.options.askQuantityHelp' },
      { name: 'askCopies', type: 'bool', label: 'webapps.options.askCopies', help: 'webapps.options.askCopiesHelp' },
      { name: 'quantity', type: 'int', label: 'webapps.options.quantity', min: 1, max: 10000 }, { name: 'maxLabels', type: 'int', label: 'webapps.options.maxLabels', help: 'webapps.options.maxLabelsHelp', min: 1, max: 10000 },
      { type: 'heading', label: 'webapps.options.scanTitle', help: 'webapps.options.scanHelp' },
      { name: 'printAfterLastField', type: 'bool', label: 'webapps.options.printAfterLastField', help: 'webapps.options.printAfterLastFieldHelp' },
      { name: 'printCode', type: 'text', label: 'webapps.options.printCode', help: 'webapps.options.printCodeHelp', maxLength: 100, optional: true, hideOptional: true, mono: true, example: 'PRINT' },
      { type: 'heading', label: 'webapps.options.afterTitle' },
      { name: 'afterPrint', type: 'radio', wide: true, label: 'webapps.options.afterPrint', options: ['clear', 'keep', 'choose'].map(x => ({ value: x, label: 'webapps.options.after.' + x, help: 'webapps.options.after.' + x + 'Help' })) },
      { name: 'preview', type: 'bool', label: 'webapps.options.preview', help: 'webapps.options.previewHelp' }, { name: 'reprint', type: 'bool', label: 'webapps.options.reprint', help: 'webapps.options.reprintHelp' },
      { type: 'heading', label: 'webapps.options.safetyTitle' },
      { name: 'recordValues', type: 'bool', label: 'webapps.options.recordValues', help: 'webapps.options.recordValuesHelp' },
      { name: 'fromNetworks', type: 'bool', label: 'webapps.options.fromNetworks', help: 'webapps.options.fromNetworksHelp' },
      { name: 'networks', type: 'chips', wide: true, label: 'webapps.options.networks', placeholder: '10.20.0.0/16', visibleIf: (v) => v.fromNetworks, max: 50 }] });
    function takeFlow() {
      const { fromNetworks, networks, ...options } = flow.raw();
      const whole = (v) => (/^\d+$/.test(String(v ?? '').trim()) ? Number(v) : v);
      draft.options = { ...draft.options, ...options, quantity: whole(options.quantity), maxLabels: whole(options.maxLabels), printCode: options.printCode || null };
      draft.networks = fromNetworks ? networks : null;
      bar.update();
    }

    // ----- Speichern -----
    const draftDirty = () => !sameValue(draft, app.draft);
    const isDirty = () => manage && (about.isDirty() || draftDirty());
    const reveal = (tab) => () => { if (panels[tab].hidden) { tabBar.select(tab); show(tab); } };
    /** Laufendes Speichern: Das Live-Ereignis dazu trifft oft vor der Antwort ein. */
    let saving = null;
    async function save() {
      if (!checked(about, reveal('basis')) || !checked(flow, reveal('ablauf'))) return false;
      takeFlow();
      const sent = structuredClone(draft);
      const typed = about.raw();
      const body = { ...about.changes(), ...(draftDirty() ? { draft: { ...draft, options: { ...draft.options, ...numbers() } } } : {}) };
      try {
        saving = api.patch(url, body, { version: app.version });
        const next = await saving;
        about.settle(typed);
        apply(next, true, sent);
      } catch (e) {
        if (!e.fields) throw e;
        const inFlow = Object.keys(e.fields).some(k => k.startsWith('draft.options') || k.startsWith('draft.networks'));
        if (inFlow) return throwRest(flow, Object.assign(e, { fields: Object.fromEntries(Object.entries(e.fields).map(([k, v]) => [k.replace(/^draft\.(options\.)?/, '').replace(/\[\d+\]$/, ''), v])) }), reveal('ablauf'));
        return throwRest(about, e, reveal('basis'));
      }
      return true;
    }
    /** Zahlen kommen aus dem geprüften Formular, sonst stünden dort Texte. */
    const numbers = () => { const v = flow.getValues({ quiet: true }).values; return { quantity: v.quantity, maxLabels: v.maxLabels }; };
    const bar = saveBar({
      ctx, isDirty, onReset: () => { about.reset(); draft = structuredClone(app.draft); flow.markSaved(behaviour(draft)); loadVariables(); drawAll(); },
      onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep), onSave: async () => { if (await save() !== true) return false; toast(t('webapps.saved'), 'success'); return true; },
    });

    /** Übernimmt einen Stand vom Server. keep: eigene, noch nicht gespeicherte Änderungen bleiben; base: worauf sie beruhen. */
    function apply(next, keep = false, base = app.draft) {
      const mine = keep ? mergeDraft(base, draft, next.draft) : structuredClone(next.draft);
      const sources = JSON.stringify([draft.sources, draft.drafts]);
      app = next;
      draft = mine;
      if (keep) about.rebase(basics(app)); else about.markSaved(basics(app));
      flow.markSaved(behaviour(draft));
      if (!manage) { about.setDisabled(true); flow.setDisabled(true); }
      ctx.title(app.name);
      if (sources !== JSON.stringify([draft.sources, draft.drafts])) loadVariables();
      loadAllowed();
      drawAll();
    }
    /** Ändert einen Teil des Entwurfs. */
    function change(part) {
      Object.assign(draft, part);
      if ('sources' in part || 'drafts' in part) loadVariables();
      if ('options' in part) flow.setValues(behaviour(draft));
      drawAll();
    }

    let reading = 0;
    async function loadVariables() {
      const run = ++reading;
      try {
        const found = !draft.sources.length ? NOTHING : manage ? await api.post('/webapps/variables', { sources: draft.sources, drafts: draft.drafts }, { signal: ctx.signal }) : await api.get(url + '/variables', { signal: ctx.signal });
        if (run === reading) { variables = found; drawAll(); }
      } catch (e) { if (run === reading && !isAbort(e)) toast(e); }
    }

    // ----- Vorlagen und Drucker -----
    const sourceBox = h('div');
    const printerBox = h('div');
    const modes = form({ values: { mode: draft.printers.mode }, disabled: !manage, onChange: (_, v) => change({ printers: { ...draft.printers, mode: v.mode } }), fields: [
      { name: 'mode', type: 'radio', cards: true, wide: true, label: 'webapps.printers.mode', options: ['list', 'own', 'station'].map(x => ({ value: x, label: 'webapps.printers.' + x, help: 'webapps.printers.' + x + 'Help' })) }] });
    const missing = (id, key) => { const r = reference(id); return r ? { name: r.name || t('webapps.hiddenName'), problem: r.usable ? null : t(key) } : { name: t('webapps.goneName'), problem: t('webapps.goneText') }; };
    /** Vorlage mit ihrem Ordner statt als langer Pfad. */
    const template = (id) => { const x = missing(id, 'webapps.sources.unusable'); const at = x.name.lastIndexOf('/'); return { ...x, name: x.name.slice(at + 1).replace(/\.plakette$/i, ''), sub: at > 0 ? x.name.slice(0, at) : undefined }; };
    async function addTemplate() {
      const file = await pickFile({ title: t('webapps.sources.addFile'), kinds: ['template'], confirmLabel: 'ui.common.add' });
      if (!file || draft.sources.some(s => s.id === file.id)) return;
      learn('file', [file]);
      change({ sources: [...draft.sources, { kind: 'file', id: file.id, subfolders: true }] });
    }
    async function addFolder() {
      const folder = await pickFolder({ title: t('webapps.sources.addFolder'), right: 'print', confirmLabel: 'ui.common.add' });
      if (!folder?.id) { if (folder) toast(t('webapps.sources.notRoot'), 'warning'); return; }
      if (draft.sources.some(s => s.id === folder.id)) return;
      learn('folder', [folder]);
      change({ sources: [...draft.sources, { kind: 'folder', id: folder.id, subfolders: true }] });
    }
    function drawSources() {
      const below = (s) => {
        const box = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', checked: s.subfolders, disabled: !manage, dataset: { focus: 'below:' + s.id }, onchange: () => change({ sources: draft.sources.map(x => (x === s ? { ...x, subfolders: box.checked } : x)) }) }));
        return h('label', { class: 'check-label small' }, box, t('webapps.sources.subfolders'));
      };
      const drafts = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'switch', role: 'switch', checked: draft.drafts, disabled: !manage, dataset: { focus: 'drafts' }, onchange: () => change({ drafts: drafts.checked }) }));
      const add = manage ? [button({ label: 'webapps.sources.addFile', icon: 'plus', focus: 'addFile', onClick: () => addTemplate().catch(toast) }), button({ label: 'webapps.sources.addFolder', icon: 'folder', focus: 'addFolder', onClick: () => addFolder().catch(toast) })] : [];
      keepFocus(sourceBox, () => replace(sourceBox, card({ title: t('webapps.part.sources'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('webapps.sources.intro')),
        chosenList({ editable: manage, empty: t('webapps.sources.none'), items: draft.sources.map(s => ({ id: s.id, ...(s.kind === 'file' ? template(s.id) : { ...missing(s.id, 'webapps.sources.unusable'), sub: t('webapps.sources.wholeFolder') }), icon: s.kind === 'file' ? 'template' : 'folder', extra: s.kind === 'folder' ? below(s) : null })), onRemove: (id) => change({ sources: draft.sources.filter(s => s.id !== id) }) }),
        h('div', { class: 'row' }, add), draft.sources.length ? (variables.templates ? h('p', { class: 'muted small' }, t('webapps.sources.count', { count: variables.templates })) : variables === NOTHING ? null : notice('warning', t('webapps.sources.count', { count: 0 }))) : null,
        h('label', { class: 'switch-row' }, drafts, h('span', { class: 'choice-text' }, h('span', {}, t('webapps.sources.drafts')), h('span', { class: 'field-help' }, t('webapps.sources.draftsHelp'))))) })));
    }
    function drawPrinters() {
      const p = draft.printers;
      const chosen = [...p.printerIds.map(id => ({ id, kind: 'printer' })), ...p.groupIds.map(id => ({ id, kind: 'group' }))];
      const first = (id) => {
        const on = /** @type {HTMLInputElement} */ (h('input', { type: 'radio', class: 'check', name: 'first-printer', checked: p.defaultId === id, disabled: !manage, dataset: { focus: 'first:' + id }, onchange: () => change({ printers: { ...p, defaultId: id } }) }));
        return h('label', { class: 'check-label small' }, on, t('webapps.printers.preselect'));
      };
      const list = p.mode === 'own' ? null : [chosenList({ editable: manage, empty: t(p.mode === 'station' ? 'webapps.printers.noneStation' : 'webapps.printers.none'), items: chosen.map(x => ({ id: x.id, ...missing(x.id, 'webapps.printers.off'), icon: x.kind === 'group' ? 'folder' : 'printer', sub: x.kind === 'group' ? t('webapps.printers.wholeGroup') : undefined, extra: x.kind === 'printer' && chosen.length > 1 ? first(x.id) : null })),
        onRemove: (id) => change({ printers: { ...p, printerIds: p.printerIds.filter(x => x !== id), groupIds: p.groupIds.filter(x => x !== id), defaultId: p.defaultId === id ? null : p.defaultId } }) }),
      manage ? h('div', { class: 'row' }, button({ label: 'webapps.printers.add', icon: 'plus', focus: 'addPrinter', onClick: async () => { try { const more = await pickPrinters(p.printerIds); if (more?.length) { learn('printer', more); change({ printers: { ...draft.printers, printerIds: [...draft.printers.printerIds, ...more.map(x => x.id)] } }); } } catch (e) { toast(e); } } }),
        button({ label: 'webapps.printers.addGroup', icon: 'folder', focus: 'addGroup', onClick: async () => { try { const more = await pickPrinterGroups(p.groupIds); if (more?.length) { learn('printerGroup', more); change({ printers: { ...draft.printers, groupIds: [...draft.printers.groupIds, ...more.map(x => x.id)] } }); } } catch (e) { toast(e); } } })) : null];
      keepFocus(printerBox, () => replace(printerBox, list));
    }

    // ----- Kopf -----
    const head = h('div');
    const missingParts = () => (app.published ? [...new Set(Object.entries(PARTS).filter(([k]) => !sameValue(app.draft[k], app.published[k])).map(([, label]) => t(label)))] : []);
    const lost = () => app.hints.filter(x => x.severity === 'error');
    async function send(action, done) {
      try { apply(await api.post(url + '/' + action, null, { version: app.version }), true); toast(t(done), 'success'); } catch (e) { if (e?.isConflict) refresh(); toast(e); }
    }
    async function publish() {
      if (isDirty()) { try { if (await save() !== true) return; } catch (e) { toast(e); return; } }
      if (lost().length) { toast(t('webapps.publishBlocked'), 'warning'); return; }
      await send('publish', 'webapps.publishedDone');
      if (app.state === 'active' && !app.memberList.length) { reveal('personen')(); toast(t('webapps.members.noneText'), 'info'); }
    }
    /** Verwalten heißt nicht benutzen dürfen: Wer selbst nicht berechtigt ist, erfährt es hier statt auf einer leeren Seite. */
    let allowed = true;
    const loadAllowed = () => api.get('/webapps/run', { signal: ctx.signal, background: true }).then(r => { allowed = r.apps.some(x => x.id === app.id); }, () => { allowed = true; });
    async function open() {
      if (allowed) { window.open('/' + runHref(app.id), '_blank', 'noopener'); return; }
      if (await confirm({ title: t('webapps.openDenied'), text: t('webapps.openDeniedText', { name: app.name, tab: t('webapps.tab.people') }), confirmLabel: 'webapps.tab.people' })) reveal('personen')();
    }
    async function duplicate() {
      const f = form({ fields: [{ name: 'name', type: 'text', label: 'webapps.field.name', maxLength: 100, default: t('webapps.copyName', { name: app.name }).slice(0, 100) }] });
      const made = await dialog({ title: t('webapps.duplicate'), icon: 'copy', size: 'small', body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('webapps.duplicateText')), f), actions: [{ label: 'ui.common.cancel', value: null }, { label: 'webapps.duplicate', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        try { return await api.post(url + '/duplicate', v.values); } catch (e) { return throwRest(f, e); }
      } }] }).closed;
      if (made) ctx.navigate(appHref(made.id));
    }
    async function remove() {
      if (!await confirm({ title: t('webapps.delete'), text: t('webapps.deleteText', { name: app.name }), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await api.del(url, { version: app.version }); ctx.guard(() => false); toast(t('webapps.deleted', { name: app.name }), 'success'); ctx.navigate(ctx.listHref('/anwendungen')); } catch (e) { toast(e); }
    }
    async function withdraw() { if (await confirm({ title: t('webapps.withdraw'), text: t('webapps.withdrawText', { name: app.name }), confirmLabel: 'webapps.withdraw' })) send('withdraw', 'webapps.withdrawnDone'); }
    async function dropDraft() {
      if (!await confirm({ title: t('webapps.dropDraft'), text: t('webapps.dropDraftText'), confirmLabel: 'webapps.dropDraft', danger: true })) return;
      try { apply(await api.patch(url, { draft: app.published }, { version: app.version })); toast(t('webapps.saved'), 'success'); } catch (e) { toast(e); }
    }
    const address = () => location.origin + '/' + runHref(app.id);
    function drawHead() {
      const more = button({ icon: 'more', title: 'webapps.moreActions', focus: 'more', attrs: { 'aria-haspopup': 'menu' }, onClick: () => menu(more, [
        { label: 'webapps.copyAddress', icon: 'link', onClick: () => copyText(address()).then(() => toast(t('ui.common.copied'), 'success'), toast) },
        originJobs(app, ctx) || false,
        manage ? { label: 'webapps.duplicate', icon: 'copy', onClick: () => duplicate() } : false,
        manage && app.published && !sameValue(app.draft, app.published) ? { label: 'webapps.dropDraft', icon: 'undo', onClick: dropDraft } : false,
        manage && app.state === 'active' ? { label: 'webapps.withdraw', icon: 'pause', onClick: withdraw } : false,
        manage && app.state === 'withdrawn' ? { label: 'webapps.resume', icon: 'play', onClick: () => send('resume', 'webapps.resumedDone') } : false,
        manage ? null : false, manage ? { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: remove } : false].filter(x => x !== false)) });
      const parts = missingParts();
      const canPublish = manage && (app.state !== 'active' || parts.length > 0 || isDirty());
      replace(head, breadcrumb([{ text: t('webapps.nav.list'), href: ctx.listHref('/anwendungen') }, { text: app.name }]),
        pageHeader({
          title: app.name, icon: 'tiles', subtitle: h('span', { class: 'row' }, appState(app), app.publishedAt ? h('span', { class: 'muted small' }, t('webapps.publishedLine', { number: app.publishedNumber, date: fmt.dateTime(app.publishedAt), name: app.publishedBy?.name || '–' })) : null),
          actions: [app.state === 'active' ? { label: 'webapps.open', icon: 'external', focus: 'open', onClick: open } : null, canPublish ? { label: app.state === 'draft' ? 'webapps.publish' : 'webapps.publishAgain', icon: 'check', kind: 'primary', focus: 'publish', onClick: publish } : null, more],
        }),
        app.state === 'draft' ? notice('info', t('webapps.draftText')) : app.state === 'withdrawn' ? notice('warning', t('webapps.withdrawnState')) : parts.length ? notice('info', t('webapps.unpublished', { parts: parts.join(', ') })) : null,
        app.hints.length ? h('div', { class: 'stack hints' }, app.hints.map(x => notice(x.severity, t(x.text.key, x.text.args)))) : null);
    }

    // ----- Reiter -----
    const mask = maskPanel({ editable: manage, change, connections: loadConnections });
    const people = membersPanel({
      app: () => app, editable: manage, signal: ctx.signal, printerName: (id) => reference(id)?.name || t('webapps.goneName'), learn: (items) => learn('printer', items), fields: () => fieldNames(),
      // Berechtigte gelten sofort; ein offener Entwurf bleibt dabei unangetastet
      saved: (next) => apply(next, true),
    });
    const fieldNames = () => variables.items.map(v => ({ name: v.name, label: draft.fields.find(f => f.name.toLowerCase() === v.name.toLowerCase())?.label || v.label || v.name }));
    const panels = { basis: h('div', { class: 'stack' }, card({ title: t('webapps.part.about'), body: about }), sourceBox, card({ title: t('webapps.part.printers'), body: h('div', { class: 'stack' }, modes, printerBox) })), maske: mask, ablauf: card({ body: flow }), personen: people };
    const show = (id) => { for (const [k, p] of Object.entries(panels)) p.hidden = k !== id; };
    const start = panels[ctx.query.tab] ? ctx.query.tab : 'basis';
    const tabBar = tabs({ items: TABS, active: start, label: app.name, onChange: (id) => { ctx.setQuery({ tab: id === 'basis' ? null : id }); show(id); } });
    function drawAll() {
      keepFocus(head, drawHead, document.getElementById('main'));
      if (modes.raw().mode !== draft.printers.mode) modes.setValues({ mode: draft.printers.mode });
      drawSources();
      drawPrinters();
      mask.draw(draft, variables, { ...names, ...app.references });
      people.draw();
      bar.update();
    }

    const refresh = async () => {
      await saving?.catch(() => null); // Fehler zeigt das Speichern selbst
      try {
        const next = await api.get(url, { signal: ctx.signal, background: true });
        if (next.version === app.version) return;
        if (isDirty()) bar.outdated(); else apply(next);
      } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    };
    ctx.onDispose(live.on('webapps', (d) => { if (d?.id === app.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    if (manage) await loadConnections().catch(() => null);
    await Promise.all([loadVariables(), loadAllowed()]);
    drawAll();
    el.append(head, tabBar, ...Object.values(panels), bar);
    show(start);
  },
};

