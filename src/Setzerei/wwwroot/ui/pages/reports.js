// SPDX-License-Identifier: MIT
// Auswertung: Mengen und Fehler eines Zeitraums nach einer Aufteilung, im Vergleich, als Verlauf oder Rangfolge und als Tabelle.
// Alle Angaben stehen in der Adresse; eine Ansicht ist diese Adresse unter einem Namen.

import { t, h, replace, api, can, fmt, live, debounce, hashFor, isoDay, parseDay, resolvePeriod, sameValue, download, barChart, rankChart, button, card, confirm, dialog, emptyState, errorNotice, form, icon, isAbort, loading, menu, pageHeader, pickPanel, picksText, formatPicks, periodPicker, popover, stat, table, tabs, toast, notice, sharedViews, askView } from '../kit.js';
import { errorName, materialName, named } from './history-common.js';

/** Aufteilungen; error zählt Meldungen, alle anderen zählen Druckaufträge. */
const DIMENSIONS = ['template', 'printer', 'printerGroup', 'person', 'source', 'origin', 'computer', 'material', 'error'];
/** Filter, die es bei Fehlern gibt; die übrigen Aufteilungen haben alle außer error. */
const ERROR_FILTERS = ['template', 'printer', 'printerGroup', 'source', 'computer', 'error'];
const PERIODS = ['today', 'yesterday', 'last7d', 'last30d', 'thisMonth', 'lastMonth', 'thisYear'];
const DEFAULTS = { by: 'template', period: 'last30d', compare: 'previous', measure: 'labels', chart: 'time' };
const filtersOf = (by) => (by === 'error' ? ERROR_FILTERS : DIMENSIONS.filter(x => x !== 'error'));
const rate = (n) => (n.jobs ? n.errors / n.jobs : null);

/** Anzeigename einer Zeile. */
export function rowName(by, key, label) {
  if (key == null) return t('reports.unknown');
  if (by === 'source') return named('printing.source.', key);
  if (by === 'error') return errorName(key);
  if (by === 'material') return materialName(key);
  return label || key;
}

/** Erster und letzter Tag eines Zeitraums für die API. */
function days(period) {
  const r = resolvePeriod(period) || resolvePeriod(DEFAULTS.period);
  const today = new Date();
  const to = r.to ? new Date(r.to.getTime() - 1) : today;
  return { from: isoDay(r.from || new Date(to.getFullYear() - 1, to.getMonth(), to.getDate() + 1)), to: isoDay(to) };
}

const rangeText = (from, to) => (from === to ? fmt.date(parseDay(from)) : t('ui.period.range', { from: fmt.date(parseDay(from)), to: fmt.date(parseDay(to)) }));
const sliceName = (interval, s) => (interval === 'month' ? fmt.month(parseDay(s.from)) : fmt.day(parseDay(s.from)));

/** Veränderung gegenüber dem Vergleichszeitraum als Text, z. B. „+12 %“. */
function change(now, before) {
  if (before == null) return null;
  if (!before) return now ? t('reports.changeNew') : t('reports.changeNone');
  const p = (now - before) / before;
  return Math.abs(p) < 0.005 ? t('reports.changeNone') : fmt.number(p, { style: 'percent', maximumFractionDigits: 0, signDisplay: 'always' });
}

