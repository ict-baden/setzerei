// SPDX-License-Identifier: MIT
// Drucken: Vorlage wählen, Felder ausfüllen, Drucker und Menge, Vorschau während der Eingabe, Ergebnis des Auftrags.

import { t, h, replace, ago, api, seg, fmt, live, can, prefs, button, breadcrumb, card, chip, dataList, debounce, download, errorNotice, errorText, form, has, icon, isAbort, keepFocus, notice, pageHeader, preview, registerCommand, registerFileAction, registerSearch, setBusy, statusDot, toast, uniqueId } from '../kit.js';
import { thumb } from '../library.js';
import { exampleAction, templateSource } from '../first-steps.js';
import { checkField, counterStarts, formatDay, isCounter, isKnownSet, isPlainDay, preselect, readDay, withLabels } from '../printing-input.js';
import { jobHref, jobNotice, jobState, loadTargets, newKey, previewProblem, printHref, printerState, queueHref, redirectedText, requestKey, targetOptions } from './printing-common.js';
import { mediaText } from './printers-common.js';

registerCommand({ id: 'printing.print', order: 10, label: 'printing.command.print', icon: 'print', permission: 'print.submit', href: '#/druck' });
registerFileAction({
  id: 'printing.print', order: 10, label: 'printing.action.print', icon: 'print', primary: true, permission: 'print.submit',
  // Mit den Einzelheiten der Datei sagt der Server, ob und warum sie sich nicht drucken lässt; Listen kennen nur die veröffentlichte Fassung
  visible: (f) => f.kind === 'template' && !f.retired && (f.actions ? !f.actions.print : !!f.publishedRevision), href: (f) => printHref(f.id),
});
registerSearch({
  id: 'printing.templates', order: 10, label: 'printing.command.print', icon: 'print', permission: 'print.submit',
  search: async (q, signal) => (await api.get('/print/templates', { query: { q, limit: 5 }, signal, background: true })).items.map(x => ({ title: x.name, sub: x.folder, href: printHref(x.id) })),
});

// ---------- Vorlage wählen ----------

/** Vorschaubild einer Vorlage aus /print/templates; wer nur drucken darf, sieht das Symbol. */
const picture = (x, size) => (x.preview ? thumb({ id: x.id, kind: 'template', name: x.name }, size, { revision: x.revision }) : h('span', { class: 'thumb', 'aria-hidden': 'true' }, icon('template', { size: 22 })));

/** Die zuletzt gedruckten Vorlagen als Karten; ohne welche nichts. */
async function drawRecent(el, ctx) {
  try {
    const { items } = await api.get('/print/templates/recent', { signal: ctx.signal, background: true });
    keepFocus(el, () => replace(el, items.length ? [h('h2', { class: 'section-label' }, t('printing.recent')), h('div', { class: 'print-recent' }, items.map(x => h('a', { href: printHref(x.id) }, picture(x, 160),
      h('span', { class: 'file-cell-text' }, h('span', { class: 'file-name' }, x.name), h('span', { class: 'muted small' }, ago(x.printedAt))))))] : null));
  } catch (e) { if (!isAbort(e)) console.warn(e); }
}

