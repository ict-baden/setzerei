// SPDX-License-Identifier: MIT
// Drucker hinzufügen: im Netz suchen, von Hand eintragen oder aus einer Tabelle einlesen. Geprüft wird nur die Verbindung, gedruckt nie.

import { t, h, replace, api, seg, can, fmt, icon, button, card, form, wizard, breadcrumb, pageHeader, notice, table, fileDrop, download, toast, statusDot, stat, errorText, errorNotice, emptyState, isAbort, setBusy, store } from '../kit.js';
import { addSettingsEntry } from '../settings-entry.js';
import { throwRest } from './security-users.js';
import { CONNECTIONS, carrierComputers, carrierText, connectionFields, connectionTest, deviceFields, groupField, mediaFields, mediaOf, nested, poolFields, printerGroups, printerOptions, printerPath, sourceFields, tagsField } from './printers-common.js';

const WAYS = [
  { id: 'suche', icon: 'search', label: 'printers.way.search', text: 'printers.way.searchText', permission: 'printers.discover' },
  { id: 'hand', icon: 'edit', label: 'printers.way.manual', text: 'printers.way.manualText' },
  { id: 'tabelle', icon: 'table', label: 'printers.way.import', text: 'printers.way.importText' },
];

/** Tabellenzelle mit eigenem Eingabefeld. */
const cellInput = (row, name, label, width) => h('input', { type: 'text', class: 'input', value: row[name] || '', maxlength: 100, 'aria-label': label, style: { minWidth: width }, oninput: (e) => { row[name] = e.target.value; } });

export default {
  id: 'printers.add', parent: 'printers.list', route: '/drucker/hinzufuegen', permission: 'printers.manage',
  async render(el, ctx) {
    const [options, groups, profiles] = await Promise.all([printerOptions(), printerGroups(ctx.signal), api.all('/printer-profiles', { query: { sort: 'name' }, signal: ctx.signal })]);
    const ways = WAYS.filter(w => can(w.permission));
    // ohne ein Netz, in dem gesucht werden darf, führt die Suche nirgendwohin
    const scope = can('printers.discover') && !ctx.query.weg ? await api.get('/printers/discover', { signal: ctx.signal }) : null;
    const usual = scope && !scope.networks.length && !scope.computers.length ? 'hand' : ways[0].id;
    const body = h('div');
    const choice = h('div', { class: 'way-cards', role: 'group', 'aria-label': t('printers.way.label') });
    let dirty = () => false;
    ctx.guard(() => dirty());
    const context = { ctx, options, groups, profiles, guard: (fn) => { dirty = fn; }, done: () => { dirty = () => false; } };

    function draw() {
      const way = ways.find(w => w.id === (ctx.query.weg || usual)) || ways[0];
      replace(choice, ways.map(w => h('button', { type: 'button', class: ['way-card', w === way && 'is-on'], 'aria-pressed': String(w === way), 'data-way': w.id, onclick: () => pick(w.id) },
        icon(w.icon, { size: 20 }), h('span', {}, h('strong', {}, t(w.label)), h('span', { class: 'muted small' }, t(w.text))))));
      dirty = () => false;
      replace(body, { suche: searchWay, hand: manualWay, tabelle: importWay }[way.id](context));
    }
    function pick(id) {
      if (id === (ctx.query.weg || usual)) return;
      // über die Adresse, damit die Rückfrage bei ungespeicherten Eingaben greift
      ctx.navigate('#/drucker/hinzufuegen?weg=' + id);
    }
    el.append(breadcrumb([{ text: t('ui.nav.printers'), href: ctx.listHref('/drucker') }, { text: t('printers.add') }]), pageHeader({ title: t('printers.add'), icon: 'printer' }), choice, body);
    draw();
  },
};

// ---------- Von Hand ----------

