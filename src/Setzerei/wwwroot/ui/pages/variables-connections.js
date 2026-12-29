// SPDX-License-Identifier: MIT
// Datenverbindungen: Liste, Anlegen, Ziele je Umgebung, Probe, Tabellen mit Beispieldaten.

import {
  t, h, replace, fmt, api, seg, live, dataList, pageHeader, breadcrumb, card, form, saveBar, dialog, toast, notice, errorText, errorNotice, ago, chip, chipList, table, statusDot, button, setBusy, menu, loading, emptyState,
  registerSearch, isAbort, keepFocus, sameValue,
} from '../kit.js';
import { throwRest } from './security-users.js';
import { bulkDelete, confirmDelete, usageCard } from '../usage.js';

const LIST = '/daten/verbindungen';
const NEW = '/daten/verbindungen-neu/';
const path = (id) => '#' + LIST + '/' + seg(id);
const KINDS = ['sqlServer', 'postgreSql', 'mySql', 'odbc', 'excel', 'csv', 'sqlite'];
const ENVIRONMENTS = ['default', 'production', 'test', 'development', 'other'];
const isFile = (kind) => ['sqlite', 'csv', 'excel'].includes(kind);
const kindIcon = (kind) => (isFile(kind) ? 'file' : kind === 'odbc' ? 'link' : 'layers');
const kindName = (kind) => t('variables.connection.kind.' + kind);
const environmentName = (e) => t('variables.environment.' + e);

registerSearch({
  id: 'connections', order: 51, label: 'ui.nav.connections', icon: 'layers', permission: 'variables.connections',
  search: async (q, signal) => (await api.get('/connections', { query: { q, limit: 5 }, signal, background: true })).items.map(c => ({ title: c.name, sub: kindName(c.kind), href: path(c.id) })),
});

const check = (c) => (!c.enabled ? statusDot('off', t('security.status.disabled')) : !c.lastCheck ? statusDot('unknown', t('variables.connection.neverChecked'))
  : statusDot(c.lastCheck.ok ? 'good' : 'critical', t(c.lastCheck.ok ? 'variables.connection.works' : 'variables.connection.broken'), { title: [fmt.dateTime(c.lastCheck.at), c.lastCheck.error ? errorText(c.lastCheck.error) : null].filter(Boolean).join(' · ') }));

/** Fragt die Art ab und öffnet die leere Seite. */
async function create(ctx) {
  const f = form({ fields: [{ name: 'kind', type: 'radio', cards: true, label: 'variables.connection.kind', options: KINDS.map(k => ({ value: k, text: kindName(k), help: 'variables.connection.kind.' + k + '.help', icon: kindIcon(k) })), default: 'sqlServer' }] });
  const kind = await dialog({
    title: t('variables.connection.create'), icon: 'layers', size: 'wide', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.next', kind: 'primary', submit: true, onClick: () => { const v = f.getValues(); return v.ok && v.values.kind; } }],
  }).closed;
  if (kind) ctx.navigate('#' + NEW + kind);
}

/** Probiert eine Verbindung aus und sagt das Ergebnis in einem Satz. */
async function tryIt(body) {
  const r = await api.post('/connections/test', body);
  return r.ok ? notice('success', r.tables == null ? t('variables.connection.testOk', { ms: r.milliseconds }) : t('variables.connection.testTables', { ms: r.milliseconds, count: r.tables })) : notice('error', errorText(r.error));
}