export default {
  id: 'reports', route: '/auswertung', nav: { section: 'reports', label: 'ui.nav.reports', icon: 'report', order: 10, permission: 'reports.view' },
  render(el, ctx) {
    const known = [...Object.keys(DEFAULTS), ...DIMENSIONS, 'view'];
    const read = (q) => Object.fromEntries(Object.entries(q).filter(([k, v]) => known.includes(k) && v));
    let state = read(ctx.query);
    let result = null;
    let run = null;
    const value = (k) => state[k] || DEFAULTS[k];
    const by = () => (DIMENSIONS.includes(value('by')) ? value('by') : DEFAULTS.by);
    const measure = () => (by() === 'error' ? 'errors' : ['labels', 'jobs', 'errors'].includes(value('measure')) ? value('measure') : 'labels');
    const store = sharedViews('reports', { canShare: can('reports.manage') });

    function query(dimension = by(), except = null) {
      const q = { by: dimension, ...days(value('period')) };
      if (value('compare') !== 'none') q.compare = value('compare');
      for (const d of filtersOf(dimension)) if (state[d] && d !== except) q['filter.' + d] = state[d].split(',').map(x => decodeURIComponent(x.split('~')[0]).replace(/\\/g, '\\\\').replace(/,/g, '\\,')).join(',');
      return q;
    }
    function set(patch, keepView = false) {
      const next = Object.fromEntries(Object.entries({ ...state, ...patch }).filter(([k, v]) => v != null && v !== '' && v !== DEFAULTS[k]));
      if (!keepView) delete next.view;
      if (sameValue(next, state)) return;
      const reload = ['by', 'period', 'compare', ...DIMENSIONS].some(k => next[k] !== state[k]);
      state = next;
      ctx.setQuery(state);
      drawBar();
      if (reload) load(); else draw();
    }

    // ----- Leiste -----
    const bar = h('div', { class: 'report-bar' });
    const parts = h('div', { class: 'report-body', 'aria-live': 'off' }, loading());
    const nav = tabs({ items: DIMENSIONS.map(id => ({ id, label: 'reports.by.' + id })), active: by(), label: t('reports.by'), onChange: (id) => set({ by: id }) });
    const pick = (label, text, items) => {
      const b = h('button', { type: 'button', class: 'btn btn-pick', 'aria-haspopup': 'menu', dataset: { focus: label } }, h('span', { class: 'btn-label' }, h('span', { class: 'filter-name' }, t(label) + ':'), h('span', { class: 'filter-value' }, text)), icon('chevronDown', { size: 13 }));
      b.addEventListener('click', () => menu(b, items));
      return b;
    };
    function filterButton(d) {
      const off = !filtersOf(by()).includes(d);
      const text = picksText(state[d], (v, l) => rowName(d, v, l));
      const b = h('button', { type: 'button', class: ['btn btn-pick btn-filter', !off && 'is-on'], 'aria-haspopup': 'dialog', title: off ? t('reports.filterOff') : undefined, disabled: off, dataset: { focus: 'filter:' + d } },
        h('span', { class: 'btn-label' }, h('span', { class: 'filter-name' }, t('reports.by.' + d) + (text ? ':' : '')), text ? h('span', { class: 'filter-value' }, text) : null), icon('chevronDown', { size: 13 }));
      b.addEventListener('click', () => openFilter(b, d));
      return b;
    }
    function openFilter(anchor, d) {
      popover(anchor, () => pickPanel({
        label: t('reports.by.' + d), value: state[d], text: (v, l) => rowName(d, v, l), onChange: (v) => set({ [d]: v }),
        load: async (q, signal) => {
          const { rows } = await api.get('/reports', { query: { ...query(d, d), compare: null }, signal, background: true });
          const need = q.toLowerCase();
          return rows.filter(r => r.key != null && rowName(d, r.key, r.label).toLowerCase().includes(need)).slice(0, 100).map(r => ({ value: r.key, label: r.label, count: d === 'error' ? r.numbers.errors : r.numbers.jobs }));
        },
      }), { label: t('reports.by.' + d) });
    }
    const viewQuery = () => { const { view: _v, ...rest } = state; return rest; };
    const currentView = () => store.items().find(v => v.id === state.view) || store.items().find(v => sameValue(v.query, viewQuery())) || null;
    function views(anchor) {
      const cur = currentView();
      const entry = (v) => ({ text: v.name, checked: cur?.id === v.id, onClick: () => apply(v) });
      const own = store.items().filter(v => !v.shared);
      const shared = store.items().filter(v => v.shared);
      menu(anchor, [
        { label: 'reports.view.standard', checked: !Object.keys(viewQuery()).length, onClick: () => apply(null) },
        ...(shared.length ? [null, { heading: t('ui.view.shared') }, ...shared.map(entry)] : []), ...(own.length ? [null, { heading: t('ui.view.own') }, ...own.map(entry)] : []), null,
        { label: 'ui.view.save', icon: 'save', onClick: async () => { const v = await askView(store, cur?.editable ? cur : null, () => ({ query: viewQuery() })); if (v) { state = { ...state, view: v.id }; ctx.setQuery(state); drawBar(); } } },
        cur?.editable ? { label: 'ui.view.delete', icon: 'trash', danger: true, onClick: () => removeView(cur) } : null,
      ].filter((x, i, a) => x || i < a.length - 1));
    }
    const apply = (v) => { nav.select((v?.query.by) || DEFAULTS.by); set({ ...Object.fromEntries(known.map(k => [k, null])), ...(v?.query || {}), view: v?.id }, true); };
    async function removeView(v) {
      if (!await confirm({ title: t('ui.view.delete'), text: t(v.shared ? 'ui.view.deleteSharedText' : 'ui.view.deleteText', { name: v.name }), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await store.remove(v); drawBar(); } catch (e) { toast(e); }
    }
    function drawBar() {
      const focus = bar.contains(document.activeElement) ? document.activeElement.dataset.focus : null;
      const cur = currentView();
      const used = DIMENSIONS.filter(d => state[d]);
      const viewBtn = h('button', { type: 'button', class: 'btn btn-pick btn-quiet', 'aria-haspopup': 'menu', dataset: { focus: 'views' }, onclick: () => views(viewBtn) }, icon('list', { size: 15 }), h('span', { class: 'btn-label' }, cur ? cur.name : t(Object.keys(viewQuery()).length ? 'ui.view.custom' : 'reports.view.standard')), icon('chevronDown', { size: 13 }));
      const more = button({ icon: 'plus', label: 'ui.list.addFilter', kind: 'ghost', focus: 'filter+', attrs: { 'aria-haspopup': 'menu' } });
      more.addEventListener('click', () => menu(more, filtersOf(by()).filter(d => !state[d]).map(d => ({ label: 'reports.by.' + d, onClick: () => openFilter(bar.querySelector('[data-focus="filter+"]'), d) }))));
      const period = periodPicker({ value: value('period'), optional: false, periods: PERIODS, onChange: (v) => set({ period: v }) });
      period.dataset.focus = 'period';
      replace(bar, viewBtn, period,
        pick('reports.compare', t('reports.compare.' + value('compare')), ['none', 'previous', 'lastYear'].map(x => ({ label: 'reports.compare.' + x, checked: value('compare') === x, onClick: () => set({ compare: x }) }))),
        used.map(filterButton), more, used.length ? button({ label: 'ui.list.reset', kind: 'ghost', focus: 'reset', onClick: () => set(Object.fromEntries(DIMENSIONS.map(d => [d, null]))) }) : null);
      if (focus) bar.querySelector('[data-focus="' + CSS.escape(focus) + '"]')?.focus({ preventScroll: true });
    }

    // ----- Inhalt -----
    /** Personen auszuwerten ist eine Entscheidung des Betriebs, kein Fehler: sagen, wo sie steht. */
    const personsOff = () => emptyState({
      icon: 'user', title: t('reports.userReportOffTitle'), text: t('reports.userReportAsk'),
      actions: [can('operations.settings') && { label: 'reports.userReportOpen', icon: 'settings', onClick: () => ctx.navigate('#/verwaltung/einstellungen/history.recording') }],
    });
    async function load(quiet = false) {
      run?.abort();
      run = new AbortController();
      const { signal } = run;
      if (!quiet) parts.classList.add('is-loading');
      try {
        const r = await api.get('/reports', { query: query(), signal, background: quiet });
        if (signal.aborted) return;
        result = r;
        draw();
      } catch (e) {
        if (isAbort(e) || signal.aborted || quiet) return;
        result = null;
        replace(parts, e.key === 'reports.userReportOff' ? personsOff() : errorNotice(e, () => load()));
      } finally { if (!signal.aborted) parts.classList.remove('is-loading'); }
    }
    function drill(row) {
      const d = by();
      const label = rowName(d, row.key, row.label);
      const link = jobsLink(d, row);
      return [
        { heading: label },
        ...(row.key == null ? [] : filtersOf(d).filter(x => x !== d && filtersOf(x).includes(d)).map(x => ({ text: t('reports.drill', { dimension: t('reports.by.' + x) }), icon: 'chart', onClick: () => { nav.select(x); set({ by: x, [d]: formatPicks([{ value: row.key, label: row.label }]) }); } }))),
        link ? null : undefined, link || undefined,
      ].filter(x => x !== undefined);
    }
    /** Weg zu den einzelnen Einträgen einer Zeile oder undefined. */
    function jobsLink(d, row) {
      if (row.key == null || d === 'printerGroup') return undefined;
      const pick = formatPicks([{ value: row.key, label: row.label }]);
      if (d === 'error') return can('history.viewAlerts') ? { label: 'reports.showErrors', icon: 'error', onClick: () => ctx.navigate(hashFor('/verlauf/fehler', { at: value('period'), [named('event.', row.key) === row.key ? 'error' : 'type']: pick })) } : undefined;
      if (!can('history.viewAll')) return undefined;
      const v = d === 'source' ? encodeURIComponent(row.key) : d === 'person' ? row.key + '~' + (row.label || '') : pick;
      return { label: 'reports.showJobs', icon: 'print', onClick: () => ctx.navigate(hashFor('/verlauf/auftraege', { createdAt: value('period'), [d]: v })) };
    }
    function numbers(r) {
      const p = r.previousTotal;
      const sub = (now, before) => (p ? h('span', {}, h('strong', {}, change(now, before)), ' ', t('reports.against', { value: fmt.integer(before) })) : null);
      const errors = stat({ label: t('reports.errors'), icon: 'error', value: fmt.integer(r.total.errors), sub: sub(r.total.errors, p?.errors), tone: r.total.errors ? 'critical' : undefined });
      if (r.by === 'error') return h('div', { class: 'stats' }, errors, stat({ label: t('reports.kinds'), icon: 'list', value: fmt.integer(r.rows.filter(x => x.numbers.errors).length) }));
      return h('div', { class: 'stats' }, stat({ label: t('reports.labels'), icon: 'print', value: fmt.integer(r.total.labels), sub: sub(r.total.labels, p?.labels) }),
        stat({ label: t('reports.jobs'), icon: 'file', value: fmt.integer(r.total.jobs), sub: sub(r.total.jobs, p?.jobs) }), errors,
        stat({ label: t('reports.errorRate'), icon: 'chart', value: rate(r.total) == null ? '–' : fmt.percent(rate(r.total), 1), sub: p && rate(p) != null ? t('reports.before', { value: fmt.percent(rate(p), 1) }) : null }));
    }
    const segment = (label, items, current, onPick) => h('div', { class: 'segment', role: 'group', 'aria-label': t(label) }, items.map(([id, text]) => button({ text: t(text), size: 'small', kind: 'ghost', pressed: id === current, focus: label + id, onClick: () => onPick(id) })));
    function chart(r) {
      const m = measure();
      const name = t('reports.' + m);
      const kind = value('chart') === 'rank' ? 'rank' : 'time';
      const top = [...r.rows].sort((a, b) => b.numbers[m] - a.numbers[m]).slice(0, 12).filter(x => x.numbers[m] || x.previous?.[m]);
      const body = kind === 'time'
        ? barChart({ label: t('reports.chartTime', { measure: name }), integer: true, height: 240, labels: r.timeline.map(s => sliceName(r.interval, s)), series: [{ id: m, label: name, values: r.timeline.map(s => s.numbers[m]), slot: 0 }],
          onPick: (i) => { const s = r.timeline[i]; set({ period: s.from + '..' + s.to }); } })
        : top.length ? rankChart({ label: t('reports.chartRank', { measure: name }), previousLabel: r.previousFrom ? rangeText(r.previousFrom, r.previousTo) : undefined, rows: top.map(x => ({ label: rowName(r.by, x.key, x.label), value: x.numbers[m], previous: x.previous?.[m] })) })
          : h('div', { class: 'chart-empty chart-empty-block' }, t('ui.chart.empty'));
      return card({ title: kind === 'time' ? t('reports.chartTime', { measure: name }) : t('reports.chartRank', { measure: name }), body, actions: [
        r.by === 'error' ? null : segment('reports.measure', [['labels', 'reports.labels'], ['jobs', 'reports.jobs'], ['errors', 'reports.errors']], m, (id) => set({ measure: id }, true)),
        segment('reports.chart', [['time', 'reports.chart.time'], ['rank', 'reports.chart.rank']], kind, (id) => set({ chart: id }, true))] });
    }
    function rows(r) {
      const m = measure();
      const onlyErrors = r.by === 'error';
      const share = (x) => (r.total[m] ? x.numbers[m] / r.total[m] : 0);
      const num = (key, label, get, more = {}) => ({ key, label, width: 96, align: 'end', value: get, render: (x) => fmt.integer(get(x)), ...more });
      return table({
        label: t('reports.by.' + r.by), rows: r.rows.map((x, i) => ({ ...x, id: String(i) })), sort: { key: m, dir: 'desc' }, onRowClick: (x, e) => openRow(x, e), filter: r.rows.length > 8,
        rowActions: (x) => drill(x).filter(a => a && !a.heading).map((a, i) => ({ id: 'a' + i, ...a, label: a.label || undefined })),
        columns: [
          { key: 'name', label: 'reports.by.' + r.by, minWidth: 120, value: (x) => rowName(r.by, x.key, x.label), render: (x) => h('span', { class: x.key == null && 'muted' }, rowName(r.by, x.key, x.label)) },
          onlyErrors ? null : num('labels', 'reports.labels', x => x.numbers.labels, { hideBelow: m === 'labels' ? undefined : 560 }),
          { key: 'share', label: 'reports.share', width: 150, hideBelow: 640, value: share, render: (x) => h('span', { class: 'share' }, h('span', { class: 'share-track', 'aria-hidden': 'true' }, h('span', { class: 'share-bar', style: { width: (100 * share(x)).toFixed(1) + '%' } })), h('span', {}, fmt.percent(share(x), 1))) },
          onlyErrors ? null : num('jobs', 'reports.jobs', x => x.numbers.jobs, { hideBelow: m === 'jobs' ? undefined : 700, under: (x) => t('reports.jobs') + ': ' + fmt.integer(x.numbers.jobs) }),
          num('errors', 'reports.errors', x => x.numbers.errors, { hideBelow: m === 'errors' ? undefined : 500, under: (x) => (x.numbers.errors ? t('reports.errors') + ': ' + fmt.integer(x.numbers.errors) : null) }),
          onlyErrors ? null : { key: 'rate', label: 'reports.errorRate', width: 120, align: 'end', hideBelow: 900, value: x => rate(x.numbers), render: (x) => (rate(x.numbers) == null ? '–' : fmt.percent(rate(x.numbers), 1)) },
          r.previousTotal ? { key: 'change', label: 'reports.change', width: 130, align: 'end', hideBelow: 800, value: x => x.numbers[m] - (x.previous?.[m] || 0), render: (x) => h('span', { title: t('reports.before', { value: fmt.integer(x.previous?.[m] || 0) }) }, change(x.numbers[m], x.previous?.[m] || 0)) } : null,
        ].filter(Boolean),
      });
    }
    function openRow(x, e) {
      const items = drill(x);
      const at = /** @type {HTMLElement} */ (e?.target)?.closest?.('tr')?.querySelector('td') || parts;
      if (items.length > 1) menu(at, items);
    }
    function draw() {
      if (!result) return;
      const r = result;
      const focus = parts.contains(document.activeElement) ? document.activeElement.dataset.focus : null;
      const none = !r.total.jobs && !r.total.errors && !r.total.labels && !r.previousTotal?.jobs && !r.previousTotal?.errors;
      replace(parts, h('p', { class: 'report-range muted' }, rangeText(r.from, r.to), r.previousFrom ? ' · ' + t('reports.comparedWith', { range: rangeText(r.previousFrom, r.previousTo) }) : ''),
        none ? emptyState({ icon: 'report', title: t('reports.empty'), text: t(DIMENSIONS.some(d => state[d]) ? 'ui.list.noMatchText' : 'reports.emptyText') })
          : [numbers(r), chart(r), card({ className: 'report-rows', body: rows(r) }), r.truncated ? notice('info', t('reports.truncated', { count: r.rows.length })) : null, h('p', { class: 'muted small' }, t('reports.note', { zone: r.timeZone.replaceAll('_', ' ') }))]);
      if (focus) parts.querySelector('[data-focus="' + CSS.escape(focus) + '"]')?.focus({ preventScroll: true });
    }
    async function exportReport() {
      const d = by();
      const f = form({ fields: [
        { name: 'format', type: 'radio', label: 'reports.export.format', default: 'csv', options: [{ value: 'csv', text: 'CSV', help: 'reports.export.csvHelp' }, { value: 'json', text: 'JSON', help: 'reports.export.jsonHelp' }] },
        { name: 'detail', type: 'select', label: 'reports.export.detail', optional: true, hideOptional: true, emptyLabel: 'reports.export.detailNone', help: 'reports.export.detailHelp', options: filtersOf(d).filter(x => x !== d).map(x => ({ value: x, label: 'reports.by.' + x })) },
      ] });
      await dialog({
        title: t('reports.export'), icon: 'download', size: 'small', body: f,
        actions: [{ label: 'ui.common.cancel', value: null }, { label: 'reports.export', kind: 'primary', submit: true, onClick: async () => {
          const v = f.getValues();
          if (!v.ok) return false;
          await download('/reports/export', { query: { ...query(), ...v.values, language: ctx.lang() } });
          return true;
        } }],
      }).closed;
    }

    drawBar();
    load();
    store.load(ctx.signal).then(() => { const v = store.items().find(x => x.id === state.view); if (v && !Object.keys(viewQuery()).length) apply(v); else drawBar(); }).catch(e => { if (!isAbort(e)) console.warn(e); });
    ctx.onQuery((q) => { state = read(q); nav.select(by()); drawBar(); load(); });
    const refresh = debounce(() => load(true), 5000);
    ctx.onDispose(live.on('history', (x) => { if (x?.job || x?.event) refresh(); }));
    ctx.onDispose(() => { refresh.cancel(); run?.abort(); });
    el.append(pageHeader({ title: t('ui.nav.reports'), subtitle: t('reports.intro'), actions: [button({ label: 'reports.print', icon: 'print', onClick: () => window.print() }), can('history.export') ? button({ label: 'reports.export', icon: 'download', onClick: () => exportReport().catch(toast) }) : null] }), nav, bar, parts);
  },
};