function manualWay({ ctx, options, groups, profiles, guard, done }) {
  const defaults = {
    connection: 'network', address: '', language: 'zpl', deviceProfile: options.languages.find(l => l.id === 'zpl')?.defaultDeviceProfile ?? null, dpi: 203, certificateSha256: '', groupMode: 'failover', memberIds: [], heads: 1, enabled: true,
    settingsSource: 'label', tags: [], fonts: [], name: ctx.query.name || '',
  };
  const production = store.info?.environment?.kind === 'production';
  const host = h('div');
  let device = null;
  let place = null;

  async function build() {
    const [printers, computers] = await Promise.all([api.all('/printers', { query: { sort: 'name' }, signal: ctx.signal }), carrierComputers(ctx.signal)]);
    const connection = connectionFields({ options, computers, connections: CONNECTIONS.filter(c => c !== 'file' || !production) });
    let sync = null;
    device = form({ columns: 2, values: defaults, onChange: () => { sync?.(); test.hidden = device.raw().connection === 'group'; }, fields: [...connection.fields, ...poolFields(printers)] });
    sync = connection.attach(device);
    const test = connectionTest(device);
    device.append(test);
    device.markSaved();
    place = form({ columns: 2, values: defaults, fields: [
      { name: 'name', type: 'text', label: 'printers.field.name', maxLength: 100, help: 'printers.nameHelp' }, groupField(groups, 'manage'),
      { name: 'location', type: 'text', label: 'printers.field.location', maxLength: 200, optional: true }, { name: 'description', type: 'text', label: 'printers.field.description', maxLength: 1000, optional: true }, tagsField(),
      { type: 'heading', label: 'printers.settings.title', help: 'printers.settings.intro' }, ...sourceFields(profiles),
    ] });
    const extra = form({ columns: 2, values: defaults, fields: [...deviceFields(false), { type: 'heading', label: 'printers.loaded.title', help: 'printers.loaded.help' }, ...mediaFields()] });
    guard(() => device.isDirty() || place.isDirty() || extra.isDirty());
    const isPool = () => device.raw().connection === 'group';
    const w = wizard({
      finishLabel: 'printers.add',
      steps: [
        { id: 'device', label: 'printers.section.connection', render: () => device, next: () => device.getValues().ok },
        { id: 'place', label: 'printers.section.place', render: () => [place, isPool() ? null : h('details', { class: 'more-fields' }, h('summary', {}, t('printers.section.more')), extra)], next: () => place.getValues().ok && (isPool() || extra.getValues().ok) },
      ],
      onFinish: async () => {
        const { loadedMedia, ...rest } = nested({ ...device.getValues().values, ...place.getValues().values, ...(isPool() ? {} : extra.getValues().values) });
        try {
          const p = await api.post('/printers', { ...rest, ...(isPool() ? {} : { loadedMedia: mediaOf(loadedMedia) }) });
          done();
          toast(t('printers.created', { name: p.name }), 'success');
          ctx.navigate(printerPath(p.id) + '?neu=1');
        } catch (e) {
          // Fehler am Feld zeigen, in dem Schritt, zu dem es gehört
          const inDevice = Object.keys(e.fields || {}).some(k => device.input(k));
          if (inDevice) w.goTo('device');
          throwRest(inDevice ? device : place, e);
        }
      },
    });
    replace(host, card({ body: w }));
  }
  build().catch(e => { if (!isAbort(e)) replace(host, errorNotice(e)); });
  return host;
}

// ---------- Im Netz suchen ----------