const list = {
  id: 'variables.connections', route: LIST, nav: { section: 'data', label: 'ui.nav.connections', icon: 'layers', order: 20, permission: 'variables.connections' },
  render(el, ctx) {
    const bulk = (action) => (ids) => api.post('/connections/bulk', { action, ids });
    const add = { label: 'variables.connection.create', icon: 'plus', kind: 'primary', onClick: () => create(ctx) };
    const connections = dataList({
      id: 'connections', ctx, path: '/connections', live: 'connections', sort: 'name', href: (c) => path(c.id), label: t('ui.nav.connections'),
      columns: [
        { key: 'name', label: 'variables.field.name', primary: true, sort: true, minWidth: 170 },
        { key: 'kind', label: 'variables.connection.kind', sort: true, width: 150, hideBelow: 700, render: (c) => kindName(c.kind) },
        { key: 'target', label: 'variables.connection.target', width: 280, hideBelow: 850, render: (c) => c.target || h('span', { class: 'muted' }, t('variables.connection.noTarget')) },
        { key: 'environments', label: 'variables.connection.environments', width: 180, hideBelow: 1200, render: (c) => chipList(c.environments.map(environmentName), { max: 2 }) },
        { key: 'lastCheckAt', label: 'variables.connection.lastCheck', sort: true, width: 160, hideBelow: 480, render: check, under: check },
        { key: 'updatedAt', label: 'variables.connection.updated', sort: true, sortDesc: true, hidden: true, width: 150, format: 'dateTime' },
      ],
      filters: [
        { name: 'kind', type: 'select', label: 'variables.connection.kind', pinned: true, options: KINDS.map(k => ({ value: k, text: kindName(k) })) },
        { name: 'enabled', type: 'select', label: 'variables.field.state', options: [{ value: 'true', label: 'security.status.active' }, { value: 'false', label: 'security.status.disabled' }] },
      ],
      empty: { icon: 'layers', title: t('variables.connection.empty'), text: t('variables.connection.intro'), actions: [add] },
      rowActions: (c) => [{ label: 'variables.connection.test', icon: 'play', onClick: async () => {
        try { const r = await api.post('/connections/test', { id: c.id }); toast(r.ok ? t('variables.connection.testOk', { ms: r.milliseconds }) : errorText(r.error), r.ok ? 'success' : 'error'); connections.reload(); } catch (e) { toast(e); }
      } }],
      bulk: [
        { id: 'enable', label: 'security.enable', icon: 'check', run: bulk('enable') }, { id: 'disable', label: 'security.disable', icon: 'block', run: bulk('disable') },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, confirm: bulkDelete('/connections', 'variables.connection.delete', 'variables.connection.deleteText'), run: bulk('delete') },
      ],
    });
    ctx.onQuery(connections.applyQuery);
    el.append(pageHeader({ title: t('ui.nav.connections'), subtitle: t('variables.connection.intro'), actions: [add] }), connections);
  },
};

// ---------- Ziele je Umgebung ----------

const parameterText = (p) => Object.entries(p || {}).map(([k, v]) => k + '=' + v);
const targetValues = (x) => ({ server: x.server, port: x.port, database: x.database, dsn: x.dsn, file: x.filePath, authentication: x.authentication, userName: x.userName, parameters: parameterText(x.parameters) });