const choose = {
  id: 'printing.print', route: '/druck', nav: { section: 'print', label: 'printing.nav.print', icon: 'print', order: 10, permission: 'print.submit' },
  async render(el, ctx) {
    const recent = h('section', { class: 'stack print-recents', hidden: !!ctx.query.q });
    // wer Vorlagen ablegen darf, kommt von hier aus dorthin; die anderen erfahren, worauf sie warten
    const rights = await api.get('/library/folders', { signal: ctx.signal, background: true }).then(r => r.rootRights, e => { if (isAbort(e)) throw e; return []; });
    const empty = rights.includes('write') ? { icon: 'template', title: t('printing.noTemplates'), text: templateSource('printing.noTemplatesWrite'), actions: [{ label: 'printing.toLibrary', icon: 'upload', kind: 'primary', onClick: () => ctx.navigate('#/vorlagen') }, exampleAction(null, ctx)] }
      : { icon: 'template', title: t('printing.noTemplates'), text: t('printing.noTemplatesText'), actions: rights.includes('read') ? [{ label: 'printing.toLibrary', icon: 'template', onClick: () => ctx.navigate('#/vorlagen') }] : [] };
    const list = dataList({
      id: 'printing.templates', ctx, live: 'library', search: 'printing.searchTemplates', openFirst: true, label: t('printing.nav.print'), href: (x) => printHref(x.id),
      load: (query, signal) => { recent.hidden = !!query.q; return api.get('/print/templates', { query, signal }); },
      columns: [
        { key: 'name', label: 'printing.field.template', primary: true, sort: true, minWidth: 180, render: (x) => h('span', { class: 'file-cell' }, picture(x, 160), h('span', { class: 'file-name' }, x.name)) },
        { key: 'path', label: 'printing.field.folder', sort: true, minWidth: 160, hideBelow: 520, value: (x) => x.folder, under: (x) => x.folder },
      ],
      empty,
    });
    ctx.onQuery(list.applyQuery);
    await drawRecent(recent, ctx);
    el.append(pageHeader({ title: t('printing.printTitle'), subtitle: t('printing.printIntro') }), recent, list);
  },
};

// ---------- Eingabefelder ----------

/** Regeln eines Felds als kurzer Hinweis. */
function hintOf(f, plainDay) {
  const parts = [f.description];
  if (f.type === 'text') {
    if (isKnownSet(f.allowed)) parts.push(t('printing.allowed.' + f.allowed));
    if (f.fixedLength && f.maxLength) parts.push(t('printing.errExact', { count: f.maxLength }));
    else if (f.minLength) parts.push(t('printing.errAtLeast', { count: f.minLength }));
  }
  if ((f.type === 'date' && !plainDay) || f.type === 'time') parts.push(t('printing.inputFormat', { format: f.format || '' }));
  if (f.minimum && f.maximum) parts.push(t('printing.range', { min: f.minimum, max: f.maximum }));
  else if (f.minimum) parts.push(t('printing.rangeFrom', { min: f.minimum }));
  else if (f.maximum) parts.push(t('printing.rangeTo', { max: f.maximum }));
  if (isCounter(f) && !f.description) parts.push(t('printing.counterHint'));
  return parts.filter(Boolean).join(' · ');
}

/**
 * Feld der Vorlage als Feld für form(). Namen sind laufende Nummern: Variablen dürfen beliebig heißen, auch „数量“.
 * read(v): Wert, wie ihn der Server erwartet.
 */
export function inputOf(f, i) {
  const plainDay = f.type === 'date' && isPlainDay(f.format);
  const common = { name: 'v' + i, field: 'values.' + f.name, text: f.label, helpText: hintOf(f, plainDay), optional: !f.required, hideOptional: isCounter(f) };
  const plain = (v) => (v == null ? '' : String(v));
  if (f.choices.length && f.choicesOnly) return { spec: { ...common, type: 'select', options: f.choices, default: f.default || undefined }, read: plain };
  if (plainDay) {
    const today = formatDay(new Date().toLocaleDateString('sv-SE'), 'yyyy-MM-dd');
    const start = f.default.trim() === '.' ? today : readDay(f.default, f.format) || undefined;
    return { spec: { ...common, type: 'date', default: start }, read: (v) => (v ? formatDay(v, f.format) : '') };
  }
  const unit = f.type !== 'text' && f.suffix ? f.suffix.trim() : undefined;
  return {
    spec: {
      ...common, type: f.multiline ? 'textarea' : 'text', wide: f.multiline, unit: unit || undefined, default: f.default || undefined, example: f.sample || undefined, maxLength: f.type === 'text' ? f.maxLength : undefined,
      validate: (v) => (v ? checkField(f, v) : null),
    },
    read: plain, inputmode: { integer: 'numeric', counter: 'numeric', number: 'decimal', currency: 'decimal' }[f.type] || (f.allowed === 'digits' ? 'numeric' : undefined), suggestions: f.choices,
  };
}

