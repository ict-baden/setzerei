// SPDX-License-Identifier: MIT
// Ein Computer: Zustand, seine Drucker und Warteschlangen, freigegebene Netze. Dazu das Verbinden: anlegen, Code, fertiger Befehl.

import {
  t, h, add, replace, api, seg, can, fmt, ago, button, menu, card, chip, kv, form, table, dialog, breadcrumb, pageHeader, notice, statusDot, copyButton, copyText, isAbort, keepFocus, setBusy, tabs, toast,
} from '../kit.js';
import { created, throwRest } from './security-users.js';
import { groupField, printerGroups, printerPath, printerStatus, queueChips } from './printers-common.js';
import { computerPath, computerState, connectPath, deleteComputer, editSite, followComputers, loadSites, setBlocked, siteField, sitePath, stateTone } from './computers-common.js';

const HOURS = [1, 8, 24, 168];
const NETWORKS = /^[0-9a-f.:/]+$/i;

/** Der eben erzeugte Code samt Computer; er steht nur hier und nie in der Adresse. */
let fresh = null;

const crumbs = (ctx, ...rest) => breadcrumb([{ text: t('computers.nav'), href: ctx.listHref('/computer') }, ...rest]);
const isLocal = (url) => /^(localhost|127\.|\[::1\])/.test(new URL(url).host);

const newCode = async (id, hours) => { fresh = { id, ...await api.post('/computers/' + seg(id) + '/code', { hours }) }; };

// ---------- Anlegen ----------

const newPage = {
  id: 'computers.new', parent: 'computers.list', route: '/computer/neu', permission: 'printers.computers',
  async render(el, ctx) {
    let [sites, groups] = await Promise.all([loadSites(ctx.signal), printerGroups(ctx.signal)]);
    const values = { siteId: ctx.query.standort || null, hours: 1 };
    const f = form({
      columns: 2, values,
      fields: [
        { name: 'name', type: 'text', label: 'computers.field.name', maxLength: 100, help: 'computers.nameHelp', placeholder: 'computers.nameExample' }, siteField(sites, { help: 'computers.siteHelp' }),
        groupField(groups, 'manage', { help: 'computers.groupHelp' }), { name: 'hours', type: 'select', label: 'computers.field.codeValid', options: HOURS.map(x => ({ value: x, text: hoursText(x) })), help: 'computers.codeValidHelp' },
        { name: 'description', type: 'text', label: 'computers.field.description', maxLength: 1000, optional: true, wide: true },
      ],
    });
    const site = f.input('siteId').closest('.field');
    site.append(h('div', { class: 'row' }, button({ label: 'computers.site.create', icon: 'plus', kind: 'quiet', size: 'small', onClick: async () => {
      try {
        const s = await editSite();
        if (!s) return;
        sites = [...sites, s];
        f.input('siteId').append(h('option', { value: s.id }, s.name));
        f.setValues({ siteId: s.id });
      } catch (e) { toast(e); }
    } })));
    const go = button({ label: 'computers.toCommand', kind: 'primary', icon: 'arrowRight', type: 'submit' });
    let busy = false;
    const box = h('form', { class: 'stack', novalidate: true, onsubmit: async (e) => {
      e.preventDefault();
      const v = f.getValues();
      if (!v.ok || busy) return;
      busy = true;
      setBusy(go, true);
      try {
        const { hours, ...rest } = v.values;
        const c = await api.post('/computers', rest);
        ctx.guard(() => false);
        // Scheitert nur der Code, ist der Computer trotzdem angelegt: Die nächste Seite bietet ihn erneut an
        try { await newCode(c.id, hours); } catch (err) { toast(err); }
        ctx.navigate(connectPath(c.id));
      } catch (err) { try { throwRest(f, err); } catch (rest) { toast(rest); } } finally { busy = false; setBusy(go, false); }
    } }, f, h('div', { class: 'row' }, go));
    ctx.guard(f.isDirty);
    add(el, [crumbs(ctx, { text: t('computers.connect') }), pageHeader({ title: t('computers.connect'), icon: 'monitor', subtitle: t('computers.connectIntro') }), card({ body: box })]);
    f.focusFirst();
  },
};

