// SPDX-License-Identifier: MIT
// Abgleich zwischen Servern: woher dieser Server holt, wer von ihm holen darf, und die Zugänge dafür.

import {
  t, h, replace, api, seg, ago, breadcrumb, button, card, confirm, dataList, dialog, errorNotice, form, fmt, icon, isAbort, keepFocus, kv, live, debounce, notice, pageHeader, registerCommand, registerSearch, saveBar, setBusy, statusDot, store, table, tabs, toast, wizard,
} from '../kit.js';
import { environmentBadge } from '../session.js';
import { throwRest } from './security-users.js';
import { dayNames } from './automation-editor.js';
import {
  SYNC, errorNote, folderListField, folderNames, mappingEditor, partList, partOptions, partnerHref, partsOf, partsText, remoteFolderField, runHref, runState, scheduleText, sourceHref, sourceState, targetField,
} from './exchange-common.js';

registerCommand({ id: 'exchange.addSource', label: 'exchange.source.add', icon: 'download', permission: 'operations.sync', run: () => { location.hash = '#' + SYNC + '/quelle-neu'; } });

registerSearch({
  id: 'exchange.sync', order: 80, label: 'ui.nav.sync', icon: 'swap', permission: 'operations.sync',
  search: async (q, signal) => {
    const [from, to] = await Promise.all(['/sync/sources', '/sync/partners'].map(path => api.get(path, { query: { q, limit: 5 }, signal, background: true })));
    return [...from.items.map(s => ({ title: s.name, sub: t('ui.usage.kind.syncSource'), href: sourceHref(s.id) })), ...to.items.map(p => ({ title: p.name, sub: t('ui.usage.kind.syncPartner'), href: partnerHref(p.id) }))];
  },
});

/** Startet den Vergleich und öffnet die Vorschau. */
export async function compare(ctx, sourceId) {
  try { const run = await api.post('/sync/sources/' + seg(sourceId) + '/preview'); ctx.navigate(runHref(run.id)); } catch (e) { toast(e); }
}

/** Zeigt den Schlüssel, bis man bestätigt, ihn zu haben. */
function showKey(name, key) {
  return dialog({
    title: t('exchange.partner.newKey', { name }), icon: 'key', dismissable: false, isDirty: () => true,
    body: h('div', { class: 'stack' }, notice('warning', t('exchange.partner.keyOnce')), kv([
      { label: t('exchange.source.url'), value: location.origin, copy: true }, { label: t('exchange.source.key'), value: h('code', { class: 'mono', dataset: { secret: 'key' } }, key), copy: key }]),
    h('p', { class: 'muted small' }, t('exchange.partner.keyUse'))),
    actions: [{ label: 'exchange.partner.keySaved', kind: 'primary', submit: true, value: true }],
  }).closed;
}

// ---------- Zugänge für andere ----------

const partnerFields = (names) => [
  { name: 'name', type: 'text', label: 'exchange.partner.name', maxLength: 100, help: 'exchange.partner.nameHelp', example: t('exchange.partner.nameExample'), wide: true },
  { name: 'scope', type: 'radio', label: 'exchange.partner.scope', wide: true, options: [{ value: 'all', label: 'exchange.scope.all', help: 'exchange.partner.allHelp' }, { value: 'some', label: 'exchange.scope.some' }] },
  { name: 'folderIds', type: 'custom', label: 'exchange.partner.folders', wide: true, visibleIf: (v) => v.scope === 'some', control: folderListField(names) },
  { name: 'parts', type: 'multi', label: 'exchange.partner.parts', optional: true, hideOptional: true, wide: true, help: 'exchange.partner.partsHelp', options: partOptions() },
  { name: 'networks', type: 'chips', label: 'security.apiClient.networks', example: '10.0.0.5', optional: true, wide: true, help: 'exchange.partner.networksHelp' },
  { name: 'expiresAt', type: 'datetime', label: 'security.apiClient.expires', optional: true },
];
const partnerValues = (p) => ({ name: p.name, scope: p.folders ? 'some' : 'all', folderIds: p.folders?.map(f => f.id) ?? [], parts: partList(p.parts), networks: p.networks, expiresAt: p.expiresAt });
/** Eingaben als Anfrage; beim Ändern nur, was sich geändert hat. */
function partnerInput(v, changes) {
  const keys = changes ?? Object.keys(v);
  const out = {};
  for (const k of ['name', 'networks', 'expiresAt']) if (keys.includes(k)) out[k] = v[k];
  if (keys.includes('parts')) out.parts = partsOf(v.parts);
  if (keys.includes('scope') || keys.includes('folderIds')) out.folderIds = v.scope === 'some' ? v.folderIds : null;
  return out;
}
const partnerState = (p) => (p.expired ? statusDot('critical', t('security.apiClient.expired')) : p.enabled ? statusDot('good', t('security.status.active')) : statusDot('off', t('security.status.disabled')));