/** Eingabemaske einer Vorlage: getValues(), values() für die Vorschau, setErrors(). */
function fieldsForm(info, onChange) {
  const inputs = info.fields.map(inputOf);
  const f = form({ columns: 2, fields: inputs.map(x => x.spec), onChange });
  inputs.forEach((x, i) => {
    const control = f.input('v' + i);
    if (x.inputmode) control.setAttribute('inputmode', x.inputmode);
    if (!x.suggestions?.length) return;
    const list = h('datalist', { id: uniqueId('choices') }, x.suggestions.map(value => h('option', { value })));
    control.setAttribute('list', list.id);
    control.after(list);
  });
  const starts = counterStarts(info.fields);
  const show = (values) => f.setValues(Object.fromEntries(info.fields.map((x, i) => [x.name, 'v' + i]).filter(([n]) => n in values).map(([n, v]) => [v, values[n]])));
  const read = (raw) => Object.fromEntries(info.fields.map((x, i) => [x.name, inputs[i].read(raw['v' + i])]));
  return {
    el: f, form: f,
    /** Alle Werte, wie sie gerade dastehen. */
    current: () => read(f.raw()),
    /** Werte für den Druck; unveränderte Zähler bestimmt der Server. */
    wanted: () => starts.wanted(read(f.raw())),
    /** Gedruckt: Eine eingegebene Nummer war für diesen einen Druck. */
    printed: (sent) => show(starts.printed(sent, read(f.raw()))),
    /** Name in form() zu einem Feld aus einer Fehlerantwort. */
    fieldOf: (key) => { const i = info.fields.findIndex(x => 'values.' + x.name === key || 'counterStarts.' + x.name === key); return i < 0 ? null : 'v' + i; },
    /** Übernimmt neue Startwerte von Zählern, die nach dem Drucken weiterlaufen; Eingaben bleiben stehen. */
    counters: (fresh) => show(starts.refresh(fresh.fields, read(f.raw()))),
  };
}

// ---------- Drucken ----------

/** Zuletzt benutzter Drucker je Vorlage; gemerkt werden die der letzten 40 Vorlagen. */
const lastPrinters = {
  all: () => { const v = prefs.get('printer.byTemplate'); return Array.isArray(v) ? v : []; },
  get(template) { return this.all().find(x => x[0] === template)?.[1] || null; },
  set(template, printer) {
    const [first] = this.all();
    if (first?.[0] === template && first[1] === printer) return;
    prefs.set('printer.byTemplate', [[template, printer], ...this.all().filter(x => x[0] !== template)].slice(0, 40)).catch(console.warn);
  },
};

/** Auftrag nach dem Abschicken: Zustand läuft mit, bis er feststeht. */
function resultCard(ctx, job) {
  const box = h('div', { class: 'print-result', role: 'status' });
  let detail = null;
  const draw = () => keepFocus(box, () => {
    const now = detail?.item.job || job;
    replace(box, h('div', { class: 'row' }, jobState(now), h('span', {}, t('printing.resultText', { count: now.labels, printer: now.printer.name })), h('span', { class: 'grow' }), h('a', { href: jobHref(now.id) }, t('printing.showJob'))),
      detail && jobNotice(detail.item, { done: load, open: (id) => ctx.navigate(jobHref(id)) }));
  });
  async function load() {
    try { detail = await api.get('/print/jobs/' + seg(job.id), { signal: ctx.signal, background: true }); draw(); } catch (e) { if (!isAbort(e)) console.warn(e); }
  }
  const soon = debounce(load, 80);
  const off = [live.on('jobs', (d) => { if (!d?.id || d.id === job.id) soon(); }), live.onResync(soon), () => soon.cancel()];
  const dispose = () => { for (const fn of off.splice(0)) fn(); };
  ctx.onDispose(dispose);
  draw();
  load();
  return { el: box, dispose };
}