const hoursText = (n) => (n % 24 ? t('computers.hours', { count: n }) : t('computers.days', { count: n / 24 }));

// ---------- Verbinden ----------

/** Befehlszeile als Knoten: umbrochen wird nur zwischen den Angaben, nicht mitten in `--server`. */
const commandLine = (text) => text.split(' ').flatMap((word, i) => [i ? ' ' : null, h('span', { class: 'command-word' }, word)]);

/** Der Befehl für das Terminal des Computers. */
function command(system, code, networks, service) {
  const quoted = (x) => '"' + x + '"';
  return [
    system === 'windows' ? '.\\setzerei-agent.exe' : 'sudo ./setzerei-agent', 'connect', '--server', quoted(code.server), '--code', code.code, ...(code.fingerprint ? ['--fingerprint', code.fingerprint] : []),
    ...(code.server.startsWith('http://') ? ['--allow-http'] : []), ...(networks.length ? ['--networks', quoted(networks.join(';'))] : []), ...(service ? ['--service'] : []),
  ].join(' ');
}

const connectPage = {
  id: 'computers.connect', parent: 'computers.list', route: '/computer/:id/verbinden', permission: 'printers.computers',
  async render(el, ctx) {
    const url = '/computers/' + seg(ctx.params.id);
    let c = await api.get(url, { signal: ctx.signal });
    if (!c.canManage) { ctx.navigate(computerPath(c.id)); return; }
    ctx.title(c.name);
    let code = fresh?.id === c.id && new Date(fresh.expiresAt) > new Date() ? fresh : null;
    fresh = null;
    const before = c.enrolledAt;
    let system = /Windows/.test(navigator.userAgent) ? 'windows' : 'linux';
    let networks = '';
    const host = h('div');
    const done = h('div', { class: 'stack', 'aria-live': 'polite' });
    let finished = false;

    function draw() {
      if (c.state === 'blocked') { replace(host, notice('warning', t('computers.notice.blocked'), { label: 'computers.unblock', onClick: async () => { try { c = await setBlocked(c, false) || c; draw(); } catch (e) { toast(e); } } })); return; }
      if (!code) { drawAsk(); return; }
      const lines = h('div', { class: 'stack' });
      const net = /** @type {HTMLInputElement} */ (h('input', { class: 'input mono', id: 'agent-networks', type: 'text', value: networks, placeholder: '192.168.10.0/24', 'aria-describedby': 'agent-networks-help', spellcheck: 'false', autocomplete: 'off' }));
      const wrong = h('div', { class: 'field-error', id: 'agent-networks-error', role: 'alert' });
      const drawCommand = () => {
        const list = networks.split(/[\s;,]+/).filter(Boolean);
        const bad = list.filter(x => !NETWORKS.test(x));
        replace(wrong, bad.length ? t('computers.networksInvalid', { text: bad.join(', ') }) : null);
        const block = (service) => { const text = command(system, code, bad.length ? [] : list, service); return h('div', { class: 'command' }, h('pre', { class: 'code-block', tabindex: '0', 'aria-label': t('computers.command') }, commandLine(text)), button({ label: 'ui.common.copy', icon: 'copy', size: 'small', onClick: () => copyText(text).then(() => toast(t('ui.common.copied'), 'success')).catch(toast) })); };
        replace(lines, h('p', {}, t('computers.step.run.' + system)), block(true), h('p', { class: 'muted small' }, t('computers.step.service')),
          h('details', { class: 'more-fields' }, h('summary', {}, t('computers.try')), h('div', { class: 'stack' }, h('p', { class: 'muted small' }, t('computers.tryText')), block(false),
            h('div', { class: 'command' }, h('pre', { class: 'code-block', tabindex: '0' }, system === 'windows' ? '.\\setzerei-agent.exe run' : 'sudo ./setzerei-agent run')))));
      };
      net.addEventListener('input', () => { networks = net.value; drawCommand(); });
      const file = h('p', {});
      const drawSystem = () => { replace(file, t('computers.step.get.' + system)); drawCommand(); };
      drawSystem();
      const step = (title, ...body) => h('li', { class: 'connect-step' }, h('h2', { class: 'card-title' }, t(title)), h('div', { class: 'stack' }, body));
      replace(host, isLocal(code.server) ? notice('warning', t('computers.localAddress', { server: code.server }), can('operations.settings') ? { label: 'computers.setAddress', onClick: () => ctx.navigate('#/verwaltung/einstellungen/operations.general') } : undefined) : null,
        code.server.startsWith('http://') && !isLocal(code.server) ? notice('warning', t('computers.noHttps')) : null,
        card({ body: h('ol', { class: 'connect-steps' },
          step('computers.step.get', tabs({ items: [{ id: 'windows', label: 'computers.windows' }, { id: 'linux', label: 'computers.linux' }], active: system, label: t('computers.field.system'), onChange: (id) => { system = id; drawSystem(); } }), file),
          step('computers.step.networks', h('div', { class: 'field' }, h('label', { class: 'field-label', for: 'agent-networks' }, t('computers.field.networks')), net, h('div', { class: 'field-help', id: 'agent-networks-help' }, t('computers.networksHelp')), wrong)),
          step('computers.step.run', lines),
          step('computers.step.wait', done)) }));
      drawWait();
    }

    /** Ohne Code: erst fragen, denn ein neuer macht den vorigen ungültig. */
    function drawAsk() {
      const f = form({ values: { hours: 1 }, fields: [{ name: 'hours', type: 'select', label: 'computers.field.codeValid', options: HOURS.map(x => ({ value: x, text: hoursText(x) })) }] });
      const go = button({ label: 'computers.makeCode', icon: 'key', kind: 'primary', onClick: async () => {
        setBusy(go, true);
        try { await newCode(c.id, f.getValues().values.hours); code = fresh; fresh = null; draw(); } catch (e) { toast(e); } finally { setBusy(go, false); }
      } });
      replace(host, card({ body: h('div', { class: 'stack' }, h('p', {}, t(c.enrolledAt ? 'computers.reconnectText' : 'computers.makeCodeText')), c.codeExpiresAt ? notice('info', t('computers.codeReplaces', { at: fmt.dateTime(c.codeExpiresAt) })) : null, f, h('div', { class: 'row' }, go)) }));
    }

    function drawWait() {
      const ready = c.enrolledAt && c.enrolledAt !== before;
      if (ready && !finished) { finished = true; replace(host, card({ body: done })); } // die Schritte sind erledigt, was jetzt zählt, steht oben
      if (ready && c.state === 'connected') {
        const queues = c.queues.filter(q => !q.known).length;
        replace(done, statusDot('good', t('computers.connected', { name: c.name, machine: c.machine || '' })),
          h('p', {}, queues ? t('computers.connectedQueues', { count: queues }) : t('computers.connectedNone')),
          h('div', { class: 'row' }, c.canAddPrinters ? button({ label: 'computers.addPrinters', icon: 'plus', kind: 'primary', onClick: () => ctx.navigate(addPath(c.id)) }) : null, button({ label: 'computers.toComputer', onClick: () => ctx.navigate(computerPath(c.id)) })));
      } else if (ready) replace(done, statusDot('busy', t('computers.enrolled')), h('p', { class: 'muted small' }, t('computers.enrolledText')));
      else {
        const over = new Date(code.expiresAt) <= new Date();
        replace(done, over ? [notice('warning', t('computers.codeOver'), { label: 'computers.makeCode', onClick: () => { code = null; draw(); } })]
          : [statusDot('busy', t('computers.waiting')), h('p', { class: 'muted small' }, t('computers.codeUntil', { at: fmt.dateTime(code.expiresAt) }))]);
      }
    }

    followComputers(ctx, async () => { c = await api.get(url, { signal: ctx.signal, background: true }); if (code) drawWait(); }, ['computers']);
    const clock = setInterval(() => { if (code && c.enrolledAt === before && new Date(code.expiresAt) <= new Date()) drawWait(); }, 15_000);
    ctx.onDispose(() => clearInterval(clock));
    draw();
    add(el, [crumbs(ctx, { text: c.name, href: computerPath(c.id) }, { text: t(c.enrolledAt ? 'computers.reconnect' : 'computers.connect') }), pageHeader({ title: t('computers.connectNamed', { name: c.name }), icon: 'monitor' }), host]);
  },
};