function targetFields(info, saved) {
  if (info.source === 'file') return [{ name: 'file', type: 'text', label: 'variables.connection.file', maxLength: 1000, wide: true, example: { csv: 'Daten/Artikel.csv', excel: 'Daten/Artikel.xlsx', sqlite: 'Daten/Artikel.db' }[info.kind], help: 'variables.connection.fileHelp' }];
  const place = info.source === 'dsn'
    ? [{ name: 'dsn', type: 'text', label: 'variables.connection.dsn', maxLength: 200, help: 'variables.connection.dsnHelp', wide: true }]
    : [
      { name: 'server', type: 'text', label: 'variables.connection.server', maxLength: 500, example: info.kind === 'sqlServer' ? 'sql01\\ERP' : 'db01.example.com', help: info.kind === 'sqlServer' ? 'variables.connection.serverHelp' : undefined },
      { name: 'port', type: 'int', label: 'variables.connection.port', min: 1, max: 65535, optional: true, width: 'short', example: String(info.defaultPort) },
      { name: 'database', type: 'text', label: 'variables.connection.database', maxLength: 200, optional: info.kind === 'sqlServer' },
    ];
  return [
    ...place,
    { name: 'authentication', type: 'select', label: 'variables.connection.login', options: info.logins.map(l => ({ value: l, label: 'variables.connection.login.' + l })), default: info.logins[0], help: info.logins.includes('integrated') ? 'variables.connection.loginHelp' : undefined },
    { name: 'userName', type: 'text', label: 'variables.connection.userName', maxLength: 200, visibleIf: (v) => v.authentication === 'password' },
    { name: 'password', type: 'password', label: 'variables.connection.password', maxLength: 1000, secretSet: !!saved?.hasPassword, visibleIf: (v) => v.authentication === 'password' },
// ODBC reichte jeden Parameter an den Treiber weiter, auch ein anderes Ziel; deshalb gibt es dort keine.
    ...(info.source === 'dsn' ? [] : [{ name: 'parameters', type: 'chips', label: 'variables.connection.parameters', optional: true, wide: true, example: 'Application Name=Setzerei', separator: /[\n;]/, max: 20, help: 'variables.connection.parametersHelp', validateItem: (v) => (/^[^=]+=./.test(v) ? null : 'variables.connection.parameterForm') }]),
  ];
}

/** Alle Ziele einer Verbindung: ein Formular je Umgebung, die Vorgabe zuerst. */
function targetsEditor(info, onChange) {
  let saved = [];
  let parts = [];
  /** Umgebung, deren Ziel auf diesem Server gilt. */
  let active = null;
  const box = h('div', { class: 'stack' });
  const root = /** @type {any} */ (h('div', { class: 'stack' }, box));
  const add = button({ label: 'variables.connection.addTarget', icon: 'plus', size: 'small' });
  add.addEventListener('click', () => menu(add, ENVIRONMENTS.filter(e => !parts.some(p => p.environment === e)).map(e => ({ text: environmentName(e), onClick: () => {
    const from = parts[0]?.form.raw();
    const part = make({ environment: e });
    part.form.setRaw({ ...from, password: '' });
    parts.push(part);
    draw();
    onChange();
    part.form.focusFirst();
  } }))));
  function make(x) {
    const before = saved.find(s => s.environment === x.environment);
    return { environment: x.environment, form: form({ columns: 2, values: targetValues(x), fields: targetFields(info, before), onChange }) };
  }
  function draw() {
    parts.sort((a, b) => ENVIRONMENTS.indexOf(a.environment) - ENVIRONMENTS.indexOf(b.environment));
    replace(box, parts.map(p => h('section', { class: 'part', 'aria-label': environmentName(p.environment) },
      h('div', { class: 'part-head' }, h('h3', {}, environmentName(p.environment)), p.environment === 'default' ? h('span', { class: 'muted small' }, t('variables.environment.defaultHelp')) : null,
        parts.length > 1 && p.environment === active ? chip(t('variables.connection.activeHere'), { tone: 'good' }) : null, h('span', { class: 'grow' }),
        parts.length > 1 ? button({ icon: 'trash', title: 'variables.connection.removeTarget', kind: 'ghost', size: 'small', onClick: () => { parts = parts.filter(q => q !== p); draw(); onChange(); } }) : null),
      p.form)));
    add.hidden = parts.length === ENVIRONMENTS.length;
  }
  root.append(h('div', { class: 'row' }, add, h('span', { class: 'muted small' }, t('variables.connection.targetsHelp'))));
  root.setValue = (targets, activeEnvironment = active) => { active = activeEnvironment; saved = targets; parts = (targets.length ? targets : [{ environment: 'default' }]).map(make); draw(); };
  /** Neuer Stand vom Server; die eigenen Änderungen an den Zielen bleiben. */
  root.rebase = (targets, activeEnvironment) => keepFocus(box, () => {
    const mine = parts.map(p => ({ environment: p.environment, raw: p.form.isDirty() || !saved.some(s => s.environment === p.environment) ? p.form.raw() : null }));
    const removed = saved.filter(s => !parts.some(p => p.environment === s.environment)).map(s => s.environment);
    root.setValue(targets, activeEnvironment);
    parts = parts.filter(p => !removed.includes(p.environment));
    for (const m of mine.filter(m => m.raw)) {
      let part = parts.find(p => p.environment === m.environment);
      if (!part) parts.push(part = make({ environment: m.environment }));
      part.form.setRaw(m.raw);
    }
    if (!parts.length) parts.push(make({ environment: 'default' }));
    draw();
  });
  root.raw = () => parts.map(p => ({ environment: p.environment, raw: p.form.raw() }));
  /** Nach dem Speichern: Als gespeichert gilt, was abgeschickt wurde (raw() von da). */
  root.settle = (sent) => {
    saved = sent;
    for (const p of parts) { const was = sent.find(s => s.environment === p.environment); if (was) p.form.settle(was.raw); }
  };
  root.isDirty = () => !sameValue(parts.map(p => p.environment).sort(), (saved.length ? saved.map(s => s.environment) : ['default']).sort()) || parts.some(p => p.form.isDirty());
  root.environments = () => parts.map(p => p.environment);
  /** Alle Ziele für die Schnittstelle oder null, wenn etwas fehlt. */
  root.read = (quiet) => {
    const all = parts.map(p => ({ environment: p.environment, ...p.form.getValues({ quiet, focus: false }) }));
    const bad = all.findIndex(x => !x.ok);
    if (bad >= 0) { if (!quiet) parts[bad].form.getValues(); return null; }
    return all.map(({ environment, values }) => ({ environment, ...values, parameters: Object.fromEntries((values.parameters || []).map(x => [x.slice(0, x.indexOf('=')).trim(), x.slice(x.indexOf('=') + 1).trim()])) }));
  };
  /** Ordnet Feldfehler den Zielen zu; liefert, was übrig bleibt. */
  root.setErrors = (e) => {
    const rest = {};
    for (const [name, errors] of Object.entries(e?.fields || {})) {
      const m = /^targets\[(\d+)\]\.(\w+)/.exec(name);
      const part = m && parts[Number(m[1])];
      if (part?.form.input(m[2])) { part.form.setError(m[2], [errors].flat().map(x => t(x.key, x.args)).join(' ')); part.form.input(m[2]).focus(); } else rest[name] = errors;
    }
    return rest;
  };
  return root;
}

