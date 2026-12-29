// SPDX-License-Identifier: MIT
// Assistent für eine neue Automatik: Vorlage wählen, Quelle, Daten, Druck, Start. Jeder Schritt wird als Entwurf gespeichert; wer unterbricht,
// macht auf der Seite der Automatik weiter.

import { t, h, replace, api, seg, form, icon, notice, pageHeader, breadcrumb, wizard, toast, kv } from '../kit.js';
import { PRESETS, draftOf, problemsOf } from '../automation-model.js';
import { LIST, NEW, automationHref, showKey, sourceName } from './automation-common.js';
import { draftState, formatSection, replySection, rulesSection, saveDraft, sourceSection } from './automation-editor.js';
import { failedRecords, previewCard, printSection, summaryText } from './automation-print.js';
import { loadTargets } from './printing-common.js';

export default {
  id: 'automation.new', parent: 'automation.list', route: NEW, permission: 'automation.manage',
  async render(el, ctx) {
    ctx.title(t('automation.create'));
    const [options, targets, { items }] = await Promise.all([api.get('/automations/options', { signal: ctx.signal }), loadTargets(ctx.signal).catch(() => []), api.get('/automations', { query: { limit: 200, sort: '-updatedAt' }, signal: ctx.signal })]);
    const taken = new Set(items.map(a => a.name.toLowerCase()));
    /** Vorschlag für den Namen, den es noch nicht gibt. */
    const freeName = (name) => { for (let i = 1; ; i++) { const x = i === 1 ? name : `${name} ${i}`; if (!taken.has(x.toLowerCase())) return x; } };
    let suggested = '';
    let preset = null;
    let state = null;
    let general = { name: '', description: null };
    let dirty = false;
    let sections = {};
    let done = false;
    ctx.guard(() => dirty && !done);

    /** Was vor dieser Vorlage noch fehlt, schon bei der Auswahl statt erst im nächsten Schritt. */
    const hintOf = (p) => {
      const what = p.source === 'folder' && !options.folders.length ? 'folder' : p.source === 'mail' && !options.mailServers?.length ? 'mailServer' : null;
      return what ? h('span', { class: 'way-hint small' }, t(`automation.access.${what}.` + (ctx.can('operations.settings') ? 'hintAdmin' : 'hint'))) : null;
    };
    const choose = () => h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('automation.wizard.chooseText')), h('div', { class: 'way-cards' }, PRESETS.map(p => {
      const card = h('button', { type: 'button', class: ['way-card', preset === p && 'is-on'], 'aria-pressed': String(preset === p), dataset: { preset: p.id } }, icon(p.icon, { size: 22 }), h('span', {}, h('strong', {}, t('automation.preset.' + p.id)), h('span', { class: 'muted small' }, t(`automation.preset.${p.id}.text`)), hintOf(p)));
      card.addEventListener('click', () => { select(p); wiz.requestSubmit(); });
      return card;
    })));
    function select(p) {
      if (preset === p && state) return;
      // Eine schon gespeicherte Automatik bleibt dieselbe, nur Quelle und Aufbau beginnen von vorn.
      const saved = state?.automation || null;
      preset = p;
      state = draftState({ ctx, options, definition: draftOf(p, options), automation: saved ? { ...saved, sampleName: null } : null, onChange: () => { dirty = true; } });
      state.targets = targets;
      sections = {};
      if (!general.name || general.name === suggested) general = { ...general, name: suggested = freeName(t('automation.preset.' + p.id)) };
      dirty = true;
    }
    const intro = (id, content) => h('div', { class: 'stack' }, h('p', { class: 'muted' }, t(`automation.section.${id}.help`)), content);
    const once = (id, make) => { const x = sections[id] ||= make(); x.draw?.(); return x; };

    /** Speichert und bleibt stehen, solange in diesen Abschnitten etwas fehlt. */
    async function save(...ids) {
      if (!state.valid()) return false;
      try { await saveDraft(state, general); } catch (e) {
        if (!e.fields) throw e;
        const rest = state.setErrors(e.fields, true);
        const names = Object.entries(rest).filter(([k]) => ['name', 'description'].includes(k));
        for (const [k, list] of names) sections.general?.setError(k, [list].flat().map(x => t(x.key, x.args)).join(' '));
        if (Object.keys(rest).length > names.length) throw e;
        return false;
      }
      const open = Object.fromEntries(Object.entries(problemsOf(state.automation.problems, ids)).filter(([k]) => k !== 'source.http'));
      const rest = state.setErrors(open, true);
      if (Object.keys(rest).length) throw Object.values(rest).flat().map(x => t(x.key, x.args)).join(' ');
      return !Object.keys(open).length;
    }

    let mode = 'trial';
    const finish = () => {
      const d = state.definition;
      const choice = form({ values: { mode }, fields: [{ name: 'mode', type: 'radio', cards: true, label: 'automation.wizard.mode', options: ['trial', 'start', 'draft'].map(value => ({ value, label: 'automation.wizard.mode.' + value, help: `automation.wizard.mode.${value}.help`, icon: { trial: 'eye', start: 'play', draft: 'edit' }[value] })) }], onChange: (_, v) => { mode = v.mode; } });
      return h('div', { class: 'stack' }, h('div', { class: 'part' }, kv([[t('automation.field.name'), general.name], [t('automation.source'), sourceName(d.source.kind)], [t('automation.preview.title'), summaryText(state)]], { skipEmpty: true })),
        failedRecords(state) ? notice('warning', t('automation.wizard.sampleFails', { count: failedRecords(state) })) : null, d.source.kind === 'http' ? notice('info', t('automation.wizard.keyNext')) : null, choice,
        h('details', { class: 'more-fields' }, h('summary', {}, t('automation.wizard.more')), h('h3', { class: 'section-label' }, t('automation.section.reply')), once('reply', () => replySection(state)), h('h3', { class: 'section-label' }, t('automation.section.rules')), once('rules', () => rulesSection(state))));
    };

    const wiz = wizard({
      finishLabel: 'automation.wizard.finish',
      steps: [
        { id: 'start', label: 'automation.wizard.start', render: choose, next: () => { if (!preset) throw t('automation.wizard.chooseFirst'); } },
        { id: 'source', label: 'automation.section.source', next: () => save('source'), render: () => {
          sections.general = form({ columns: 2, values: general, fields: [{ name: 'name', type: 'text', label: 'automation.field.name', help: 'automation.field.nameHelp', maxLength: 100 }, { name: 'description', type: 'text', label: 'automation.field.description', maxLength: 1000, optional: true }], onChange: (_, v) => { general = { name: v.name, description: v.description || null }; dirty = true; } });
          return intro('source', [sections.general, once('source', () => sourceSection(state, { choose: false }))]);
        } },
        { id: 'format', label: 'automation.section.format', next: () => save('source', 'format'), render: () => { if (state.hasSample() && !state.preview) state.load(); return intro('format', once('format', () => formatSection(state))); } },
        { id: 'print', label: 'automation.section.print', next: () => save('source', 'format', 'print'), render: () => intro('print', h('div', { class: 'with-aside aside-wide' }, once('print', () => printSection(state, { targets })), h('div', { class: 'aside-sticky' }, once('preview', () => previewCard(state))))) },
        { id: 'finish', label: 'automation.wizard.last', render: finish },
      ],
      onFinish: async () => {
        if (!await save('source', 'format', 'print', 'reply', 'rules')) return;
        let automation = state.automation;
        if (automation.source === 'http' && !automation.keyStart) {
          const made = await api.post('/automations/' + seg(automation.id) + '/key');
          automation = state.automation = made.automation;
          await showKey(automation, made.key);
        }
        if (mode !== 'draft') automation = await api.post('/automations/' + seg(automation.id) + '/activate', { version: automation.version, trial: mode === 'trial' });
        done = true;
        toast(t('automation.done.' + (mode === 'draft' ? 'saved' : mode), { name: automation.name }), 'success');
        ctx.navigate(automationHref(automation.id));
      },
    });
    // Eine Fortsetzung nach dem Wechsel der Sprache beginnt von vorn; der gespeicherte Entwurf steht in der Liste.
    replace(el, breadcrumb([{ text: t('automation.nav.list'), href: ctx.listHref(LIST) }, { text: t('automation.create') }]), pageHeader({ title: t('automation.create'), icon: 'automation', subtitle: t('automation.wizard.intro') }), wiz);
  },
};