const addPath = (id) => '#/drucker/hinzufuegen?weg=suche&computer=' + encodeURIComponent(id);

// ---------- Ein Computer ----------

/** Name, Standort, Gruppe und Beschreibung ändern. */
async function editComputer(c, ctx) {
  const [sites, groups] = await Promise.all([loadSites(ctx.signal), printerGroups(ctx.signal)]);
  const place = groupField(groups, 'manage', { help: 'computers.groupHelp' });
  if (c.group && !place.options.some(x => x.value === c.group.id)) place.options.unshift({ value: c.group.id, text: c.group.name });
  const f = form({
    values: { name: c.name, siteId: c.site?.id ?? null, groupId: c.group?.id ?? null, description: c.description },
    fields: [{ name: 'name', type: 'text', label: 'computers.field.name', maxLength: 100 }, siteField(sites), place, { name: 'description', type: 'textarea', rows: 2, label: 'computers.field.description', maxLength: 1000, optional: true }],
  });
  return dialog({
    title: t('computers.edit'), icon: 'monitor', body: f, isDirty: f.isDirty,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await api.patch('/computers/' + seg(c.id), f.changes(), { version: c.version }); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
}

const detailPage = {
  id: 'computers.detail', parent: 'computers.list', route: '/computer/:id',
  async render(el, ctx) {
    const url = '/computers/' + seg(ctx.params.id);
    const load = () => Promise.all([
      api.get(url, { signal: ctx.signal, background: true }), api.get('/printers', { query: { 'filter.computerId': ctx.params.id, sort: 'name', limit: 200 }, signal: ctx.signal, background: true }),
    ]);
    let [c, { items: printers }] = await load();
    ctx.title(c.name);
    const inventory = can('printers.computers') || can('printers.manage');
    const head = h('div');
    const banner = h('div', { class: 'stack printer-notices' });
    const side = h('div');
    const printerTable = table({
      label: t('computers.printers.title'), rows: printers, key: 'id', filter: printers.length > 10, sort: { key: 'name' }, onRowClick: (p) => ctx.navigate(printerPath(p.id)),
      columns: [
        { key: 'name', label: 'printers.field.name', minWidth: 150, render: (p) => h('a', { class: 'row-link', href: printerPath(p.id) }, p.name) },
        { key: 'status', label: 'printers.field.status', minWidth: 170, hideBelow: 520, value: (p) => p.status.health, render: (p) => h('span', { class: 'row' }, printerStatus(p), queueChips(p)), under: printerStatus },
        { key: 'address', label: 'printers.field.address', width: 200, mono: true, hideBelow: 700, under: (p) => p.address },
      ],
      empty: { icon: 'printer', title: t('computers.printers.empty'), text: t('computers.printers.emptyText') },
    });
    const queueTable = table({
      label: t('computers.queues.reported'), rows: c.queues, key: 'id', filter: c.queues.length > 10, sort: { key: 'name' },
      columns: [
        { key: 'name', label: 'computers.field.queue', minWidth: 170, render: (q) => h('span', { class: 'row' }, q.name, q.isDefault ? chip(t('computers.queues.default')) : null) },
        { key: 'driver', label: 'computers.field.driver', minWidth: 160, hideBelow: 620, value: (q) => q.driver || '', render: (q) => [q.driver, q.driverVersion].filter(Boolean).join(' · ') || null, under: (q) => [q.driver, q.driverVersion].filter(Boolean).join(' · ') },
        { key: 'port', label: 'computers.field.port', width: 150, mono: true, hideBelow: 1000 },
        { key: 'printer', label: 'computers.field.printer', width: 190, value: (q) => q.printer?.name || '', render: (q) => (q.printer ? h('a', { href: printerPath(q.printer.id) }, q.printer.name) : q.known ? h('span', { class: 'muted' }, t('computers.queues.hidden'))
          : c.canAddPrinters && c.state === 'connected' ? button({ label: 'computers.queues.setUp', icon: 'plus', size: 'small', attrs: { 'aria-label': t('computers.queues.setUpNamed', { name: q.name }) }, onClick: () => ctx.navigate(addPath(c.id) + '&queue=' + encodeURIComponent(q.name)) }) : h('span', { class: 'muted' }, t('computers.queues.unknown'))) },
      ],
      empty: { icon: 'list', title: t('computers.queues.none'), text: t('computers.queues.noneText') },
    });
    const queueNotes = h('div', { class: 'stack' });

    function drawHead() {
      const more = c.canManage ? [
        { label: 'computers.edit', icon: 'edit', onClick: edit }, c.state !== 'blocked' && c.state !== 'pending' && { label: 'computers.reconnect', icon: 'key', onClick: () => ctx.navigate(connectPath(c.id)) },
        { label: c.state === 'blocked' ? 'computers.unblock' : 'computers.block', icon: c.state === 'blocked' ? 'unlock' : 'block', onClick: () => block(c.state !== 'blocked') },
        null, { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: remove },
      ].filter(x => x !== false) : [];
      const moreButton = more.length ? button({ icon: 'more', title: 'ui.table.moreActions', focus: 'more', attrs: { 'aria-haspopup': 'menu' }, onClick: () => menu(moreButton, more) }) : null;
      replace(head, crumbs(ctx, { text: c.name }), pageHeader({
        title: c.name, icon: 'monitor', subtitle: h('span', { class: 'row' }, computerState(c), c.site ? h('a', { href: sitePath(c.site.id) }, c.site.name) : null, c.group ? h('span', { class: 'muted' }, c.group.name) : null),
        actions: [c.canAddPrinters && c.state === 'connected' && { label: 'computers.addPrinters', icon: 'plus', kind: 'primary', focus: 'add', onClick: () => ctx.navigate(addPath(c.id)) }, moreButton].filter(Boolean),
      }));
      const connect = c.canManage ? { label: 'computers.connectNow', kind: 'primary', onClick: () => ctx.navigate(connectPath(c.id)) } : undefined;
      const waiting = c.waitingJobs ? ' ' + t('computers.notice.jobs', { count: c.waitingJobs }) : '';
      replace(banner,
        c.state === 'pending' ? notice('info', t('computers.notice.pending'), connect) : null,
        c.state === 'disconnected' ? notice('error', [h('p', {}, t('computers.notice.disconnected', { at: c.seenAt ? fmt.dateTime(c.seenAt) : '–' }) + waiting), h('p', { class: 'small' }, t('computers.notice.disconnectedHelp'))]) : null,
        c.state === 'updateRequired' ? notice('warning', t('computers.notice.updateRequired', { version: c.agentVersion || '?' }) + waiting) : null,
        c.state === 'blocked' ? notice('warning', t('computers.notice.blocked') + waiting, c.canManage ? { label: 'computers.unblock', onClick: () => block(false) } : undefined) : null);
    }

    function drawBody() {
      const technical = (x) => (x ? h('span', { class: 'mono' }, x) : null);
      refreshButton.disabled = c.state !== 'connected';
      queueCard.hidden = !inventory || !c.enrolledAt;
      printerTable.update(printers);
      queueTable.update(c.queues);
      replace(queueNotes, c.queueProblem ? notice('warning', t('computers.queues.problem', { text: c.queueProblem })) : null, c.hiddenQueues ? h('p', { class: 'muted small' }, t('computers.queues.blockedCount', { count: c.hiddenQueues })) : null);
      replace(side,
        card({ title: t('computers.about'), className: 'printer-state tone-' + stateTone(c.state), body: kv([
          [t('computers.field.state'), computerState(c)], c.state === 'connected' && c.since ? [t('computers.field.since'), fmt.dateTime(c.since)] : null,
          c.state !== 'connected' && c.seenAt ? [t('computers.field.seenAt'), ago(c.seenAt)] : null,
          [t('computers.field.machine'), c.machine], [t('computers.field.system'), c.system], [t('computers.field.agentVersion'), c.agentVersion], [t('computers.field.from'), c.address ? h('span', { class: 'row' }, technical(c.address), copyButton(c.address)) : null],
          c.enrolledAt ? [t('computers.field.enrolledAt'), fmt.dateTime(c.enrolledAt)] : null, c.codeExpiresAt ? [t('computers.field.codeOpen'), t('computers.codeOpenUntil', { at: fmt.dateTime(c.codeExpiresAt) })] : null,
          [t('computers.field.description'), c.description],
        ].filter(Boolean), { skipEmpty: true }) }),
        inventory && c.inventoryAt ? card({ title: t('computers.networks.title'), body: h('div', { class: 'stack' }, c.networks.length ? [h('ul', { class: 'token-list' }, c.networks.map(n => h('li', {}, technical(n)))), h('p', { class: 'muted small' }, t('computers.networks.ports', { ports: c.ports.join(', ') }))] : h('p', { class: 'muted' }, t('computers.networks.none')),
          h('p', { class: 'muted small' }, t('computers.networks.help')), h('pre', { class: 'code-block', tabindex: '0' }, commandLine('setzerei-agent networks allow 192.168.10.0/24'))) }) : null,
        h('p', { class: 'muted small side-note' }, t('printers.createdLine', { created: created(c.createdAt, c.createdBy), updated: created(c.updatedAt, c.updatedBy) })));
    }

    async function edit() { try { if (await editComputer(c, ctx)) { toast(t('ui.common.saved'), 'success'); await reload(); } } catch (e) { toast(e); } }
    async function block(blocked) { try { if (await setBlocked(c, blocked)) await reload(); } catch (e) { toast(e); } }
    async function remove() { try { if (await deleteComputer(c)) ctx.navigate(ctx.listHref('/computer')); } catch (e) { toast(e); } }

    const draw = () => { keepFocus(head, drawHead, document.getElementById('main')); drawBody(); };
    async function reload() {
      try { [c, { items: printers }] = await load(); ctx.title(c.name); draw(); } catch (e) { if (isAbort(e)) return; if (e.status === 404) ctx.missing(); else throw e; }
    }
    const refreshButton = button({ icon: 'refresh', title: 'computers.queues.refresh', size: 'small', kind: 'ghost', onClick: async () => {
      setBusy(refreshButton, true);
      try { await api.post(url + '/refresh'); toast(t('computers.queues.refreshing'), 'info'); } catch (e) { toast(e); } finally { setBusy(refreshButton, false); }
    } });
    const queueCard = card({ title: t('computers.queues.reported'), actions: [refreshButton], body: h('div', { class: 'stack' }, h('p', { class: 'muted small' }, t('computers.queues.reportedText')), queueNotes, queueTable) });
    followComputers(ctx, reload);
    drawHead();
    drawBody();
    add(el, [head, banner, h('div', { class: 'grid-main-side' }, h('div', {}, card({ title: t('computers.printers.title'), body: printerTable }), queueCard), side)]);
  },
};

export default [newPage, connectPage, detailPage];