// ---------- Angaben ----------

const TEXT = { encoding: 'auto', delimiter: ';', qualifier: '"', headerRow: true, startRow: 1 };
const values = (c) => ({ name: c.name, description: c.description, enabled: c.enabled, allowQueries: c.allowQueries, allowWrites: c.allowWrites, allowUnencrypted: c.allowUnencrypted, timeoutSeconds: c.timeoutSeconds, ...(c.textFile || TEXT) });

const fields = (info) => [
  { name: 'name', type: 'text', label: 'variables.field.name', maxLength: 100, help: 'variables.connection.nameHelp' },
  { name: 'description', type: 'text', label: 'variables.field.description', maxLength: 1000, optional: true },
  ...(info.kind === 'csv' ? [
    { name: 'delimiter', field: 'textFile.delimiter', type: 'select', label: 'variables.connection.delimiter', options: [[';', 'semicolon'], [',', 'comma'], ['\\t', 'tab'], ['|', 'bar']].map(([value, x]) => ({ value, label: 'variables.connection.delimiter.' + x })) },
    { name: 'encoding', field: 'textFile.encoding', type: 'select', label: 'variables.connection.encoding', options: ['auto', 'utf8', 'windows1252', 'ascii', 'utf16', 'utf16BigEndian'].map(x => ({ value: x, label: 'variables.connection.encoding.' + x })) },
    { name: 'startRow', field: 'textFile.startRow', type: 'int', label: 'variables.connection.startRow', min: 1, max: 100_000, width: 'short' },
    { name: 'headerRow', type: 'bool', label: 'variables.connection.headerRow', help: 'variables.connection.headerRowHelp' },
  ] : []),
  ['csv', 'excel'].includes(info.kind) ? null : { name: 'allowQueries', type: 'bool', label: 'variables.connection.allowQueries', help: 'variables.connection.allowQueriesHelp' },
  info.source === 'file' ? null : { name: 'allowWrites', type: 'bool', label: 'variables.connection.allowWrites', help: 'variables.connection.allowWritesHelp' },
  info.source === 'server' ? { name: 'allowUnencrypted', type: 'bool', label: 'variables.connection.allowUnencrypted', help: 'variables.connection.allowUnencryptedHelp' } : null,
  info.source === 'file' ? null : { name: 'timeoutSeconds', type: 'int', label: 'variables.connection.timeout', min: 1, max: 600, optional: true, width: 'short', unit: t('common.unit.seconds'), help: 'variables.connection.timeoutHelp' },
].filter(Boolean);