function searchWay({ ctx, options, groups, profiles, guard, done }) {
  const host = h('div', { class: 'stack' });
  const result = h('div', { class: 'stack' });
  let rows = [];

  /** Trägt ein Netz ein und bleibt hier; gesucht wird erst auf Knopfdruck. */
  async function addNetwork(value) {
    const list = await addSettingsEntry({ section: 'printers.discovery', name: 'networks', title: 'printers.search.addNetwork', text: 'printers.search.addNetworkText', label: 'printers.search.networkField', example: '192.168.10.0/24', value });
    if (list) await build(null).catch(fail);
  }
  const noNetwork = (scope) => [t('printers.search.noNetworkText'), scope.suggested.length ? t('printers.search.suggestedText') : null].filter(Boolean).join(' ');
  const networkActions = (scope) => [...scope.suggested.map((n, i) => ({ text: t('printers.search.addSuggested', { network: n.network }), icon: 'plus', kind: i ? undefined : 'primary', onClick: () => addNetwork(n.network) })),
    { label: 'printers.search.addNetwork', icon: 'edit', kind: scope.suggested.length ? undefined : 'primary', onClick: () => addNetwork('') }];

  async function build(computerId = ctx.query.computer || null, wanted = ctx.query.queue || null) {
    const [scope, computers] = await Promise.all([api.get('/printers/discover', { query: { computerId }, signal: ctx.signal }), carrierComputers(ctx.signal)]);
    replace(result);
    const from = computers.length ? /** @type {HTMLSelectElement} */ (h('select', { class: 'input', id: 'search-from' }, h('option', { value: '' }, t('printers.search.fromServer')), computers.map(c => h('option', { value: c.id, disabled: !c.connected }, carrierText(c))))) : null;
    if (from) {
      from.value = computerId || '';
      // die Auswahl steht danach in der Liste der Netze und Warteschlangen dieses Computers
      from.addEventListener('change', () => { guard(() => false); build(from.value || null, null).then(() => host.querySelector('#search-from')?.focus()).catch(fail); });
    }
    const source = from ? h('div', { class: 'field' }, h('label', { class: 'field-label', for: 'search-from' }, t('printers.search.from')), from) : null;
    if (computerId && !scope.networks.length && !scope.systemQueues.length) {
      replace(host, card({ body: h('div', { class: 'stack' }, h('div', { class: 'search-form' }, source), emptyState({ icon: 'monitor', title: t('printers.search.nothingThere'), text: t('printers.search.nothingThereText'), compact: true })) }), result);
      return;
    }
    if (!scope.networks.length && !scope.systemQueues.length && !from) {
      replace(host, card({ body: emptyState({ icon: 'network', title: t('printers.search.noNetwork'), text: noNetwork(scope), actions: networkActions(scope) }) }));
      return;
    }
    const select = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', id: 'search-network' }, scope.networks.map(n => h('option', { value: n.network }, t('printers.search.network', { network: n.network, count: n.addresses }))),
      scope.systemQueues.length ? h('option', { value: '' }, t(computerId ? 'printers.search.systemComputer' : 'printers.search.system', { count: scope.systemQueues.length })) : null));
    if (computerId && scope.systemQueues.length) select.value = '';
    const go = button({ label: 'printers.search.start', icon: 'search', kind: 'primary', onClick: async () => {
      setBusy(go, true);
      replace(result, h('p', { class: 'muted', role: 'status' }, t('printers.search.running')));
      try {
        if (select.value) found((await api.post('/printers/discover', { network: select.value, computerId }, { signal: ctx.signal })).items.map(d => ({ ...d, connection: 'network', computerId })));
        else if (computerId) {
          const { queues } = await api.get('/computers/' + seg(computerId), { signal: ctx.signal });
          // eine angeklickte Warteschlange steht oben und ist schon angekreuzt
          found(queues.map(q => ({ address: q.name, connection: 'system', computerId, name: q.name, model: q.model, hint: q.driver, known: q.known, existing: q.printer, wanted: q.name === wanted })).sort((a, b) => Number(b.wanted) - Number(a.wanted) || Number(a.known) - Number(b.known)));
        } else {
          const known = new Set((await api.all('/printers', { query: { 'filter.connection': 'system' }, signal: ctx.signal })).filter(p => !p.viaComputer).map(p => p.address));
          found(scope.systemQueues.map(q => ({ address: q, connection: 'system', name: q, known: known.has(q) })));
        }
      } catch (e) { if (!isAbort(e)) replace(result, errorNotice(e)); } finally { setBusy(go, false); }
    } });
    const nothing = !select.options.length;
    go.disabled = nothing;
    replace(host, card({ body: h('div', { class: 'stack' }, h('div', { class: 'search-form' }, source, nothing ? null : h('div', { class: 'field' }, h('label', { class: 'field-label', for: 'search-network' }, t('printers.search.where')), select), nothing ? null : go),
      nothing ? h('div', { class: 'stack' }, notice('info', noNetwork(scope)), h('div', { class: 'row' }, networkActions(scope).map(button))) : h('p', { class: 'muted small' }, t(computerId ? 'printers.search.noteComputer' : 'printers.search.note', { ports: scope.ports.join(', ') }), computerId ? null : [' ', button({ label: 'printers.search.addNetwork', kind: 'ghost', size: 'small', onClick: () => addNetwork('') })])) }), result);
    if (computerId && scope.systemQueues.length) go.click();
  }

  function found(devices) {
    rows = devices.map((d, i) => ({ ...d, key: String(i), label: d.name || [d.manufacturer, d.model].filter(Boolean).join(' ') || d.address, language: d.suggestion?.language || 'zpl', deviceProfile: d.suggestion?.deviceProfile ?? null, picked: !!d.wanted && !d.known }));
    if (!rows.length) { replace(result, card({ body: emptyState({ icon: 'search', title: t('printers.search.none'), text: t('printers.search.noneText') }) })); return; }
    const fresh = rows.filter(r => !r.known).length;
    const dpiOf = (r) => { const p = options.deviceProfiles.find(x => x.id === r.deviceProfile); return p?.resolutions.length ? p.resolutions : options.resolutions; };
    const add = button({ label: 'printers.search.take', icon: 'plus', kind: 'primary', disabled: true, onClick: take });
    const count = () => { const n = rows.filter(r => r.picked).length; add.disabled = !n; add.querySelector('.btn-label').textContent = n ? t('printers.search.takeCount', { count: n }) : t('printers.search.take'); };
    const f = form({ columns: 2, values: { settingsSource: 'label', tags: [] }, fields: [groupField(groups, 'manage'), { name: 'printProfileId', type: 'select', label: 'printers.field.settingsSource', optional: true, hideOptional: true, emptyLabel: 'printers.source.label', options: profiles.map(p => ({ value: p.id, text: p.name })) }, tagsField()] });
    const list = table({
      filter: rows.length > 10, label: t('printers.search.results'), rows, key: 'key', selectable: true, virtual: false, rowClass: (r) => (r.known ? 'row-muted' : ''),
      onSelectionChange: (keys) => { for (const r of rows) r.picked = keys.includes(r.key) && !r.known; count(); },
      columns: [
        { key: 'label', label: 'printers.field.name', width: 210, sortable: false, render: (r) => (r.known ? h('span', { class: 'row' }, r.existing?.name || r.label, h('span', { class: 'chip' }, t('printers.search.known'))) : r.error ? h('div', {}, cellInput(r, 'label', t('printers.field.name'), '160px'), h('div', { class: 'field-error' }, r.error)) : cellInput(r, 'label', t('printers.field.name'), '160px')) },
        { key: 'address', label: 'printers.field.address', width: 150, mono: true },
        { key: 'model', label: 'printers.field.device', minWidth: 150, hideBelow: 700, value: (r) => [r.manufacturer, r.model].filter(Boolean).join(' '), render: (r) => [r.manufacturer, r.model].filter(Boolean).join(' ') || r.hint || h('span', { class: 'muted' }, t('printers.search.silent')) },
        { key: 'language', label: 'printers.field.language', width: 190, sortable: false, render: (r) => {
          if (r.known) return null;
          const s = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', 'aria-label': t('printers.field.language') }, options.languages.filter(l => !l.systemOnly || (r.connection === 'system' && !r.computerId)).map(l => h('option', { value: l.id }, l.name))));
          s.value = r.language;
          s.addEventListener('change', () => { r.language = s.value; r.deviceProfile = options.languages.find(l => l.id === r.language)?.defaultDeviceProfile ?? null; r.dpi = null; list.refreshCells([r.key]); });
          return h('span', {}, s, r.suggestion && r.suggestion.language === r.language ? h('span', { class: 'muted small' }, t('printers.confidence.' + r.suggestion.confidence)) : null);
        } },
        { key: 'dpi', label: 'printers.field.dpi', width: 120, sortable: false, render: (r) => {
          if (r.known) return null;
          const all = dpiOf(r);
          r.dpi ??= all.includes(203) ? 203 : all[0];
          const s = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', 'aria-label': t('printers.field.dpi') }, all.map(d => h('option', { value: String(d) }, t('printers.dpi', { dpi: d })))));
          s.value = String(r.dpi);
          s.addEventListener('change', () => { r.dpi = Number(s.value); });
          return s;
        } },
      ],
    });
    replace(result, card({ title: t('printers.search.found', { count: rows.length, fresh }), body: h('div', { class: 'stack' }, list, fresh ? [h('p', { class: 'muted small' }, t('printers.search.check')), f, h('div', { class: 'row' }, add)] : notice('success', t('printers.search.allKnown')))}));
    if (rows.some(r => r.picked)) list.select(rows.filter(r => r.picked).map(r => r.key));
    guard(() => rows.some(r => r.picked));

    async function take() {
      const v = f.getValues();
      if (!v.ok) return;
      setBusy(add, true);
      let good = 0;
      for (const r of rows.filter(x => x.picked)) {
        try {
          const p = await api.post('/printers', {
            name: r.label.trim(), connection: r.connection, address: r.address, ...(r.computerId ? { computerId: r.computerId } : {}), language: r.language, deviceProfile: r.deviceProfile, dpi: r.dpi, manufacturer: r.manufacturer, model: r.model, groupId: v.values.groupId, tags: v.values.tags,
            settingsSource: v.values.printProfileId ? 'profile' : 'label', ...(v.values.printProfileId ? { printProfileId: v.values.printProfileId } : {}),
          });
          Object.assign(r, { known: true, existing: { id: p.id, name: p.name }, error: null, picked: false });
          good++;
        } catch (e) {
          if (isAbort(e)) return;
          r.error = Object.values(e.fields || {}).flat().map(x => t(x.key, x.args)).join(' ') || errorText(e);
          r.picked = false;
        }
      }
      setBusy(add, false);
      list.clearSelection();
      list.update(rows);
      const bad = rows.some(r => r.error);
      toast(t(bad ? 'printers.search.partly' : 'printers.search.taken', { count: good }), bad ? 'warning' : 'success');
      if (!bad) { done(); ctx.navigate('#/drucker'); }
    }
  }
  const fail = (e) => { if (!isAbort(e)) replace(host, errorNotice(e, () => build(null, null).catch(fail))); };
  build().catch(fail);
  return host;
}