const print = {
  id: 'printing.printTemplate', parent: 'printing.print', route: '/druck/:id', permission: 'print.submit',
  async render(el, ctx) {
    let info;
    let targets;
    try {
      info = await api.get('/print/form', { query: { template: ctx.params.id }, signal: ctx.signal });
      targets = await loadTargets(ctx.signal, info.paper);
    } catch (e) {
      if (e.status === 404) { ctx.missing(); return; }
      if (e.status !== 409) throw e;
      // Zurzeit nicht druckbar, etwa weil die Freigabe fehlt: der Grund und der Weg zur Datei
      const name = e.args?.name ? String(e.args.name).replace(/\.plakette$/i, '') : t('printing.nav.print');
      ctx.title(name);
      replace(el, breadcrumb([{ href: ctx.listHref('/druck'), text: t('printing.nav.print') }, { text: name }]), pageHeader({ title: name, icon: 'print', actions: [{ label: 'printing.otherTemplate', icon: 'template', onClick: () => ctx.navigate(ctx.listHref('/druck')) }] }),
        notice('warning', errorText(e), { label: 'printing.toTemplate', icon: 'template', onClick: () => ctx.navigate('#/vorlagen/datei/' + seg(ctx.params.id)) }));
      return;
    }
    ctx.title(info.template.name);

    const touched = new Set();
    let unprinted = false;
    const fields = fieldsForm(info, (name) => { touched.add(name); unprinted = true; changed(); });
    ctx.guard(() => unprinted);

    const offered = targets;
    const printer = preselect(targets, { wanted: ctx.query.drucker, stored: info.printerId, last: lastPrinters.get(info.template.id) });
    const state = h('div', { class: 'print-target', 'aria-live': 'polite' });
    const media = h('div', { class: 'print-media', 'aria-live': 'polite' });
    const setup = form({
      columns: 2, onChange: (name) => { if (name === 'printer') drawTarget(); changed(); },
      fields: [
        { name: 'printer', type: 'select', label: 'printing.field.printer', options: targetOptions(targets), default: printer, wide: true },
        { name: 'quantity', type: 'int', label: 'printing.field.quantity', default: '1', min: 1, max: 1_000_000 },
        { name: 'copies', type: 'int', label: 'printing.field.copies', help: 'printing.copiesHelp', default: '1', min: 1, max: 100_000 },
      ],
    });
    setup.input('printer').closest('.field').append(state, media);
    const more = form({
      columns: 2, onChange: changed,
      fields: [
        { name: 'jobName', type: 'text', label: 'printing.field.jobName', maxLength: 200, optional: true, hideOptional: true, help: 'printing.jobNameHelp', wide: true },
        { name: 'holdUntil', type: 'datetime', label: 'printing.field.holdUntil', optional: true, hideOptional: true, help: 'printing.holdUntilHelp' },
        can('print.priority') && { name: 'priority', type: 'select', label: 'printing.field.priority', default: 0, options: [{ value: 5, label: 'printing.priority.high' }, { value: 0, label: 'printing.priority.normal' }] },
      ],
    });

    function drawTarget() {
      const p = targets.find(x => x.id === setup.raw().printer);
      replace(state, p ? [printerState(p), p.waiting ? h('a', { href: p.connection === 'group' ? '#/warteschlangen' : queueHref(p.id) }, t('printing.waitingBefore', { count: p.waiting })) : null,
        p.members.length ? h('span', { class: 'muted' }, p.members.join(', ')) : null, p.redirected ? h('span', { class: 'muted' }, redirectedText(p)) : null,
        p.fits !== false && p.loadedMedia ? h('span', { class: 'muted' }, t('printing.media.loaded', { media: mediaText(p.loadedMedia) })) : null] : null);
      drawMedia(p);
    }
    /** Warnt, wenn anderes Material eingelegt ist, und bietet einen Drucker an, auf den das Etikett passt. */
    let warned = '';
    function drawMedia(p) {
      const fitting = p?.fits === false ? targets.filter(x => x.fits && !x.held && ['ready', 'warning', 'unknown', undefined].includes(x.status?.health)) : [];
      const better = fitting.find(x => x.id === preselect(fitting, {}));
      const now = p?.fits === false ? JSON.stringify([p.id, p.loadedMedia, better?.id]) : '';
      if (now === warned) return; // sonst sagt der Screenreader dasselbe bei jeder Meldung eines Druckers
      warned = now;
      const size = info.paper.heightMm == null ? t('printing.media.width', { width: fmt.number(info.paper.widthMm) }) : t('printing.size', { width: fmt.number(info.paper.widthMm), height: fmt.number(info.paper.heightMm) });
      replace(media, now ? notice('warning', [h('strong', {}, t('printing.media.misfit')), h('p', {}, t('printing.media.misfitText', { size, media: mediaText(p.loadedMedia), printer: p.loadedIn || p.name }))],
        better ? { text: t('printing.media.use', { printer: better.name }), icon: 'printer', onClick: () => { setup.setValues({ printer: better.id }); setup.input('printer').focus(); drawTarget(); changed(); } } : null) : null);
    }
    const reloadTargets = debounce(async () => {
      try {
        targets = await loadTargets(ctx.signal, info.paper);
        const texts = new Map(targetOptions(targets).map(x => [x.value, x.text]));
        // Die Auswahl bleibt, wie sie beim Öffnen war; nur der Zustand hinter den Namen ändert sich
        for (const option of /** @type {HTMLSelectElement} */ (setup.input('printer')).options) {
          const id = option.value && offered[Number(option.value)].id;
          if (texts.has(id)) option.textContent = texts.get(id);
        }
        drawTarget();
      } catch (e) { if (!isAbort(e)) console.warn(e); }
    }, 400);

    // ----- Vorschau und Prüfung während der Eingabe -----
    const view = preview({ alt: t('printing.previewOf', { name: info.template.name }), height: 'min(46vh, 420px, 90vw)' });
    ctx.onDispose(view.dispose);
    const summary = h('div', { class: 'print-summary', 'aria-live': 'polite' });
    const pager = labelPager(changed);
    let running = null;
    let shown = null;
    const body = () => ({ template: info.template.id, values: fields.wanted(), ...setup.getValues({ quiet: true }).values, ...more.getValues({ quiet: true }).values });

    async function refresh() {
      running?.abort();
      running = new AbortController();
      const signal = AbortSignal.any([running.signal, ctx.signal]);
      const { printer: printerId, quantity = 1, copies = 1 } = setup.getValues({ quiet: true }).values;
      const values = fields.current();
      pager.setMax(quantity);
      const picture = JSON.stringify([values, printerId, quantity, pager.index()]);
      const image = picture === shown ? null : api.blob('/print/preview', { body: { template: info.template.id, values, printerId, quantity, index: pager.index(), maxSize: 1400 }, signal, background: true })
        .then(b => { shown = picture; view.setSource(b); }, (e) => { if (isAbort(e)) return; shown = null; view.setMessage(previewProblem(labeled(e))); });
      const missing = Object.values(fields.form.getValues({ quiet: true }).errors).some(x => x.key === 'ui.form.errRequired');
      const check = missing || !printerId ? Promise.resolve(replace(summary, printerId ? h('p', { class: 'muted' }, t('printing.fillIn')) : null))
        : api.post('/print/check', { ...body(), quantity, copies }, { signal, background: true }).then(drawCheck, (e) => { if (!isAbort(e)) drawProblems(labeled(e)); });
      await Promise.all([image, check]);
    }
    const later = debounce(refresh, 300);
    function changed() { later(); }

    function drawCheck(r) {
      replace(summary, h('p', {}, statusDot('good', t('printing.willPrint', { count: r.labels }))), r.warnings.length ? notice('warning', h('ul', { class: 'plain-list' }, r.warnings.map(x => h('li', {}, x)))) : null);
    }
    /** Meldungen nennen die Beschriftung des Felds, nicht die Variable dahinter. */
    function labeled(e) { e.fields = withLabels(e.fields, info.fields); return e; }
    /** Fehler an Feldern, die schon angefasst wurden, stehen dort; der Rest neben dem Knopf. */
    function drawProblems(e) {
      const rest = [];
      for (const [key, list] of Object.entries(e.fields || {})) {
        const text = list.map(x => t(x.key, x.args)).join(' ');
        const name = fields.fieldOf(key);
        if (name && touched.has(name)) fields.form.setError(name, text);
        else if (setup.input(key)) setup.setError(key, text);
        else rest.push(text);
      }
      replace(summary, rest.length || !e.fields ? notice('warning', e.fields ? h('ul', { class: 'plain-list' }, [...new Set(rest)].map(x => h('li', {}, x))) : errorText(e)) : null);
    }

    // ----- Absenden -----
    let key = newKey();
    let result = null;
    const outcome = h('div', { class: 'stack' });
    const go = button({ label: 'printing.action.print', icon: 'print', kind: 'primary', size: 'large', type: 'submit', disabled: !targets.length });
    /** Weiter mit dem nächsten Etikett: erstes Feld, sein Inhalt markiert, damit Tippen ihn ersetzt. Am Bildschirm ohne Maus bliebe nur die Tastatur im Weg. */
    function toFirstField() {
      if (!matchMedia('(pointer: fine)').matches) return;
      const field = /** @type {HTMLInputElement} */ (inputs.querySelector('input:not([type=hidden]):not([disabled]), select, textarea'));
      field?.focus({ preventScroll: true });
      field?.select?.();
    }
    async function submit() {
      const parts = [fields.form, setup, more].map(f => f.getValues({ focus: false }));
      const bad = parts.findIndex(p => !p.ok);
      if (bad >= 0) { if (bad === 2) options.open = true; [fields.form, setup, more][bad].getValues(); return; }
      setBusy(go, true);
      try {
        const wish = body();
        const job = await api.post('/print/jobs', wish, { idempotencyKey: requestKey(key, wish) });
        key = newKey();
        unprinted = false;
        fields.printed(wish.values);
        result?.dispose();
        result = resultCard(ctx, job);
        replace(outcome, result.el);
        outcome.scrollIntoView({ block: 'nearest' });
        lastPrinters.set(info.template.id, wish.printer);
        toFirstField();
        if (info.globals.length || info.fields.some(isCounter)) {
          const fresh = await api.get('/print/form', { query: { template: info.template.id }, signal: ctx.signal, background: true });
          fields.counters(fresh);
          drawGlobals(fresh.globals);
          shown = null; // die nächsten Nummern zeigen
        }
      } catch (e) {
        if (!isAbort(e)) refused(labeled(e));
      } finally { setBusy(go, false); later(); }
    }
    /** Fehler des Servers: an die Felder, was dort keinen Platz hat, zu den Knöpfen. */
    function refused(e) {
      const rest = e.fields ? [...new Set([...fields.form.setErrors({ fields: Object.fromEntries(Object.entries(e.fields).filter(([k]) => fields.fieldOf(k))) }),
        ...Object.entries(e.fields).filter(([k]) => !fields.fieldOf(k)).flatMap(([k, v]) => (setup.input(k) ? (setup.setError(k, v.map(x => t(x.key, x.args)).join(' ')), []) : v.map(x => t(x.key, x.args))))])] : null;
      if (!rest) replace(outcome, errorNotice(e));
      else if (rest.length) replace(outcome, notice('error', rest.join(' ')));
      else replace(outcome);
    }
    const pdf = button({
      label: 'printing.action.pdf', icon: 'download', kind: 'ghost', size: 'large', title: 'printing.pdfHelp',
      onClick: async () => {
        if (!fields.form.getValues().ok) return;
        try {
          const name = await download('/print/pdf', { method: 'POST', body: body(), signal: ctx.signal });
          unprinted = false;
          toast(t('printing.pdfSaved', { name }), 'success');
        } catch (e) { if (!isAbort(e)) refused(labeled(e)); }
      },
    });

    const options = /** @type {HTMLDetailsElement} */ (h('details', { class: 'help' }, h('summary', {}, t('printing.moreOptions')), more));
    const inputs = h('form', { class: 'print-form', novalidate: true, onsubmit: (e) => { e.preventDefault(); submit(); } },
      card({ title: t('printing.valuesTitle'), body: info.fields.length ? fields.el : h('p', { class: 'muted' }, t('printing.noFields')) }),
      card({ title: t('printing.setupTitle'), body: h('div', { class: 'stack' }, targets.length ? setup : notice('warning', t('printing.noPrinters')), options) }),
      h('div', { class: 'print-go' }, outcome, summary, h('div', { class: 'row' }, go, pdf)));
    const facts = [t('printing.size', { width: fmt.number(info.widthMm), height: fmt.number(info.heightMm) }), t('printing.revision', { revision: info.revision })];
    const globals = h('p', { class: 'muted small' });
    function drawGlobals(list) { globals.hidden = !list.length; globals.textContent = t('printing.globals', { list: list.map(g => g.name + ' = ' + g.value).join(', ') }); }
    drawGlobals(info.globals);
    const side = h('div', { class: 'aside-sticky' }, card({ title: t('printing.preview'), actions: [pager.el], body: h('div', { class: 'stack' }, view,
      globals) }));
    el.append(breadcrumb([{ href: ctx.listHref('/druck'), text: t('printing.nav.print') }, { text: info.template.name }]),
      pageHeader({ title: info.template.name, icon: 'print', subtitle: h('span', { class: 'row' }, h('span', {}, facts.join(' · ')), info.published ? null : chip(t('printing.notPublished'), { tone: 'warning' })), actions: [{ label: 'printing.otherTemplate', icon: 'template', onClick: () => ctx.navigate(ctx.listHref('/druck')) }] }),
      ...info.issues.filter(x => x.severity !== 'info').map(x => notice('warning', has(x.key) ? t(x.key, x.args) : x.key)),
      h('div', { class: 'with-aside aside-half' }, inputs, side));
    drawTarget();
    refresh();
    for (const off of [live.on('printers', reloadTargets), live.on('jobs', reloadTargets), live.onResync(reloadTargets)]) ctx.onDispose(off);
    ctx.onDispose(() => { running?.abort(); later.cancel(); reloadTargets.cancel(); });
    if (matchMedia('(pointer: fine)').matches) (info.fields.length ? fields.form : setup).focusFirst();
  },
};

/** Blättern durch die Etiketten der Vorschau. */
export function labelPager(onChange) {
  let index = 0;
  let max = 1;
  const text = h('span', { class: 'muted small', role: 'status' });
  const go = (d) => { index = Math.min(Math.max(0, index + d), max - 1); draw(); onChange(); };
  const back = button({ icon: 'chevronLeft', title: 'printing.labelBack', kind: 'ghost', size: 'small', onClick: () => go(-1) });
  const next = button({ icon: 'chevronRight', title: 'printing.labelNext', kind: 'ghost', size: 'small', onClick: () => go(1) });
  const el = h('div', { class: 'row print-pager' }, back, text, next);
  function draw() {
    el.hidden = max < 2;
    text.textContent = t('printing.labelOf', { index: index + 1, count: max });
    back.disabled = index === 0;
    next.disabled = index >= max - 1;
  }
  draw();
  return { el, index: () => index, setMax: (n) => { max = Math.max(1, n || 1); index = Math.min(index, max - 1); draw(); } };
}

export default [choose, print];
