// SPDX-License-Identifier: MIT
// Freigabeabläufe: Liste, Anlegen aus einer Vorlage, Bearbeiten als Grafik und Tabelle.

import { t, h, replace, api, seg, ago, breadcrumb, button, can, card, chip, confirm, dataList, dialog, emptyState, form, has, icon, isAbort, keepFocus, live, notice, pageHeader, personPicker, prompt, registerSearch, sameValue, saveBar, shownName, table, toast } from '../kit.js';
import { STEP_TONE, folderHref, ROOT } from '../library.js';
import { newStepId, passed, placeOf, problems } from '../workflow.js';
import { STATUS_ICON, WORKFLOWS, freeAddress, stepChip, toRecipients, workflowAbout, workflowHref } from './approval-common.js';
import { workflowGraph } from './approval-graph.js';
import { checked, throwRest } from './security-users.js';

registerSearch({
  id: 'workflows', order: 60, label: 'approval.workflows.title', icon: 'check', permission: 'approval.view',
  search: async (q, signal) => (await api.get('/approval/workflows', { query: { q, limit: 5 }, signal, background: true })).items.map(w => ({ title: shownName(w), sub: workflowAbout(w), href: workflowHref(w.id) })),
});

/** Weg bis zur Freigabe als kurze Kette. */
const chain = (w) => h('span', { class: 'flow-chain' }, passed(w.steps, w.steps[0].id).map((s, i) => [i ? icon('chevronRight', { size: 12 }) : null, chip(shownName(s), { tone: STEP_TONE[s.status] })]));

