// SPDX-License-Identifier: MIT
// Eine Automatik: Zustand und Zahlen, ihre Ausführungen, der Aufbau zum Ändern und frühere Stände.

import {
  t, h, replace, api, seg, can, live, fmt, debounce, button, menu, card, form, saveBar, tabs, breadcrumb, pageHeader, notice, chip, stat, ago, table, confirm, errorText, errorNotice, isAbort, keepFocus, loading, setBusy, toast,
} from '../kit.js';
import { complete, sectionOf } from '../automation-model.js';
import { LIST, RUNS, askMode, automationState, control, copyAutomation, deleteAutomation, sourceLine } from './automation-common.js';
import { draftState, formatSection, replySection, rulesSection, saveDraft, sourceSection, step } from './automation-editor.js';
import { previewCard, printSection } from './automation-print.js';
import { runList } from './automation-runs.js';
import { originJobs } from './history-common.js';
import { loadTargets } from './printing-common.js';

export default {
  id: 'automation.detail', parent: 'automation.list', route: LIST + '/:id', permission: 'automation.view',
  async render(el, ctx) {
    const url = '/automations/' + seg(ctx.params.id);
    let automation = await api.get(url, { signal: ctx.signal });
    const edit = can('automation.manage');
    const steer = can('automation.control');
    const { beispiel } = ctx.query;
    const head = h('div');
    const banner = h('div', { class: 'stack printer-notices' });
    const facts = h('div', { class: 'stats' });
    const panel = h('div');
    let builder = null;
    ctx.title(automation.name);

    const on = () => ['running', 'problem'].includes(automation.state);
    const incomplete = () => Object.keys(automation.problems || {}).length;

    /** Neuer Stand vom Server; der Aufbau übernimmt ihn, solange dort nichts Ungespeichertes steht. */
    function apply(next, keep = false) {
      automation = next;
      ctx.title(next.name);
      keepFocus(head, drawHead, document.getElementById('main'));
      builder?.apply(next, keep);
    }
    const act = (action, body) => async () => { const next = await control(automation, action, body); if (next) apply(next, true); };

    async function start() {
      const mode = await askMode({ title: t('automation.startTitle', { name: automation.name }), text: t('automation.startText') });
      if (mode) await act('start', { trial: mode === 'trial' })();
    }

    /** Der Entwurf wird zum aktiven Stand; vorher wird Ungespeichertes gespeichert. */
    async function activate() {
      if (builder?.isDirty()) { await builder.save(); if (builder.isDirty()) return; }
      if (incomplete()) { show('build'); builder.showOpen(); return; }
      const mode = await askMode({ title: t('automation.activateTitle', { name: automation.name }), text: t(automation.activeNumber ? 'automation.activateText' : 'automation.activateFirst') });
      if (!mode) return;
      try {
        apply(await api.post(url + '/activate', { version: automation.version, trial: mode === 'trial' }));
        toast(t('automation.done.' + mode, { name: automation.name }), 'success');
        show('runs');
      } catch (e) {
        if (e.fields && builder) { show('build'); builder.showErrors(e.fields); }
        toast(e);
      }
    }

    async function discard() {
      if (!await confirm({ title: t('automation.action.discard'), text: t('automation.discardText'), confirmLabel: 'automation.action.discard', danger: true })) return;
      const next = await control(automation, 'discard', { version: automation.version });
      if (next) apply(next);
    }

    function drawHead() {
      const a = automation;
      const more = [
        edit ? { label: 'automation.action.copy', icon: 'copy', onClick: () => copyAutomation(a, ctx) } : null,
        { label: 'automation.nav.runs', icon: 'history', onClick: () => ctx.navigate('#' + RUNS + '?automation=' + seg(a.id)) },
        originJobs(a, ctx) || undefined,
        edit ? null : undefined, edit ? { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: async () => { if (await deleteAutomation(a)) { ctx.guard(() => false); ctx.navigate(ctx.listHref(LIST)); } } } : undefined,
      ].filter((x, i) => x !== undefined && (x || i));
      const moreButton = button({ icon: 'more', title: 'ui.table.moreActions', focus: 'more', attrs: { 'aria-haspopup': 'menu' }, onClick: () => menu(moreButton, more) });
      const fresh = a.hasChanges || !a.activeNumber;
      replace(head, breadcrumb([{ text: t('automation.nav.list'), href: ctx.listHref(LIST) }, { text: a.name }]), pageHeader({
        title: a.name, icon: 'automation', subtitle: h('span', { class: 'row' }, automationState(a), h('span', { class: 'muted' }, sourceLine(a)), a.description ? h('span', { class: 'muted' }, a.description) : null),
        actions: [
          steer && on() ? { label: 'automation.action.stop', icon: 'pause', focus: 'power', onClick: act('stop') } : null,
          steer && a.state === 'stopped' ? { label: 'automation.action.start', icon: 'play', focus: 'power', kind: fresh ? undefined : 'primary', onClick: start } : null,
          edit && fresh ? { label: 'automation.action.activate', icon: 'check', kind: 'primary', focus: 'activate', onClick: activate } : null, moreButton].filter(Boolean),
      }));
      const open = incomplete();
      replace(banner,
        a.problem && on() ? notice('error', h('div', {}, h('p', {}, h('strong', {}, t('automation.problem')), ' ', errorText(a.problem)), h('p', { class: 'small' }, t('automation.problemRetry', { at: fmt.dateTime(a.problemAt) })))) : null,
        a.errors ? notice('warning', t('automation.errorsText', { count: a.errors }), steer ? { label: 'automation.action.acknowledge', onClick: act('acknowledge') } : undefined) : null,
        a.trial && on() ? notice('info', t('automation.trialRunning'), steer ? { label: 'automation.action.goLive', onClick: async () => { if (await confirm({ title: t('automation.action.goLive'), text: t('automation.goLiveText'), confirmLabel: 'automation.action.goLive' })) await act('start', { trial: false })(); } } : undefined) : null,
        a.hasChanges && a.activeNumber ? notice('info', t('automation.changesText'), edit ? { label: 'automation.action.discard', onClick: discard } : undefined) : null,
        !a.activeNumber ? notice('info', t(open ? 'automation.draftOpen' : 'automation.draftReady')) : null);
      replace(facts,
        stat({ label: t('automation.stat.runs'), value: fmt.integer(a.today.runs) }), stat({ label: t('automation.stat.labels'), value: fmt.integer(a.today.labels) }),
        stat({ label: t('automation.stat.failed'), value: fmt.integer(a.today.failed), tone: a.today.failed ? 'critical' : undefined }), stat({ label: t('automation.field.waiting'), value: fmt.integer(a.waiting) }),
        stat({ label: t('automation.field.lastRun'), value: h('span', { class: 'stat-text' }, ago(a.lastRunAt, t('automation.never'))) }));
      facts.hidden = !a.activeNumber;
    }

    // ---- Aufbau ----

    async function buildPanel(box) {
      box.append(loading());
      const [options, targets] = await Promise.all([api.get('/automations/options', { signal: ctx.signal }), loadTargets(ctx.signal).catch(() => [])]);
      let dirty = false;
      let bar = null;
      /** Zählt die Eingaben, damit nach dem Speichern offen bleibt, was währenddessen dazukam. */
      let edits = 0;
      const mark = () => { dirty = true; edits++; bar?.update(); };
      const state = draftState({ ctx, automation, options, definition: complete(automation.definition, options), runId: beispiel, onChange: mark });
      state.targets = targets;
      state.keyChanged = (next) => { automation = next; keepFocus(head, drawHead); };
      const open = h('div');
      const general = form({ columns: 2, values: automation, fields: [{ name: 'name', type: 'text', label: 'automation.field.name', maxLength: 100 }, { name: 'description', type: 'text', label: 'automation.field.description', optional: true, hideOptional: true, maxLength: 1000 }], onChange: mark });

      /** Was zum Aktivieren noch fehlt, als Liste zum Anspringen. */
      function drawOpen() {
        const items = Object.entries(automation.problems || {});
        replace(open, items.length ? notice('warning', h('div', {}, h('p', {}, t('automation.open.title', { count: items.length })), h('ul', { class: 'plain-list small' }, items.slice(0, 20).map(([path, list]) => {
          const place = state.placeOf(path);
          return h('li', {}, button({ kind: 'ghost', size: 'small', className: 'open-item', text: [t('automation.section.' + sectionOf(path)), place?.label].filter(Boolean).join(' › '), onClick: () => { state.placeOf(path)?.focus(); } }), ': ', list.map(x => t(x.key, x.args)).join(' '));
        })))) : null);
        state.setErrors(automation.problems);
      }
      async function save() {
        const { ok, values } = general.getValues();
        if (!ok || !state.valid()) return false;
        const [sent, before] = [general.raw(), edits];
        try { await saveDraft(state, { name: values.name, description: values.description || null }); } catch (e) {
          if (!e.fields) throw e;
          const rest = state.setErrors(e.fields, true);
          for (const [k, list] of Object.entries(rest)) if (general.input(k)) { general.setError(k, [list].flat().map(x => t(x.key, x.args)).join(' ')); delete rest[k]; }
          if (Object.keys(rest).length) throw e;
          return false;
        }
        automation = state.automation;
        dirty = edits !== before;
        general.settle(sent);
        general.rebase(automation);
        toast(t('ui.common.saved'), 'success');
        keepFocus(head, drawHead);
        drawOpen();
        bar.update();
        return true;
      }
      const take = (next, keep) => {
        automation = next;
        if (keep && dirty) { state.automation = next; return; }
        dirty = false;
        state.runId = null;
        state.apply(next);
        general.reset(next);
        general.markSaved();
        drawOpen();
        bar.update();
      };
      const sections = [['source', sourceSection(state)], ['format', formatSection(state)], ['print', printSection(state, { targets })], ['reply', replySection(state)], ['rules', rulesSection(state)]];
      bar = saveBar({ ctx, isDirty: () => dirty, onSave: save, onReset: () => take(automation), onReload: async (keep) => { const next = await api.get(url, { signal: ctx.signal }); take(next, keep); keepFocus(head, drawHead); } });
      replace(box, h('div', { class: 'stack' }, open, card({ body: general }), h('div', { class: 'with-aside aside-wide' }, h('div', { class: 'stack' }, sections.map(([id, x], i) => step(i + 1, id, x))), h('div', { class: 'aside-sticky' }, previewCard(state)))), bar);
      drawOpen();
      state.load();
      builder = {
        isDirty: () => dirty, save: () => bar.save(), showOpen: () => { drawOpen(); state.setErrors(automation.problems, true); }, showErrors: (fields) => state.setErrors(fields, true),
        apply(next, keep) { if (dirty && next.version !== state.automation.version && !keep) bar.outdated(); else if (!dirty && next.version !== state.automation.version) take(next); else state.automation = next; },
      };
    }

    // ---- Stände ----

    async function versionPanel(box) {
      box.append(loading());
      const { items } = await api.get(url + '/versions', { signal: ctx.signal });
      replace(box, card({ title: t('automation.tab.versions'), body: [h('p', { class: 'muted card-intro' }, t('automation.version.help')), items.length ? table({
        label: t('automation.tab.versions'), filter: false, rows: items, key: 'number', columns: [
          { key: 'number', label: 'automation.run.version', width: 160, sortable: false, render: (v) => h('span', { class: 'row' }, t('automation.version.number', { number: v.number }), v.active ? chip(t('automation.version.active'), { tone: 'good' }) : null) },
          { key: 'createdAt', label: 'automation.version.at', width: 180, sortable: false, render: (v) => fmt.dateTime(v.createdAt) },
          { key: 'createdBy', label: 'automation.version.by', width: 180, sortable: false, render: (v) => v.createdBy?.name },
          { key: 'actions', text: '', width: 170, sortable: false, render: (v) => (edit ? button({ label: 'automation.version.restore', size: 'small', onClick: (e) => restore(v, e.currentTarget) }) : null) },
        ] }) : h('p', { class: 'muted' }, t('automation.version.none'))] }));
    }
    async function restore(version, btn) {
      if (builder?.isDirty()) { toast(t('automation.version.saveFirst'), 'warning'); return; }
      if (automation.hasChanges && !await confirm({ title: t('automation.version.restore'), text: t('automation.discardText'), confirmLabel: 'automation.version.restore', danger: true })) return;
      setBusy(btn, true);
      try { apply(await api.post(`${url}/versions/${version.number}/restore`, { version: automation.version })); toast(t('automation.version.restored', { number: version.number }), 'success'); show('build'); } catch (e) { toast(e); } finally { setBusy(btn, false); }
    }

    // ---- Reiter ----

    const boxes = {};
    const makers = { runs: (box) => { box.append(runList(ctx, { automation })); }, build: buildPanel, versions: versionPanel };
    const items = [{ id: 'runs', label: 'automation.nav.runs', icon: 'history' }, edit ? { id: 'build', label: 'automation.tab.build', icon: 'edit' } : null, { id: 'versions', label: 'automation.tab.versions', icon: 'layers' }].filter(Boolean);
    const usual = edit && (beispiel || !automation.activeNumber) ? 'build' : 'runs';
    const wanted = (q) => (items.some(x => x.id === q.tab) ? q.tab : usual);
    const bar = tabs({ items, active: wanted(ctx.query), label: automation.name, onChange: (id) => { ctx.setQuery({ tab: id === usual ? null : id }); open(id); } });
    function open(id) {
      // Stände ändern sich beim Aktivieren; der Aufbau bleibt mit seinen Eingaben stehen.
      if (id === 'versions') { boxes[id]?.remove(); delete boxes[id]; }
      if (!boxes[id]) {
        const box = boxes[id] = h('div', { role: 'tabpanel', 'aria-label': t(items.find(x => x.id === id).label) });
        panel.append(box);
        Promise.resolve(makers[id](box)).catch(e => { if (!isAbort(e)) replace(box, errorNotice(e)); });
      }
      for (const [key, box] of Object.entries(boxes)) box.hidden = key !== id;
    }
    const show = (id) => { bar.select(id); ctx.setQuery({ tab: id === usual ? null : id }); open(id); };

    const again = debounce(async () => { try { const next = await api.get(url, { signal: ctx.signal, background: true }); apply(next); } catch (e) { if (!isAbort(e)) console.warn(e); } }, 600);
    ctx.onDispose(live.on('automation', (e) => { if (!e?.id || e.id === automation.id) again(); }));
    ctx.onDispose(live.onResync(again));
    ctx.onDispose(() => again.cancel());
    el.append(head, banner, facts, bar, panel);
    drawHead();
    open(wanted(ctx.query));
    ctx.onQuery((q) => { bar.select(wanted(q)); open(wanted(q)); });
  },
};