async function createPartner(ctx) {
  try {
    const f = form({ columns: 2, values: { scope: 'all', parts: [] }, fields: partnerFields(await folderNames(ctx.signal)) });
    const r = await dialog({
      title: t('exchange.partner.add'), icon: 'key', size: 'wide', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('exchange.partner.intro')), f),
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'exchange.partner.create', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        try { return await api.post('/sync/partners', partnerInput(v.values)); } catch (e) { return throwRest(f, e); }
      } }],
    }).closed;
    if (!r) return;
    await showKey(r.partner.name, r.key);
    ctx.navigate(partnerHref(r.partner.id));
  } catch (e) { if (!isAbort(e)) toast(e); }
}

const partner = {
  id: 'exchange.partner', parent: 'exchange.sync', route: SYNC + '/zugang/:id', permission: 'operations.sync', narrow: true,
  async render(el, ctx) {
    const url = '/sync/partners/' + seg(ctx.params.id);
    const names = await folderNames(ctx.signal);
    let item = await api.get(url, { signal: ctx.signal });
    const know = () => { for (const x of item.folders || []) if (x.path != null) names.set(x.id, x.path); };
    know();
    ctx.title(item.name);
    const f = form({ columns: 2, values: partnerValues(item), fields: partnerFields(names), onChange: () => bar.update() });
    const bar = saveBar({
      ctx, isDirty: f.isDirty, onReset: f.reset, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
      onSave: async () => {
        const v = f.getValues();
        if (!v.ok) return;
        const sent = f.raw();
        try { const next = await api.patch(url, partnerInput(v.values, Object.keys(f.changes())), { version: item.version }); f.settle(sent); apply(next, true); toast(t('ui.common.saved'), 'success'); } catch (e) { throwRest(f, e); }
      },
    });
    const head = h('div');
    function apply(next, keep = false) {
      item = next;
      know();
      if (keep) f.rebase(partnerValues(item)); else f.markSaved(partnerValues(item));
      bar.update();
      draw();
    }
    const draw = () => keepFocus(head, () => replace(head, breadcrumb([{ text: t('ui.nav.sync'), href: '#' + SYNC }, { text: item.name }]), pageHeader({
      title: item.name, icon: 'key', subtitle: h('span', { class: 'row' }, partnerState(item), t('exchange.partner.subtitle')), actions: [
        { label: 'exchange.partner.renew', icon: 'key', focus: 'renew', onClick: renew },
        { label: item.enabled ? 'security.disable' : 'security.enable', icon: item.enabled ? 'block' : 'check', focus: 'state', onClick: toggle },
        { label: 'exchange.partner.revoke', icon: 'trash', kind: 'danger', focus: 'delete', onClick: remove }],
    }), card({ body: kv([
      { label: t('exchange.partner.lastUsed'), value: item.lastUsedAt ? h('span', { class: 'row' }, ago(item.lastUsedAt), h('span', { class: 'muted' }, [item.lastUsedName, item.lastUsedAddress].filter(Boolean).join(' · '))) : t('exchange.partner.neverUsed') },
      { label: t('exchange.source.key'), value: item.keyStart + '…', mono: true }, { label: t('exchange.partner.keyCreated'), value: fmt.dateTime(item.keyCreatedAt) }]) })), document.getElementById('main'));
    async function toggle() {
      if (item.enabled && !await confirm({ title: t('security.disable'), text: t('exchange.partner.disableText', { name: item.name }), confirmLabel: 'security.disable' })) return;
      try { const next = await api.patch(url, { enabled: !item.enabled }, { version: item.version }); apply(next, true); } catch (e) { toast(e); }
    }
    async function renew() {
      if (!await confirm({ title: t('exchange.partner.renew'), text: t('exchange.partner.renewText', { name: item.name }), confirmLabel: 'exchange.partner.renew', danger: true })) return;
      try { const r = await api.post(url + '/key'); await showKey(r.partner.name, r.key); apply(r.partner, true); } catch (e) { toast(e); }
    }
    async function remove() {
      if (!await confirm({ title: t('exchange.partner.revoke'), text: t('exchange.partner.revokeText', { name: item.name }), confirmLabel: 'exchange.partner.revoke', danger: true })) return;
      try { await api.del(url, { version: item.version }); ctx.guard(() => false); toast(t('exchange.partner.revoked', { name: item.name }), 'success'); ctx.navigate('#' + SYNC); } catch (e) { toast(e); }
    }
    draw();
    el.append(h('div', { class: 'stack' }, head, card({ title: t('exchange.partner.rules'), body: f })), bar);
  },
};