async function create(ctx) {
  let items;
  try { ({ items } = await api.get('/approval/workflows', { query: { limit: 200 } })); } catch (e) { toast(e); return; }
  items.sort((a, b) => Number(b.builtIn) - Number(a.builtIn));
  const f = form({ values: { source: items[0]?.id }, fields: [
    { name: 'name', type: 'text', label: 'approval.workflow.name', maxLength: 80, placeholder: 'approval.workflow.namePlaceholder' },
    { name: 'source', type: 'radio', label: 'approval.workflow.source', cards: true, options: items.map(w => ({ value: w.id, text: shownName(w), helpText: workflowAbout(w) })) },
  ] });
  const r = await dialog({
    title: t('approval.workflow.create'), icon: 'check', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text muted' }, t('approval.workflow.createHelp')), f),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await api.post('/approval/workflows/' + seg(v.values.source) + '/copy', { name: v.values.name }); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
  if (r) { toast(t('approval.workflow.created', { name: r.name }), 'success'); ctx.navigate(workflowHref(r.id)); }
}

async function copy(ctx, w) {
  const name = await prompt({ title: t('approval.workflow.copy'), label: 'approval.workflow.name', value: t('approval.workflow.copyName', { name: shownName(w) }), confirmLabel: 'approval.workflow.copy' });
  if (!name) return;
  try { const r = await api.post('/approval/workflows/' + seg(w.id) + '/copy', { name }); toast(t('approval.workflow.created', { name: r.name }), 'success'); ctx.navigate(workflowHref(r.id)); } catch (e) { toast(e.fields?.name ? t(e.fields.name[0].key, e.fields.name[0].args) : e, 'error'); }
}

async function remove(w) {
  if (!await confirm({ title: t('approval.workflow.delete'), text: t('approval.workflow.deleteText', { name: shownName(w) }), confirmLabel: 'ui.common.delete', danger: true })) return false;
  await api.del('/approval/workflows/' + seg(w.id), { version: w.version });
  toast(t('approval.workflow.deleted', { name: shownName(w) }), 'success');
  return true;
}

const list = {
  id: 'approval.workflows', route: '/freigabe/ablaeufe', nav: { section: 'templates', label: 'approval.workflows.title', icon: 'swap', order: 40, permission: 'approval.view' },
  render(el, ctx) {
    const manage = can('approval.manage');
    const rows = dataList({
      id: 'workflows', ctx, path: '/approval/workflows', live: 'approval', sort: 'name', name: shownName, href: (w) => workflowHref(w.id), label: t('approval.workflows.title'),
      columns: [
        { key: 'name', label: 'approval.workflow.name', primary: true, sort: true, minWidth: 240, wrap: true, render: (w) => h('span', { class: 'cell-lines' }, h('span', {}, shownName(w)), workflowAbout(w) ? h('span', { class: 'cell-under' }, workflowAbout(w)) : null) },
        { key: 'steps', label: 'approval.workflow.path', width: 440, wrap: true, hideBelow: 900, render: chain },
        { key: 'folders', label: 'approval.workflow.folders', width: 220, wrap: true, hideBelow: 640, render: (w) => (w.folders.length ? w.folders.slice(0, 2).map(f => f.path || t('library.root')).join(', ') + (w.folderCount > 2 ? ' +' + (w.folderCount - 2) : '') : h('span', { class: 'muted' }, t('approval.workflow.unused'))) },
        { key: 'updatedAt', label: 'library.field.updated', width: 140, sort: true, sortDesc: true, hidden: true, render: (w) => ago(w.updatedAt) },
      ],
      rowActions: manage ? (w) => [{ label: 'approval.workflow.copy', icon: 'copy', onClick: () => copy(ctx, w) }, w.builtIn ? null : { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: () => remove(w).catch(e => toast(e)) }].filter(Boolean) : undefined,
    });
    ctx.onQuery(rows.applyQuery);
    el.append(pageHeader({ title: t('approval.workflows.title'), subtitle: t('approval.workflows.intro'), actions: [manage && { label: 'approval.workflow.create', icon: 'plus', kind: 'primary', onClick: () => create(ctx) }] }), rows);
  },
};

// ---------- Bearbeiten ----------

const NOTIFY = ['next', 'list', 'none'];
const STATUS = ['inWork', 'locked', 'published'];
const RULES = ['wholeRun', 'lastChange', 'none'];
/** Zum Bearbeiten stehen die Namen in der Sprache der Person; der Schlüssel bleibt, solange niemand sie ändert. */
const open = (w) => ({ steps: w.steps.map(s => ({ ...s, name: shownName(s), recipients: [...s.recipients] })), transitions: w.transitions.map(x => ({ ...x, name: shownName(x), roleIds: [...x.roleIds] })) });
/** Geänderter Name: Der mitgelieferte gilt nicht mehr. */
const renamed = (item, name) => ({ name, nameKey: item.nameKey && has(item.nameKey) && t(item.nameKey) === name.trim() ? item.nameKey : null });

const detail = {
  id: 'approval.workflow', parent: 'approval.workflows', route: '/freigabe/ablaeufe/:id', permission: 'approval.view',
  async render(el, ctx) {
    const url = '/approval/workflows/' + seg(ctx.params.id);
    let [workflow, { items: roles }] = await Promise.all([api.get(url, { signal: ctx.signal }), api.get('/approval/roles', { signal: ctx.signal })]);
    const editable = can('approval.manage');
    let draft = open(workflow);
    /** Wohin Fassungen aus gelöschten Schritten gehen. */
    let replacements = {};
    let picked = {};
    let serverErrors = {};
    const roleName = (id) => shownName(roles.find(r => r.id === id)) || t('approval.editor.roleGone');
    const step = (id) => draft.steps.find(s => s.id === id);
    const shown = (w) => ({ name: shownName(w), description: workflowAbout(w) });
    const f = form({ values: shown(workflow), disabled: !editable, fields: [{ name: 'name', type: 'text', label: 'approval.workflow.name', maxLength: 80 }, { name: 'description', type: 'textarea', label: 'approval.workflow.description', rows: 2, maxLength: 500, optional: true }], onChange: () => bar.update() });
    const about = h('details', { class: 'card flow-about', open: !editable }, h('summary', {}, t('approval.workflow.about')), f);
    const head = h('div');
    const hints = h('div', { 'aria-live': 'polite' });
    const side = h('div', { class: 'aside-sticky' });
    const lists = h('div', { class: 'stack' });
    const picture = h('section', { class: 'card flow-picture' });
    const graph = workflowGraph({ label: t('approval.editor.graph'), onPick: (what) => pick(what, true) });
    const dirty = () => editable && (f.isDirty() || !sameValue(draft, open(workflow)));

    const bar = saveBar({
      ctx, isDirty: dirty, onReset: () => apply(workflow), onReload: async (keep) => {
        const [mine, texts, moved] = [draft, f.raw(), replacements];
        apply(await api.get(url, { signal: ctx.signal }));
        if (keep) { draft = mine; replacements = moved; f.setRaw(texts); redraw(); bar.update(); }
      },
      onSave: async () => {
        if (!checked(f, () => { about.open = true; })) return;
        const missing = problems(draft);
        if (missing.length) { show(missing[0]); throw t('approval.editor.fixFirst'); }
        const changed = f.changes();
        const body = { ...changed, ...(sameValue(draft, open(workflow)) ? {} : { steps: draft.steps, transitions: draft.transitions, replacements }) };
        const [sent, texts, moved] = [structuredClone(draft), f.raw(), { ...replacements }];
        try {
          const next = await api.patch(url, body, { version: workflow.version });
          const late = sameValue(draft, sent) && sameValue(f.raw(), texts) ? null : { draft, texts: f.raw(), replacements };
          const at = late && picked;
          keepFocus(side, () => {
            apply(next);
            if (!late) return;
            // Was seit dem Abschicken dazukam, bleibt offen; neue Schritte tragen jetzt die Kennung des Servers.
            const ids = new Map(sent.steps.map((s, i) => [s.id, next.steps[i]?.id ?? s.id]));
            const id = (x) => ids.get(x) ?? x;
            draft = { steps: late.draft.steps.map(s => ({ ...s, id: id(s.id) })), transitions: late.draft.transitions.map(x => ({ ...x, from: id(x.from), to: id(x.to) })) };
            replacements = Object.fromEntries(Object.entries(late.replacements).filter(([k, v]) => moved[k] !== v).map(([k, v]) => [id(k), id(v)]));
            for (const [k, v] of Object.entries(late.texts)) if (v !== texts[k]) f.setRaw({ [k]: v });
            picked = { ...at, step: at.step && id(at.step) };
            redraw();
            bar.update();
          });
          toast(t('ui.common.saved'), 'success');
        } catch (e) {
          if (e.key === 'approval.stepInUse' && step(e.args.stepId)) pick({ step: e.args.stepId }, true);
          const rest = f.setErrors(e);
          serverErrors = e.fields || {};
          const place = Object.keys(serverErrors).map(k => placeOf(k, draft)).find(p => p.step || p.transition != null);
          if (place) pick(place, true);
          if (!rest.length && Object.keys(serverErrors).length) return;
          throw rest.length ? [...new Set(rest)].join(' ') : e;
        }
      },
    });

    function apply(w) {
      workflow = w;
      draft = open(w);
      replacements = {};
      serverErrors = {};
      if (picked.step && !step(picked.step)) picked = {};
      if (picked.transition >= draft.transitions.length) picked = {};
      f.markSaved(shown(w));
      drawHead();
      redraw();
      bar.update();
    }
    function show(place) { pick(place, true); }
    function pick(what, focus) {
      picked = { step: what.step, transition: what.transition };
      drawGraph();
      drawSide();
      if (!focus) return;
      // Grafik und Eigenschaften zusammen ins Bild; auf schmalen Schirmen zählt das Formular
      const narrow = !matchMedia('(min-width: 1101px)').matches;
      if (narrow || side.getBoundingClientRect().top > innerHeight * 0.6) (narrow ? side : picture).scrollIntoView({ block: 'start', behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' });
      if (what.key) /** @type {HTMLElement} */ (side.querySelector('input, textarea, select'))?.focus({ preventScroll: true });
    }
    /** Etwas am Entwurf ist anders: Grafik, Tabelle und Hinweise folgen, das Formular mit dem Fokus bleibt stehen. */
    function changed(all) {
      serverErrors = {};
      drawGraph();
      drawLists();
      if (all) drawSide();
      bar.update();
    }
    function redraw() { drawGraph(); drawLists(); drawSide(); }

    function drawGraph() {
      const bad = problems(draft);
      graph.draw(draft, picked, bad);
      const say = (p) => (p.step ? shownName(step(p.step)) || t('approval.editor.unnamed') : p.transition != null ? shownName(draft.transitions[p.transition]) || t('approval.editor.unnamed') : null);
      replace(hints, bad.length && editable ? notice('warning', [h('strong', {}, t('approval.editor.problems')), h('ul', { class: 'result-list' }, bad.slice(0, 6).map((p) => {
        const name = say(p);
        return h('li', {}, name ? button({ text: name, size: 'small', kind: 'quiet', onClick: () => show(p) }) : null, h('span', {}, t(p.key)));
      }))]) : null);
    }

    function addStep() {
      const id = newStepId(draft.steps);
      const from = step(picked.step) || null;
      draft.steps = [...draft.steps, { id, name: t('approval.editor.newStep'), nameKey: null, status: 'locked', initial: false, signature: false, meaning: null, notify: 'next', recipients: [], recipientsOpen: false }];
      if (from) draft.transitions = [...draft.transitions, blank(from.id, id)];
      pick({ step: id }, false);
      changed(true);
      selectName();
    }
    /** Neuer Übergang: vorwärts muss es jemand anderes sein, einreichen und zurückgeben darf jeder mit der Rolle. */
    function blank(from, to) {
      const forward = step(from)?.status !== 'inWork' && step(to)?.status !== 'inWork';
      return { id: '', from, to, name: t('approval.editor.newTransition'), nameKey: null, roleIds: [], timed: false, otherPerson: forward ? 'wholeRun' : 'none', commentRequired: false };
    }
    function addTransition(from) {
      const start = from || picked.step || draft.steps[0].id;
      const free = draft.steps.find(s => s.id !== start && !draft.transitions.some(x => x.from === start && x.to === s.id));
      if (!free) { toast(t('approval.editor.allConnected'), 'info'); return; }
      draft.transitions = [...draft.transitions, blank(start, free.id)];
      pick({ transition: draft.transitions.length - 1 }, true);
      changed(true);
      selectName();
    }
    function selectName() {
      const input = /** @type {HTMLInputElement} */ (side.querySelector('input[type=text]'));
      input?.focus();
      input?.select();
    }
    async function dropStep(s) {
      // wie viele Fassungen stehen dort, auch aus schon gelöschten Schritten
      const from = [s.id, ...Object.keys(replacements).filter(k => replacements[k] === s.id)];
      const count = from.reduce((n, id) => n + (workflow.fileCounts[id] || 0), 0);
      const others = draft.steps.filter(x => x.id !== s.id && (x.status === 'published') === (s.status === 'published'));
      let target = null;
      if (count) {
        if (!others.length) { toast(t('approval.editor.noOther'), 'warning'); return; }
        const where = form({ values: { to: others[0].id }, fields: [{ name: 'to', type: 'select', label: 'approval.editor.moveTo', options: others.map(x => ({ value: x.id, text: shownName(x) })) }] });
        target = await dialog({
          title: t('approval.editor.deleteStep'), icon: 'trash', size: 'small', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('approval.editor.stepUsed', { name: shownName(s), count })), where),
          actions: [{ label: 'ui.common.cancel', value: null }, { label: 'approval.editor.deleteStep', kind: 'danger', submit: true, onClick: () => where.getValues().values.to }],
        }).closed;
        if (!target) return;
      }
      for (const id of from) if (target && (workflow.fileCounts[id] || id === s.id)) replacements[id] = target;
      draft.steps = draft.steps.filter(x => x !== s);
      draft.transitions = draft.transitions.filter(x => x.from !== s.id && x.to !== s.id);
      if (s.initial) { const next = draft.steps.findIndex(x => x.status === 'inWork'); if (next >= 0) draft.steps = draft.steps.map((x, i) => (i === next ? { ...x, initial: true, signature: false } : x)); }
      picked = {};
      changed(true);
    }
    function dropTransition(i) {
      draft.transitions = draft.transitions.filter((_, n) => n !== i);
      picked = {};
      changed(true);
    }

    // ----- Eigenschaften des Gewählten -----
    const people = (s) => s.recipients.map(r => (r.address ? { kind: 'address', id: r.address, name: r.address } : { kind: r.userId ? 'user' : r.groupId ? 'group' : 'role', id: r.userId || r.groupId || r.roleId, name: nameOfRecipient(r.userId || r.groupId || r.roleId) }));
    const added = {};
    const nameOfRecipient = (id) => { const n = added[id] || workflow.recipientNames[id]; return n == null ? t('approval.editor.recipientGone') : has(n) ? t(n) : n; };
    function recipientInput({ id, value, changed: done, describedBy, disabled }) {
      const picker = /** @type {any} */ (personPicker({
        id, labelledBy: id + '-label', describedBy, values: value || [], disabled, free: freeAddress, onChange: (v) => { for (const p of v) added[p.id] = p.name; done(); },
        search: async (q, signal) => {
          const found = await api.get('/principals', { query: { q, limit: 20 }, signal });
          const some = roles.filter(r => shownName(r).toLowerCase().includes(q.trim().toLowerCase())).slice(0, 5);
          return { items: [...found.items.filter(p => p.kind !== 'apiClient'), ...some.map(r => ({ id: r.id, kind: 'role', name: shownName(r), detail: t('approval.field.role') }))], more: found.more };
        },
      }));
      picker.getValue = picker.getValues;
      picker.setValue = picker.setValues;
      return picker;
    }
    /** Antworten des Servers an die Felder des Formulars. */
    const errorsFor = (props, prefix) => { const own = Object.entries(serverErrors).filter(([k]) => k === prefix || k.startsWith(prefix + '.')); if (own.length) props.setErrors({ fields: Object.fromEntries(own.map(([k, v]) => [k === prefix ? 'name' : k.slice(prefix.length + 1), v])) }); };

    function stepPanel(s) {
      const at = draft.steps.indexOf(s);
      const props = form({
        disabled: !editable, values: { name: s.name, status: s.status, initial: s.initial, signature: s.signature, meaning: s.meaning, notify: s.notify, recipients: people(s), recipientsOpen: s.recipientsOpen },
        fields: [
          { name: 'name', type: 'text', label: 'approval.step.name', maxLength: 80 },
          { name: 'status', type: 'radio', label: 'approval.step.status', options: STATUS.map(x => ({ value: x, icon: STATUS_ICON[x], label: 'approval.status.' + x, help: 'approval.status.' + x + 'Help' })) },
          { name: 'initial', type: 'bool', label: 'approval.step.initial', help: 'approval.step.initialHelp', locked: editable && s.initial, lockedHint: 'approval.step.initialLocked', visibleIf: (v) => v.status === 'inWork' },
          { name: 'signature', type: 'bool', label: 'approval.step.signature', help: 'approval.step.signatureHelp', visibleIf: (v) => !v.initial },
          { name: 'meaning', type: 'textarea', label: 'approval.step.meaning', help: 'approval.step.meaningHelp', rows: 2, maxLength: 500, optional: true, visibleIf: (v) => v.signature && !v.initial },
          { name: 'notify', type: 'radio', label: 'approval.step.notify', options: NOTIFY.map(x => ({ value: x, label: 'approval.notify.' + x, help: x === 'next' ? 'approval.notify.nextHelp' : undefined })) },
          { name: 'recipients', type: 'custom', label: 'approval.step.recipients', optional: true, hideOptional: true, control: recipientInput, visibleIf: (v) => v.notify === 'list' },
          { name: 'recipientsOpen', type: 'bool', label: 'approval.step.recipientsOpen', help: 'approval.step.recipientsOpenHelp', visibleIf: (v) => v.notify !== 'none' },
        ],
        onChange: (name) => {
          const v = props.raw();
          const i = draft.steps.findIndex(x => x.id === s.id);
          const now = draft.steps[i];
          const next = { ...now, ...renamed(s, v.name), status: v.status, initial: v.initial && v.status === 'inWork', signature: v.signature, meaning: v.meaning?.trim() || null, notify: v.notify, recipients: v.notify === 'list' ? toRecipients(v.recipients) : [], recipientsOpen: v.recipientsOpen && v.notify !== 'none' };
          if (next.initial) next.signature = false;
          // genau ein Anfang: Der neue löst den alten ab; gesperrte und freigegebene Schritte sind keiner
          draft.steps = draft.steps.map((x, n) => (n === i ? next : next.initial && x.initial ? { ...x, initial: false } : x));
          changed(name === 'initial' || (name === 'status' && now.initial !== next.initial));
        },
      });
      errorsFor(props, 'steps.' + at);
      const count = workflow.fileCounts[s.id] || 0;
      return card({ title: t('approval.step.title'), body: h('div', { class: 'stack' }, props, count ? h('p', { class: 'muted small' }, t('approval.step.files', { count })) : null, editable ? h('div', { class: 'row' },
        button({ label: 'approval.editor.transitionFrom', icon: 'arrowRight', size: 'small', onClick: () => addTransition(s.id) }), button({ label: 'approval.editor.deleteStep', icon: 'trash', size: 'small', kind: 'danger', disabled: draft.steps.length < 2, onClick: () => dropStep(s) })) : null) });
    }
    function transitionPanel(x, i) {
      const options = draft.steps.map(s => ({ value: s.id, text: shownName(s) || t('approval.editor.unnamed') }));
      const gone = x.roleIds.filter(id => !roles.some(r => r.id === id));
      const props = form({
        disabled: !editable, values: { ...x },
        fields: [
          { name: 'name', type: 'text', label: 'approval.transition.name', help: 'approval.transition.nameHelp', maxLength: 80 },
          { name: 'from', type: 'select', label: 'approval.transition.from', options, width: 'half' }, { name: 'to', type: 'select', label: 'approval.transition.to', options, width: 'half' },
          { name: 'roleIds', type: 'multi', label: 'approval.transition.roles', help: 'approval.transition.rolesHelp', options: [...roles.filter(r => r.active || x.roleIds.includes(r.id)).map(r => ({ value: r.id, text: shownName(r), helpText: r.members ? undefined : t('approval.transition.noMembers') })), ...gone.map(id => ({ value: id, text: roleName(id) }))] },
          { name: 'otherPerson', type: 'radio', label: 'approval.transition.otherPerson', options: RULES.map(r => ({ value: r, label: 'approval.rule.' + r, help: 'approval.rule.' + r + 'Help' })) },
          { name: 'timed', type: 'bool', label: 'approval.transition.timed', help: 'approval.transition.timedHelp' },
          { name: 'commentRequired', type: 'bool', label: 'approval.transition.comment', help: 'approval.transition.commentHelp' },
        ],
        onChange: () => {
          const v = props.raw();
          draft.transitions = draft.transitions.map((y, n) => (n === i ? { ...y, ...renamed(x, v.name), from: v.from, to: v.to, roleIds: v.roleIds, otherPerson: v.otherPerson, timed: v.timed, commentRequired: v.commentRequired } : y));
          changed();
        },
      });
      errorsFor(props, 'transitions.' + i);
      return card({ title: t('approval.transition.title'), body: h('div', { class: 'stack' }, props, editable ? h('div', {}, button({ label: 'approval.editor.deleteTransition', icon: 'trash', size: 'small', kind: 'danger', onClick: () => dropTransition(i) })) : null) });
    }
    function drawSide() {
      const s = step(picked.step);
      const x = draft.transitions[picked.transition];
      replace(side, s ? stepPanel(s) : x ? transitionPanel(x, picked.transition) : card({ title: t('approval.editor.nothing'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t(editable ? 'approval.editor.nothingHelp' : 'approval.editor.nothingRead')),
        h('ul', { class: 'flow-legend' }, STATUS.map(v => h('li', { class: 'tone-' + v }, icon(STATUS_ICON[v], { size: 16 }), h('span', {}, h('strong', {}, t('approval.status.' + v)), h('span', { class: 'muted small' }, t('approval.status.' + v + 'Help'))))))) }));
    }

    // ----- Tabelle -----
    function drawLists() {
      const link = (text, what) => h('button', { type: 'button', class: 'btn-link', onclick: () => pick(what, true) }, text || t('approval.editor.unnamed'));
      const rules = (x) => [x.otherPerson === 'none' ? null : t('approval.rule.' + x.otherPerson), x.timed ? t('approval.transition.timedShort') : null, x.commentRequired ? t('approval.transition.commentShort') : null].filter(Boolean);
      replace(lists,
        card({ title: t('approval.editor.transitions'), body: draft.transitions.length ? table({
          rows: draft.transitions.map((x, i) => ({ ...x, index: i })), key: (x) => String(x.index), filter: false,
          columns: [
            { key: 'name', label: 'approval.transition.title', wrap: true, render: (x) => link(shownName(x), { transition: x.index }), value: (x) => shownName(x) },
            { key: 'path', label: 'approval.transition.path', wrap: true, value: (x) => shownName(step(x.from)) + ' → ' + shownName(step(x.to)) },
            { key: 'roles', label: 'approval.transition.roles', wrap: true, value: (x) => x.roleIds.map(roleName).join(', ') || '–' },
            { key: 'rules', label: 'approval.transition.rules', wrap: true, value: (x) => rules(x).join(' · ') || '–' },
          ],
        }) : emptyState({ icon: 'arrowRight', title: t('approval.editor.noTransitions'), compact: true }) }),
        card({ title: t('approval.editor.steps'), body: table({
          rows: draft.steps, key: (s) => s.id, filter: false,
          columns: [
            { key: 'name', label: 'approval.step.title', wrap: true, render: (s) => link(shownName(s), { step: s.id }), value: (s) => shownName(s) },
            { key: 'status', label: 'approval.step.status', wrap: true, render: (s) => h('span', { class: 'row' }, stepChip({ ...s, nameKey: null, name: t('approval.status.' + s.status) }), s.initial ? chip(t('approval.editor.start')) : null, s.signature ? chip(t('approval.step.signature'), { icon: 'edit' }) : null), value: (s) => t('approval.status.' + s.status) },
            { key: 'notify', label: 'approval.step.notify', wrap: true, value: (s) => t('approval.notify.' + s.notify) },
            { key: 'files', label: 'approval.step.filesShort', align: 'end', value: (s) => workflow.fileCounts[s.id] || 0 },
          ],
        }) }),
        card({ title: t('approval.workflow.folders'), body: workflow.folders.length ? h('ul', { class: 'plain-list' }, workflow.folders.map(p => h('li', {}, h('a', { href: folderHref(p.id || ROOT) }, p.path || t('library.root')))), workflow.folderCount > workflow.folders.length ? h('li', { class: 'muted' }, t('approval.workflow.moreFolders', { count: workflow.folderCount - workflow.folders.length })) : null) : h('p', { class: 'muted' }, t('approval.workflow.unusedHelp')) }));
    }

    function drawHead() {
      ctx.title(shownName(workflow));
      replace(head, breadcrumb([{ text: t('approval.workflows.title'), href: ctx.listHref('/freigabe/ablaeufe') }, { text: shownName(workflow) }]),
        pageHeader({ title: shownName(workflow), icon: 'swap', subtitle: h('span', { class: 'row' }, workflow.builtIn ? chip(t('approval.workflow.builtIn')) : null, t('approval.workflow.usedIn', { count: workflow.folderCount })), actions: editable ? [
          { label: 'approval.workflow.copy', icon: 'copy', focus: 'copy', onClick: () => copy(ctx, workflow) },
          workflow.builtIn ? null : { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: async () => { try { if (await remove(workflow)) { ctx.guard(() => false); ctx.navigate(WORKFLOWS); } } catch (e) { toast(e); } } }].filter(Boolean) : [] }));
    }
    const refresh = async () => {
      try {
        const w = await api.get(url, { signal: ctx.signal, background: true });
        if (w.version !== workflow.version) { if (bar.isDirty()) bar.outdated(); else apply(w); } else { workflow = { ...workflow, folders: w.folders, folderCount: w.folderCount, fileCounts: w.fileCounts }; drawLists(); }
      } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    };
    ctx.onDispose(live.on('approval', refresh));
    ctx.onDispose(live.onResync(refresh));

    drawHead();
    redraw();
    bar.update();
    replace(picture, h('div', { class: 'card-head' }, h('h2', { class: 'card-title' }, t('approval.editor.graph')), editable ? h('div', { class: 'row' }, button({ label: 'approval.editor.addStep', icon: 'plus', size: 'small', onClick: addStep }), button({ label: 'approval.editor.addTransition', icon: 'arrowRight', size: 'small', onClick: () => addTransition() })) : null), graph, hints);
    el.append(head, picture, h('div', { class: 'with-aside aside-wide flow-editor' }, h('div', { class: 'stack' }, lists, about), side), bar);
  },
};

export default [list, detail];