function toInput(info, v) {
  const { encoding, delimiter, startRow, headerRow, ...rest } = v;
  return info.kind === 'csv' ? { ...rest, textFile: { encoding, delimiter, startRow, headerRow, qualifier: '"' } } : rest;
}

/** Tabellen links zur Auswahl, darunter Spalten und die ersten Zeilen. Fragt die Datenbank erst auf Wunsch. */
function dataCard(ctx, connection) {
  const url = '/connections/' + seg(connection.id);
  const body = h('div', { class: 'stack' });
  const sample = h('div');
  let wanted = 0;
  async function show(name) {
    const run = ++wanted;
    replace(sample, loading());
    try {
      const s = await api.get(url + '/sample', { query: { table: name, limit: 20 }, signal: ctx.signal });
      if (run !== wanted) return;
      replace(sample, h('p', { class: 'muted small' }, t(s.truncated ? 'variables.connection.sampleSome' : 'variables.connection.sampleAll', { rows: s.rows.length, columns: s.columns.length })), table({
        label: name || connection.name, filter: false, maxHeight: '420px', className: 'tbl-data', rows: s.rows.map((cells, id) => ({ id, cells })), empty: { icon: 'table', title: t('variables.connection.noRows') },
        columns: s.columns.map((c, i) => ({ key: 'c' + i, text: c.name + ' (' + (c.nativeType || t('variables.dataType.' + c.type)) + ')', value: (r) => r.cells[i], render: (r) => (r.cells[i] == null ? h('span', { class: 'muted' }, 'NULL') : r.cells[i]), align: c.type === 'number' ? 'end' : undefined, width: 170 })),
      }));
    } catch (e) { if (run === wanted && !isAbort(e)) replace(sample, errorNotice(e, () => show(name))); }
  }
  async function open() {
    replace(body, loading());
    if (connection.kind === 'csv') { replace(body, sample); show(null); return; }
    try {
      const { items } = await api.get(url + '/tables', { signal: ctx.signal });
      if (!items.length) { replace(body, emptyState({ icon: 'table', title: t('variables.connection.noTables'), compact: true })); return; }
      const f = form({ fields: [{ name: 'table', type: 'select', label: 'variables.connection.table', options: items.map(x => ({ value: x.name, text: x.name })), default: items[0].name }], onChange: (_, v) => show(v.table) });
      replace(body, f, sample);
      show(items[0].name);
    } catch (e) { if (!isAbort(e)) replace(body, errorNotice(e, open)); }
  }
  replace(body, h('p', { class: 'muted' }, t('variables.connection.dataText')), h('div', { class: 'row' }, button({ label: 'variables.connection.showData', icon: 'table', onClick: open })));
  return card({ title: t('variables.connection.data'), body });
}