// ---------- Quellen: Umfang und Regeln ----------

/** Was von der Quelle kommt. shown: Antwort der Quelle auf die Probe oder null, wenn sie gerade nicht antwortet. */
const scopeFields = (shown, names) => [
  shown ? { name: 'scope', type: 'radio', label: 'exchange.source.scope', wide: true, options: [{ value: 'all', text: t('exchange.source.scopeAll', { count: shown.folders.reduce((n, f) => n + f.files, shown.rootFiles) }), help: 'exchange.source.allHelp' }, { value: 'some', label: 'exchange.scope.some' }] } : null,
  shown ? { name: 'folders', type: 'custom', label: 'exchange.partner.folders', optional: true, hideOptional: true, wide: true, help: 'exchange.source.foldersHelp', visibleIf: (v) => v.scope === 'some', control: remoteFolderField(shown.folders) } : null,
  { name: 'parts', type: 'multi', label: 'exchange.source.parts', optional: true, hideOptional: true, wide: true, help: 'exchange.source.partsHelp', options: partOptions(shown?.source.parts) },
  { name: 'targetFolderId', type: 'custom', label: 'exchange.source.target', optional: true, hideOptional: true, wide: true, help: 'exchange.source.targetHelp', control: targetField(names) },
];
const ruleFields = () => [
  { name: 'protect', type: 'bool', label: 'exchange.source.protect', help: 'exchange.source.protectHelp', wide: true },
  { name: 'retire', type: 'bool', label: 'exchange.source.retire', help: 'exchange.source.retireHelp', wide: true },
  { name: 'onConflict', type: 'radio', label: 'exchange.source.conflict', wide: true, options: ['ask', 'take'].map(x => ({ value: x, label: 'exchange.source.conflict.' + x, help: 'exchange.source.conflict.' + x + '.help' })) },
  { name: 'schedule', type: 'radio', label: 'exchange.source.schedule', wide: true, options: ['off', 'times', 'interval'].map(x => ({ value: x, label: 'exchange.schedule.kind.' + x, help: x === 'off' ? undefined : 'exchange.schedule.kindHelp' })) },
  { name: 'times', type: 'chips', label: 'automation.schedule.times', example: '05:30', help: 'automation.schedule.timesHelp', max: 48, visibleIf: (v) => v.schedule === 'times', validateItem: (v) => (/^([01]?\d|2[0-3]):[0-5]\d$/.test(v) ? null : 'automation.timeInvalid') },
  { name: 'days', type: 'multi', label: 'automation.schedule.days', help: 'automation.schedule.daysHelp', optional: true, hideOptional: true, options: dayNames(), visibleIf: (v) => v.schedule !== 'off' },
  { name: 'minutes', type: 'int', label: 'automation.schedule.minutes', min: 15, max: 44640, unit: t('common.unit.minutes'), width: 'short', visibleIf: (v) => v.schedule === 'interval' },
];
const DEFINITION = { folders: null, parts: {}, targetFolderId: null, protect: true, retire: true, onConflict: 'ask', schedule: null };
const definitionValues = (d) => ({
  scope: d.folders ? 'some' : 'all', folders: d.folders ?? [], parts: partList(d.parts), targetFolderId: d.targetFolderId ?? null, protect: d.protect, retire: d.retire, onConflict: d.onConflict,
  schedule: d.schedule?.kind ?? 'off', times: d.schedule?.times ?? [], days: d.schedule?.days ?? [], minutes: d.schedule?.minutes ?? 60,
});
/** Eingaben als Beschreibung; was gerade nicht zur Wahl stand, bleibt aus before. */
const definitionOf = (v, before = DEFINITION) => ({
  folders: v.scope == null ? before.folders ?? null : v.scope === 'some' ? v.folders ?? [] : null, parts: v.parts ? partsOf(v.parts) : before.parts, targetFolderId: v.targetFolderId === undefined ? before.targetFolderId : v.targetFolderId, protect: v.protect, retire: v.retire, onConflict: v.onConflict,
  schedule: v.schedule === 'off' ? null : { kind: v.schedule, times: v.times ?? [], days: v.days ?? [], minutes: v.minutes ?? 60 },
});
/** Feldnamen des Servers auf die des Formulars. */
const mapErrors = (e) => { if (e?.fields) e.fields = Object.fromEntries(Object.entries(e.fields).map(([k, x]) => [k.replace(/^definition\.(schedule\.)?/, ''), x])); return e; };