// ---------- Aus einer Tabelle ----------

function importWay({ ctx, groups, guard, done }) {
  const host = h('div', { class: 'stack' });
  /** Inhalt der gewählten Datei: { text } für CSV, { workbook } (Base64) für XLSX. */
  let content = null;
  let fileName = '';
  const shared = form({ fields: [groupField(groups, 'manage', { label: 'printers.import.group', help: 'printers.import.groupHelp' })], onChange: () => { if (content) check(); } });
  const request = () => ({ ...content, updateExisting: update.checked, groupId: shared.getValues({ quiet: true }).values.groupId ?? null });
  const update = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'switch', role: 'switch' }));
  const option = h('label', { class: 'switch-row' }, update, h('span', { class: 'choice-text' }, h('span', {}, t('printers.import.updateExisting')), h('span', { class: 'field-help' }, t('printers.import.updateHelp'))));
  const preview = h('div', { class: 'stack' });
  const read = async (file) => {
    try { content = /\.xlsx$/i.test(file.name) ? { workbook: await base64(file) } : { text: await decode(file) }; fileName = file.name; await check(); } catch (e) { toast(e); }
  };
  update.addEventListener('change', () => { if (content) check(); });
  guard(() => content != null);

  async function check() {
    replace(preview, h('p', { class: 'muted', role: 'status' }, t('ui.common.loading')));
    let r;
    try { r = await api.post('/printers/import/preview', request(), { signal: ctx.signal }); } catch (e) {
      if (isAbort(e)) return;
      build();
      replace(preview, errorNotice(Object.keys(e.fields || {}).length ? Object.values(e.fields).flat().map(x => t(x.key, x.args)).join(' ') : e));
      return;
    }
    // Fehlt eine Pflichtspalte ganz, steht das einmal oben statt an jeder Zeile
    const missing = r.knownColumns.filter(c => !r.columns.includes(c) && r.rows.some(x => x.errors[c]?.some(e => e.key === 'common.required')));
    const names = (list) => list.map(c => t('printers.column.' + c)).join(', ');
    const good = r.rows.filter(x => x.action !== 'error');
    let picked = new Set(good.map(x => String(x.line)));
    const go = button({ label: 'printers.import.run', icon: 'check', kind: 'primary', onClick: run });
    const drawButton = () => { go.disabled = !picked.size; go.querySelector('.btn-label').textContent = t('printers.import.runCount', { count: picked.size }); };
    const columns = r.columns.filter(c => c === 'name' || r.rows.some(x => x.values[c]) || r.rows.some(x => x.errors[c]));
    const grid = h('table', { class: 'tbl-table import-table', 'aria-label': t('printers.import.preview') },
      h('thead', {}, h('tr', {}, h('th', { scope: 'col' }, h('span', { class: 'sr-only' }, t('ui.table.selectRow'))), h('th', { scope: 'col', class: 'num' }, t('printers.import.line')), h('th', { scope: 'col' }, t('printers.import.action')), columns.map(c => h('th', { scope: 'col' }, t('printers.column.' + c))))),
      h('tbody', {}, r.rows.map((x) => {
        const box = h('input', { type: 'checkbox', class: 'check', checked: x.action !== 'error', disabled: x.action === 'error', 'aria-label': t('ui.list.selectNamed', { name: x.values.name || String(x.line) }), onchange: (e) => { if (e.target.checked) picked.add(String(x.line)); else picked.delete(String(x.line)); drawButton(); } });
        // Fehler ohne eigene Spalte in der Vorschau nennen ihr Feld
        const rest = Object.entries(x.errors).filter(([c]) => !columns.includes(c)).flatMap(([c, list]) => list.filter(e => !missing.includes(c) || e.key !== 'common.required').map(e => (r.knownColumns.includes(c) ? t('printers.import.fieldError', { field: t('printers.column.' + c), error: t(e.key, e.args) }) : t(e.key, e.args))));
        return h('tr', { class: x.action === 'error' ? 'has-error' : '' }, h('td', {}, box), h('td', { class: 'num' }, String(x.line)),
          h('td', {}, statusDot({ create: 'good', update: 'busy', error: 'critical' }[x.action], t('printers.import.' + x.action)), rest.map(text => h('div', { class: 'field-error' }, text))),
          columns.map(c => h('td', { class: [x.errors[c] && 'is-bad'] }, x.values[c] || h('span', { class: 'muted' }, '–'), (x.errors[c] || []).map(e => h('div', { class: 'field-error' }, t(e.key, e.args))))));
      })));
    const n = (action) => r.rows.filter(x => x.action === action).length;
    replace(preview, card({ title: t('printers.import.previewOf', { name: fileName }), actions: [{ label: 'printers.import.other', icon: 'undo', kind: 'quiet', onClick: () => { content = null; build(); } }], body: h('div', { class: 'stack' },
      h('div', { class: 'stats' }, stat({ label: t('printers.import.create'), value: fmt.integer(n('create')), tone: n('create') ? 'good' : undefined }), update.checked || n('update') ? stat({ label: t('printers.import.update'), value: fmt.integer(n('update')) }) : null, stat({ label: t('printers.import.error'), value: fmt.integer(n('error')), tone: n('error') ? 'critical' : undefined })),
      missing.length ? notice('error', t('printers.import.missing', { count: missing.length, columns: names(missing) })) : null,
      r.ignoredColumns.length ? notice('warning', [h('p', {}, t('printers.import.ignored', { columns: r.ignoredColumns.join(', ') })), h('p', { class: 'small' }, t('printers.import.expected', { columns: names(r.knownColumns.filter(c => !r.columns.includes(c))) }))]) : null,
      shared, option,
      n('error') ? h('p', { class: 'muted' }, t('printers.import.errorHint')) : null,
      h('div', { class: 'tbl-scroll' }, grid), h('div', { class: 'row' }, go)) }));
    // die Vorschau tritt an die Stelle der Dateiablage
    for (const x of [...host.children]) if (x !== preview) x.remove();
    drawButton();

    async function run() {
      setBusy(go, true);
      try {
        const { results } = await api.post('/printers/import', { ...request(), lines: [...picked].map(Number) });
        done();
        content = null;
        const bad = results.filter(x => x.error);
        const ok = results.length - bad.length;
        if (!bad.length) { toast(t('printers.import.done', { count: ok }), 'success'); ctx.navigate('#/drucker'); return; }
        replace(host, card({ title: t('printers.import.partly', { good: ok, bad: bad.length }), body: [h('ul', { class: 'result-list' }, bad.map(x => h('li', {}, h('strong', {}, t('printers.import.lineOf', { line: x.line, name: x.name })), h('span', {}, errorText(x.error))))), h('div', { class: 'row' }, button({ label: 'printers.import.other', kind: 'primary', onClick: build }), h('a', { href: '#/drucker' }, t('printers.toList')))] }));
      } catch (e) { toast(e); } finally { setBusy(go, false); }
    }
  }

  function build() {
    replace(preview);
    replace(host, card({ body: h('div', { class: 'stack' },
      h('p', { class: 'muted' }, t('printers.import.intro')),
      h('div', { class: 'row' }, ['xlsx', 'csv'].map(format => button({ text: t('printers.import.templateAs', { format: format.toUpperCase() }), icon: 'download', kind: 'quiet', onClick: () => download('/printers/import/template', { query: { format, language: ctx.lang() } }).catch(e => toast(e)) }))),
      fileDrop({ accept: ['.xlsx', '.csv', '.txt'], maxBytes: 5_000_000, onFiles: ([file]) => read(file) }),
      shared, option) }), preview);
  }
  build();
  return host;
}

/** CSV als Text: UTF-8 oder, was Tabellenprogramme unter Windows schreiben, Windows-1252. */
export async function decode(file) {
  const bytes = await file.arrayBuffer();
  try { return new TextDecoder('utf-8', { fatal: true }).decode(bytes); } catch { return new TextDecoder('windows-1252').decode(bytes); }
}

/** Datei als Base64, wie es der Import für Arbeitsmappen erwartet. */
function base64(file) {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result).replace(/^[^,]*,/, ''));
    reader.onerror = () => reject(reader.error);
    reader.readAsDataURL(file);
  });
}