async function renderConnection(el, ctx, initial, info) {
  let connection = initial;
  const isNew = !connection.id;
  const url = '/connections/' + seg(connection.id || '');
  const update = () => bar.update();
  const f = form({ columns: 2, values: values(connection), fields: fields(info), onChange: update });
  const targets = targetsEditor(info, update);
  targets.setValue(connection.targets || [], connection.activeEnvironment);
  const isDirty = () => f.isDirty() || targets.isDirty();
  /** Eingaben für Speichern und Probe oder null, wenn etwas fehlt. */
  const read = () => {
    const v = f.getValues({ focus: false });
    const list_ = targets.read();
    if (!v.ok) { f.getValues(); return null; }
    if (!list_) return null;
    const all = toInput(info, v.values);
    if (isNew) return { ...all, kind: info.kind, targets: list_ };
    const base = toInput(info, values(connection));
    return { ...Object.fromEntries(Object.entries(all).filter(([k, x]) => !sameValue(x, base[k]))), ...(targets.isDirty() ? { targets: list_ } : {}) };
  };
  const failed = (e) => {
    if (!e.fields) throw e;
    const rest = targets.setErrors(e);
    if (Object.keys(rest).length) return throwRest(f, Object.assign(e, { fields: rest }));
    return false;
  };
  const bar = saveBar({
    ctx, isDirty: () => isNew || isDirty(), onReset: () => { if (isNew) { ctx.guard(() => false); ctx.navigate('#' + LIST); return; } f.reset(); targets.setValue(connection.targets); },
    onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
    onSave: async () => {
      const body = read();
      if (!body) return false;
      try {
        if (isNew) {
          const c = await api.post('/connections', body);
          ctx.guard(() => false);
          toast(t('variables.connection.created', { name: c.name }), 'success');
          ctx.navigate(path(c.id));
          return true;
        }
        const [sent, places] = [f.raw(), targets.raw()];
        const next = await api.patch(url, body, { version: connection.version });
        f.settle(sent);
        targets.settle(places);
        apply(next, true);
        toast(t('ui.common.saved'), 'success');
        return true;
      } catch (e) { return failed(e); }
    },
  });
  if (isNew) ctx.guard(isDirty);

  const head = h('div');
  const outcome = h('div', { class: 'outcome', 'aria-live': 'polite' });
  const extra = h('div', { class: 'more-cards' });
  function apply(c, keep = false) {
    connection = c;
    if (keep) { f.rebase(values(c)); targets.rebase(c.targets, c.activeEnvironment); } else { f.markSaved(values(c)); targets.setValue(c.targets, c.activeEnvironment); }
    bar.update();
    replace(outcome);
    draw();
    drawExtra();
  }
  const drawExtra = () => replace(extra, isNew ? null : [connection.enabled ? dataCard(ctx, connection) : null, usageCard(ctx, '/connections', [connection.id])]);
  const draw = () => keepFocus(head, drawHead, document.getElementById('main'));
  function drawHead() {
    const c = connection;
    replace(head, breadcrumb([{ text: t('ui.nav.connections'), href: ctx.listHref(LIST) }, { text: isNew ? t('variables.connection.create') : c.name }]),
      pageHeader({ title: isNew ? t('variables.connection.create') : c.name, icon: kindIcon(info.kind), subtitle: h('span', { class: 'row' }, chipList([kindName(info.kind)]), isNew ? null : check(c), c.lastCheck ? ago(c.lastCheck.at) : null), actions: [
        { label: 'variables.connection.test', icon: 'play', focus: 'test', onClick: (e) => test(e.currentTarget) },
        ...(isNew ? [] : [{ label: c.enabled ? 'security.disable' : 'security.enable', icon: c.enabled ? 'block' : 'check', focus: 'enabled', onClick: toggle }, { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: remove }])] }),
      !isNew && c.enabled && !c.target ? notice('warning', t('variables.connection.noTargetText')) : null,
      c.lastCheck && !c.lastCheck.ok && c.enabled ? notice('error', [errorText(c.lastCheck.error), ' ', h('span', { class: 'muted' }, ago(c.lastCheck.at))]) : null);
  }
  /** Probiert, was im Formular steht, auch ungespeichert. */
  async function test(btn) {
    const changed = isNew || isDirty();
    const body = changed ? read() : null;
    if (changed && !body) return;
    const environments = targets.environments();
    setBusy(btn, true);
    replace(outcome, loading(t('variables.connection.testing')));
    try {
      const results = [];
      // Jede Umgebung für sich: Die Probe soll auch das Ziel prüfen, das hier gerade nicht gilt.
      for (const environment of environments) results.push(h('div', {}, environments.length > 1 ? h('strong', {}, environmentName(environment)) : null, await tryIt({ id: connection.id, connection: body || undefined, environment })));
      replace(outcome, results);
    } catch (e) {
      replace(outcome);
      try { failed(e); } catch (x) { replace(outcome, errorNotice(x)); }
    }
    setBusy(btn, false);
  }
  async function toggle() {
    try { quiet(await api.patch(url, { enabled: !connection.enabled }, { version: connection.version }), true); } catch (e) { toast(e); }
  }
  async function remove() {
    if (!await confirmDelete('/connections', [connection.id], t('variables.connection.delete'), t('variables.connection.deleteNamed', { name: connection.name }))) return;
    try { await api.del(url, { version: connection.version }); ctx.guard(() => false); toast(t('variables.connection.deleted', { name: connection.name }), 'success'); ctx.navigate(ctx.listHref(LIST)); } catch (e) { toast(e); }
  }
  /** mine: eigene Aktion; offene Eingaben bleiben, die neue Fassung gilt trotzdem. */
  function quiet(c, mine = false) {
    if (!isDirty()) { if (c.version !== connection.version) apply(c); else { connection = c; draw(); } return; }
    if (mine) connection = c;
    else {
      if (c.version !== connection.version) bar.outdated();
      connection = { ...connection, lastCheck: c.lastCheck };
    }
    draw();
  }
  if (!isNew) {
    const refresh = async () => { try { quiet(await api.get(url, { signal: ctx.signal, background: true })); } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); } };
    ctx.onDispose(live.on('connections', (d) => { if (d?.id === connection.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
  }
  drawHead();
  drawExtra();
  bar.update();
  el.append(head, outcome, card({ title: t('variables.connection.general'), body: f }), card({ title: t(info.source === 'file' ? 'variables.connection.fileTitle' : 'variables.connection.target'), body: targets }), extra, bar);
}

const kinds = async (ctx) => (await api.get('/connections/kinds', { signal: ctx.signal })).items;

const detail = {
  id: 'variables.connection', parent: 'variables.connections', route: LIST + '/:id', permission: 'variables.connections',
  async render(el, ctx) {
    const [connection, all] = await Promise.all([api.get('/connections/' + seg(ctx.params.id), { signal: ctx.signal }), kinds(ctx)]);
    ctx.title(connection.name);
    await renderConnection(el, ctx, connection, all.find(k => k.kind === connection.kind));
  },
};

const fresh = {
  id: 'variables.connectionNew', parent: 'variables.connections', route: NEW + ':kind', permission: 'variables.connections',
  async render(el, ctx) {
    const info = (await kinds(ctx)).find(k => k.kind === ctx.params.kind);
    if (!info) { ctx.missing(); return; }
    ctx.title(t('variables.connection.create'));
    await renderConnection(el, ctx, { name: '', kind: info.kind, enabled: true, allowQueries: false, allowWrites: false, allowUnencrypted: false, targets: [] }, info);
  },
};

export default [list, detail, fresh];