/** Zeigt ein Zertifikat, dem der Server nicht von selbst traut; angenommen wird es nur nach Vergleich des Fingerabdrucks. */
function askCertificate(e) {
  const print = e.args.fingerprint.match(/.{2}/g).join(':');
  return dialog({
    title: t('exchange.trust.title'), icon: 'shield', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('exchange.trust.text')),
      kv([{ label: t('exchange.trust.subject'), value: e.args.subject }, { label: t('exchange.trust.until'), value: fmt.date(e.args.until) }, { label: t('exchange.trust.fingerprint'), value: h('span', { class: 'hash' }, print), mono: true, copy: e.args.fingerprint }]),
      notice('warning', t('exchange.trust.compare'))),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'exchange.trust.accept', kind: 'primary', value: e.args.fingerprint }],
  }).closed;
}

/** Fragt eine Quelle und bietet an, einem fremden Zertifikat zu trauen. Liefert { shown, certificate } oder null bei Abbruch. */
async function probe(body, signal) {
  try { return { shown: await api.post('/sync/sources/probe', body, { signal }), certificate: body.certificate ?? null }; } catch (e) {
    if (e.key !== 'exchange.certificate' || !e.args?.fingerprint) throw e;
    const certificate = await askCertificate(e);
    return certificate ? probe({ ...body, certificate }, signal) : null;
  }
}

/** Wer an der Quelle antwortet, als kurze Karte. */
const remoteCard = (hello) => h('div', { class: 'remote-card' }, icon('check', { size: 18 }), h('div', { class: 'grow' }, h('strong', {}, hello.name), h('div', { class: 'muted small' }, t('exchange.source.answered', { version: hello.version, partner: hello.partner }))),
  hello.environment.kind === 'production' && !hello.environment.name ? null : environmentBadge(hello.environment));

const newSource = {
  id: 'exchange.newSource', parent: 'exchange.sync', route: SYNC + '/quelle-neu', permission: 'operations.sync', narrow: true,
  async render(el, ctx) {
    const names = await folderNames(ctx.signal);
    let found = null;
    let scope = null;
    const where = form({ fields: [
      { name: 'url', type: 'url', label: 'exchange.source.url', maxLength: 500, example: 'https://setzerei-test.example.com', help: 'exchange.source.urlHelp' },
      { name: 'key', type: 'password', label: 'exchange.source.key', maxLength: 200, help: 'exchange.source.keyHelp' },
    ] });
    const rules = form({ columns: 2, values: definitionValues(DEFINITION), fields: ruleFields() });
    const name = form({ fields: [{ name: 'name', type: 'text', label: 'exchange.source.name', maxLength: 100, help: 'exchange.source.nameHelp' }] });
    let probed = '';
    let done = false;
    ctx.guard(() => !done && (where.isDirty() || rules.isDirty()));
    const w = wizard({
      finishLabel: 'exchange.source.finish',
      steps: [
        { id: 'where', label: 'exchange.step.where', render: () => [h('p', { class: 'muted' }, t('exchange.step.whereHelp')), where], next: async () => {
          const v = where.getValues();
          if (!v.ok) return false;
          const now = JSON.stringify(v.values);
          if (now === probed) return true;
          try {
            const r = await probe(v.values, ctx.signal);
            if (!r) return false;
            found = r;
          } catch (e) { return throwRest(where, e); }
          probed = now;
          scope = form({ columns: 2, values: definitionValues(DEFINITION), fields: scopeFields(found.shown, names) });
          if (!name.raw().name) name.setValues({ name: found.shown.source.name });
          return true;
        } },
        { id: 'what', label: 'exchange.step.what', render: () => [remoteCard(found.shown.source), scope], next: () => {
          const v = scope.getValues();
          if (!v.ok) return false;
          if (v.values.scope === 'some' && !v.values.folders?.length && !v.values.parts.length) { scope.setError('folders', t('exchange.nothingChosen')); return false; }
          return true;
        } },
        { id: 'how', label: 'exchange.step.how', render: () => [name, rules], next: () => name.getValues().ok && rules.getValues().ok },
      ],
      onFinish: async () => {
        const body = { ...where.getValues().values, certificate: found.certificate, name: name.getValues().values.name, definition: definitionOf({ ...scope.getValues().values, ...rules.getValues().values }) };
        let created;
        try { created = await api.post('/sync/sources', body); } catch (e) {
          if (e.fields?.name) return throwRest(name, e);
          return throwRest(rules, mapErrors(e));
        }
        done = true;
        toast(t('exchange.source.created', { name: created.name }), 'success');
        await compare(ctx, created.id);
      },
    });
    el.append(breadcrumb([{ text: t('ui.nav.sync'), href: '#' + SYNC }, { text: t('exchange.source.add') }]), pageHeader({ title: t('exchange.source.add'), icon: 'download' }), card({ body: w }));
    where.focusFirst();
  },
};

const source = {
  id: 'exchange.source', parent: 'exchange.sync', route: SYNC + '/quelle/:id', permission: 'operations.sync',
  async render(el, ctx) {
    const url = '/sync/sources/' + seg(ctx.params.id);
    const names = await folderNames(ctx.signal);
    let item = await api.get(url, { signal: ctx.signal });
    ctx.title(item.name);
    const head = h('div');
    const body = h('div', { class: 'tab-body' });
    const TABS = ['stand', 'regeln', 'zuordnung', 'laeufe'];
    const label = { stand: 'exchange.tab.state', regeln: 'exchange.tab.rules', zuordnung: 'exchange.tab.maps', laeufe: 'exchange.tab.runs' };
    let tab = TABS.includes(ctx.query.tab) ? ctx.query.tab : 'stand';

    // ----- Regeln: ein Formular über alles; der Umfang braucht die Antwort der Quelle -----
    let scope = null;
    let shown;
    const values = (s) => ({ name: s.name, url: s.url, certificate: s.certificate, ...definitionValues(s.definition) });
    const access = form({ columns: 2, values: values(item), onChange: () => bar.update(), fields: [
      { name: 'name', type: 'text', label: 'exchange.source.name', maxLength: 100, wide: true }, { name: 'url', type: 'url', label: 'exchange.source.url', maxLength: 500 },
      { name: 'key', type: 'password', label: 'exchange.source.key', maxLength: 200, secretSet: true, help: 'exchange.source.keyChange' },
      { name: 'certificate', type: 'text', label: 'exchange.source.certificate', maxLength: 100, optional: true, mono: true, wide: true, help: 'exchange.source.certificateHelp' }] });
    const rules = form({ columns: 2, values: values(item), fields: ruleFields(), onChange: () => bar.update() });
    const scopeBox = h('div', { class: 'stack' });
    const forms = () => [access, scope, rules].filter(Boolean);
    async function loadScope() {
      let note = null;
      try { shown = await api.post('/sync/sources/probe', { id: item.id }, { signal: ctx.signal }); } catch (e) { if (isAbort(e)) return; shown = null; note = errorNotice(e, loadScope); }
      const mine = scope?.raw();
      scope = form({ columns: 2, values: values(item), fields: scopeFields(shown, names), onChange: () => bar.update() });
      if (mine) scope.setRaw(mine);
      replace(scopeBox, note, note ? h('p', { class: 'muted' }, t('exchange.source.scopeLater')) : null, scope);
    }
    const bar = saveBar({
      ctx, isDirty: () => forms().some(f => f.isDirty()), onReset: () => { for (const f of forms()) f.reset(); }, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
      onSave: async () => {
        const read = forms().map(f => f.getValues());
        if (read.some(r => !r.ok)) { select('regeln'); return; }
        const sent = forms().map(f => f.raw());
        const { key, certificate, name, url: address } = read[0].values;
        const patch = { name, url: address, certificate, definition: definitionOf(Object.assign({}, ...read.slice(1).map(r => r.values)), item.definition) };
        if (key) patch.key = key;
        try {
          const next = await api.patch(url, patch, { version: item.version });
          forms().forEach((f, i) => f.settle(sent[i]));
          apply(next, true);
          toast(t('ui.common.saved'), 'success');
        } catch (e) {
          select('regeln');
          mapErrors(e);
          throwRest(Object.keys(e.fields || {}).some(k => access.input(k)) ? access : scope && Object.keys(e.fields || {}).some(k => scope.input(k)) ? scope : rules, e);
        }
      },
    });

    // ----- Stand -----
    function stateView() {
      const s = item;
      return h('div', { class: 'stack stack-even' },
        s.lastError ? errorNote(s.lastError) : null,
        s.openRun ? notice(s.openRun.state === 'ready' ? 'warning' : 'info', t('exchange.source.openRun.' + s.openRun.state), { label: 'exchange.run.open', icon: 'arrowRight', onClick: () => ctx.navigate(runHref(s.openRun.id)) }) : null,
        s.unmapped ? notice('warning', t('exchange.source.unmapped', { count: s.unmapped }), { label: 'exchange.tab.maps', onClick: () => select('zuordnung') }) : null,
        s.withdrawn ? notice('warning', t('exchange.source.withdrawn', { count: s.withdrawn }), s.openRun?.state === 'ready' ? { label: 'exchange.run.open', onClick: () => ctx.navigate(runHref(s.openRun.id) + '?action=withdrawn') } : { label: 'exchange.source.compare', icon: 'refresh', onClick: () => compare(ctx, s.id) }) : null,
        s.gone ? notice('info', t('exchange.source.gone', { count: s.gone }), s.lastRun ? { label: 'exchange.run.open', onClick: () => ctx.navigate(runHref(s.lastRun.id) + '?action=gone') } : null) : null,
        card({ body: kv([
          { label: t('exchange.source.server'), value: s.remote ? h('span', { class: 'row' }, s.remote.name, s.remote.environment.kind === 'production' && !s.remote.environment.name ? null : environmentBadge(s.remote.environment)) : null },
          { label: t('exchange.source.url'), value: s.url }, { label: t('exchange.source.contents'), value: s.definition.folders && !s.definition.folders.length ? partList(s.definition.parts).map(p => t('exchange.part.' + p)).join(', ') : partsText(s.definition.parts) },
          { label: t('exchange.source.target'), value: s.targetPath == null ? h('span', { class: 'text-critical' }, t('exchange.targetGone')) : s.targetPath || t('library.root') },
          { label: t('exchange.source.files'), value: fmt.integer(s.files) }, { label: t('exchange.source.protect'), value: t(s.definition.protect ? 'ui.common.yes' : 'ui.common.no') },
          { label: t('exchange.source.schedule'), value: scheduleText(s.definition.schedule) }, s.nextRunAt ? { label: t('exchange.source.next'), value: ago(s.nextRunAt) } : null,
          { label: t('exchange.source.last'), value: s.lastRun ? h('a', { href: runHref(s.lastRun.id) }, h('span', { class: 'row' }, runState(s.lastRun), ago(s.lastRun.finishedAt ?? s.lastRun.createdAt))) : t('exchange.source.never') },
        ].filter(Boolean)) }));
    }
    function show() {
      if (tab === 'stand') replace(body, stateView());
      else if (tab === 'regeln') { replace(body, h('div', { class: 'stack' }, card({ title: t('exchange.step.what'), body: scopeBox }), card({ title: t('exchange.step.how'), body: rules }), card({ title: t('exchange.source.access'), body: access }))); if (shown === undefined) { shown = null; replace(scopeBox, h('p', { class: 'muted', role: 'status' }, t('exchange.source.asking'))); loadScope(); } }
      else if (tab === 'zuordnung') replace(body, h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('exchange.map.intro')), card({ body: mappingEditor(item.id, { signal: ctx.signal, onChange: () => refresh() }) })));
      else replace(body, runList(ctx, item.id));
    }
    const nav = tabs({ items: TABS.map(id => ({ id, label: label[id] })), active: tab, label: item.name, onChange: (id) => { tab = id; ctx.setQuery(id === 'stand' ? {} : { tab: id }); show(); } });
    function select(id) { if (tab === id) return; nav.select(id); tab = id; show(); }
    function apply(next, keep = false) {
      item = next;
      for (const f of forms()) if (keep) f.rebase(values(item)); else f.markSaved(values(item));
      bar.update();
      draw();
      if (tab === 'stand') show();
    }
    const draw = () => keepFocus(head, () => replace(head, breadcrumb([{ text: t('ui.nav.sync'), href: '#' + SYNC }, { text: item.name }]), pageHeader({
      title: item.name, icon: 'download', subtitle: h('span', { class: 'row' }, sourceState(item)), actions: [
        item.openRun ? { label: 'exchange.run.open', icon: 'arrowRight', kind: 'primary', focus: 'compare', onClick: () => ctx.navigate(runHref(item.openRun.id)) } : { label: 'exchange.source.compare', icon: 'refresh', kind: 'primary', focus: 'compare', disabled: !item.enabled, onClick: () => compare(ctx, item.id) },
        { label: item.enabled ? 'security.disable' : 'security.enable', icon: item.enabled ? 'block' : 'check', focus: 'state', onClick: toggle }, { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: remove }],
    })), document.getElementById('main'));
    async function toggle() {
      if (item.enabled && !await confirm({ title: t('security.disable'), text: t('exchange.source.disableText', { name: item.name }), confirmLabel: 'security.disable' })) return;
      try { apply(await api.patch(url, { enabled: !item.enabled }, { version: item.version }), true); } catch (e) { toast(e); }
    }
    async function remove() {
      if (!await confirm({ title: t('exchange.source.delete'), text: t('exchange.source.deleteText', { name: item.name, count: item.files }), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await api.del(url, { version: item.version }); ctx.guard(() => false); toast(t('exchange.source.deleted', { name: item.name }), 'success'); ctx.navigate('#' + SYNC); } catch (e) { toast(e); }
    }
    const refresh = debounce(async () => {
      try {
        const next = await api.get(url, { signal: ctx.signal, background: true });
        if (next.version !== item.version && bar.isDirty()) { bar.outdated(); return; }
        apply(next, true);
      } catch (e) { if (!isAbort(e)) toast(e); }
    }, 200);
    ctx.onDispose(live.on('sync', (x) => { if (x.id === item.id || x.source === item.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    ctx.onDispose(() => refresh.cancel());
    draw();
    show();
    el.append(head, nav, body, bar);
  },
};

// ---------- Läufe ----------

const counted = (r) => (['planning', 'outdated'].includes(r.state) ? null : t('exchange.run.numbers', { done: r.done, total: r.total }));

/** Liste der Läufe, aller oder die einer Quelle. */
function runList(ctx, sourceId) {
  const list = dataList({
    id: sourceId ? 'syncSourceRuns' : 'syncRuns', ctx, path: '/sync/runs', live: 'sync', sort: '-createdAt', search: !sourceId, fixedQuery: sourceId ? { 'filter.source': sourceId } : undefined, href: (r) => runHref(r.id), name: (r) => r.source.name, label: t('exchange.run.all'),
    columns: [
      { key: 'createdAt', label: 'exchange.run.started', primary: true, sort: true, sortDesc: true, width: 190, render: (r) => fmt.dateTime(r.createdAt) },
      sourceId ? null : { key: 'source', label: 'exchange.run.source', sort: 'sourceName', minWidth: 150, render: (r) => r.source.name, hideBelow: 500, under: (r) => r.source.name },
      { key: 'state', label: 'security.field.status', sort: true, width: 180, render: runState, hideBelow: 420, under: runState },
      { key: 'done', label: 'exchange.run.changes', width: 150, render: counted, hideBelow: 700 },
      { key: 'waiting', label: 'exchange.run.waiting', width: 110, align: 'end', render: (r) => (r.waiting ? fmt.integer(r.waiting) : null), hideBelow: 850 },
      { key: 'failed', label: 'exchange.run.failed', width: 110, align: 'end', render: (r) => (r.failed ? h('span', { class: 'text-critical' }, fmt.integer(r.failed)) : null), hideBelow: 850 },
      { key: 'occasion', label: 'exchange.run.occasion', width: 160, render: (r) => (r.occasion === 'schedule' ? t('exchange.run.occasion.schedule') : r.startedBy?.name ?? t('exchange.run.occasion.manual')), hideBelow: 1000 },
    ].filter(Boolean),
    filters: [{ name: 'state', type: 'multi', label: 'security.field.status', pinned: true, options: ['planning', 'ready', 'running', 'done', 'partial', 'failed', 'canceled', 'outdated'].map(x => ({ value: x, label: 'exchange.run.state.' + x })) }],
    empty: { icon: 'history', title: t('exchange.run.empty'), text: t('exchange.run.emptyText') },
  });
  if (!sourceId) ctx.onQuery(list.applyQuery);
  return list;
}

const runs = {
  id: 'exchange.runs', parent: 'exchange.sync', route: SYNC + '/laeufe', permission: 'operations.sync',
  render(el, ctx) { el.append(breadcrumb([{ text: t('ui.nav.sync'), href: '#' + SYNC }, { text: t('exchange.run.all') }]), pageHeader({ title: t('exchange.run.all'), subtitle: t('exchange.run.intro') }), runList(ctx)); },
};

// ---------- Übersicht ----------

const overview = {
  id: 'exchange.sync', route: SYNC, nav: { section: 'operations', label: 'ui.nav.sync', icon: 'swap', order: 45, permission: 'operations.sync' },
  async render(el, ctx) {
    const load = () => Promise.all([api.all('/sync/sources', { signal: ctx.signal, background: true }), api.all('/sync/partners', { signal: ctx.signal, background: true })]);
    const [sources, partners] = await load();
    const add = { label: 'exchange.source.add', icon: 'plus', onClick: () => ctx.navigate('#' + SYNC + '/quelle-neu') };
    const allow = { label: 'exchange.partner.add', icon: 'plus', onClick: () => createPartner(ctx) };
    const from = table({
      label: t('exchange.source.title'), filter: false, rows: sources, sort: { key: 'name' }, empty: { icon: 'download', title: t('exchange.source.empty'), text: t('exchange.source.emptyText'), compact: true },
      columns: [
        { key: 'name', label: 'exchange.source.name', minWidth: 170, value: (s) => s.name, render: (s) => h('a', { href: sourceHref(s.id) }, s.name) },
        { key: 'server', label: 'exchange.source.server', width: 220, value: (s) => s.remote?.name ?? s.url, hideBelow: 900, render: (s) => h('span', { class: 'row' }, s.remote?.name ?? s.url, s.remote && !(s.remote.environment.kind === 'production' && !s.remote.environment.name) ? environmentBadge(s.remote.environment) : null) },
        { key: 'state', label: 'security.field.status', width: 190, value: (s) => s.lastRun?.state ?? '', render: sourceState, hideBelow: 420, under: sourceState },
        { key: 'last', label: 'exchange.source.last', width: 140, value: (s) => s.lastRun?.createdAt ?? '', render: (s) => ago(s.lastRun?.finishedAt ?? s.lastRun?.createdAt, t('security.never')), hideBelow: 650 },
        { key: 'schedule', label: 'exchange.source.schedule', width: 170, value: (s) => scheduleText(s.definition.schedule), hideBelow: 1100 },
      ],
      rowActions: [{ id: 'compare', label: 'exchange.source.compare', icon: 'refresh', disabled: (s) => !s.enabled || !!s.openRun, onClick: (s) => compare(ctx, s.id) }],
    });
    const to = table({
      label: t('exchange.partner.title'), filter: false, rows: partners, sort: { key: 'name' }, empty: { icon: 'key', title: t('exchange.partner.empty'), text: t('exchange.partner.emptyText'), compact: true },
      columns: [
        { key: 'name', label: 'exchange.partner.name', minWidth: 170, value: (p) => p.name, render: (p) => h('a', { href: partnerHref(p.id) }, p.name) },
        { key: 'state', label: 'security.field.status', width: 130, value: (p) => String(p.enabled), render: partnerState, hideBelow: 420, under: partnerState },
        { key: 'scope', label: 'exchange.partner.scope', width: 240, value: (p) => (p.folders ? p.folders.map(f => f.path).join(', ') : t('exchange.scope.all')), hideBelow: 900 },
        { key: 'lastUsedAt', label: 'exchange.partner.lastUsed', width: 150, value: (p) => p.lastUsedAt ?? '', render: (p) => ago(p.lastUsedAt, t('security.never')), hideBelow: 650 },
      ],
    });
    const reload = debounce(async () => { try { const [a, b] = await load(); from.update(a); to.update(b); } catch (e) { if (!isAbort(e)) toast(e); } }, 200);
    ctx.onDispose(live.on('sync', reload));
    ctx.onDispose(live.onResync(reload));
    ctx.onDispose(() => reload.cancel());
    const env = store.info?.environment;
    el.append(pageHeader({ title: t('ui.nav.sync'), subtitle: t('exchange.intro'), actions: [{ label: 'exchange.run.all', icon: 'history', kind: 'quiet', onClick: () => ctx.navigate('#' + SYNC + '/laeufe') }] }),
      h('div', { class: 'stack' },
        card({ title: t('exchange.source.title'), actions: [button({ ...add, size: 'small', kind: sources.length ? undefined : 'primary' })], body: [h('p', { class: 'muted' }, t('exchange.source.intro')), from] }),
        card({ title: t('exchange.partner.title'), actions: [button({ ...allow, size: 'small' })], body: [h('p', { class: 'muted' }, t('exchange.partner.intro')), to] }),
        card({ title: t('exchange.instance.title'), body: h('div', { class: 'stack' }, h('div', { class: 'row' }, h('strong', {}, store.info?.instanceName), env ? environmentBadge(env) : null),
          h('details', {}, h('summary', {}, t('exchange.instance.copy')), h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('exchange.instance.copyText')), h('div', {}, button({ label: 'exchange.instance.renew', icon: 'refresh', size: 'small', onClick: renew }))))) })));
    async function renew(e) {
      if (!await confirm({ title: t('exchange.instance.renew'), text: t('exchange.instance.renewText'), confirmLabel: 'exchange.instance.renew', danger: true })) return;
      const b = /** @type {HTMLButtonElement} */ (e?.currentTarget);
      if (b) setBusy(b, true);
      try { await api.post('/sync/instance/renew'); toast(t('exchange.instance.renewed'), 'success'); } catch (x) { toast(x); } finally { if (b) setBusy(b, false); }
    }
  },
};

export default [overview, newSource, source, partner, runs];
