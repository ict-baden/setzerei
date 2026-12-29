// SPDX-License-Identifier: MIT
// Der Weg zum ersten Etikett: die Liste auf der Übersicht, die Beispielvorlage und was leere Seiten dazu anbieten.

import { t, h, replace, api, seg, can, prefs, button, icon, isAbort, link, live, debounce, toast, registerTile, getLanguage } from './kit.js';

/** Wo es Plakette gibt, das Programm, mit dem Vorlagen entstehen. */
const PLAKETTE = 'https://github.com/ict-baden/plakette';
/** Eigene Einstellung: Liste ausgeblendet oder abgearbeitet. */
const HIDDEN = 'firstSteps.done';

/** Woher Vorlagen kommen, als Text einer leeren Ansicht. */
export const templateSource = (key) => [t(key), ' ', link(PLAKETTE, t('library.empty.plakette'))];

/**
 * Legt die Beispielvorlage in einen Ordner und öffnet sie zum Drucken; geht das noch nicht (Freigabe, Rechte), ihre Seite.
 * @param {string|null} folder Kennung oder null für die Wurzel
 * @param {{navigate: (to: string) => void}} ctx
 */
export async function addExample(folder, ctx) {
  try {
    const { file } = await api.post('/library/files/example', { folder, language: getLanguage() });
    toast(t('library.example.added', { name: file.name }), 'success');
    ctx.navigate((can('print.submit') && !file.actions.print ? '#/druck/' : '#/vorlagen/datei/') + seg(file.id));
  } catch (e) { toast(e); }
}

/** Knopf für die Beispielvorlage. */
export const exampleAction = (folder, ctx, kind) => ({ label: 'library.example.add', icon: 'template', kind, onClick: () => addExample(folder, ctx) });

/** Erste Einträge einer Liste zählen; wer sie nicht sehen darf, bekommt null. */
async function count(path, ctx, query = {}) {
  try {
    const r = await api.get(path, { query: { limit: 1, ...query }, signal: ctx.signal, background: true });
    return r.total ?? r.items.length;
  } catch (e) {
    if (isAbort(e)) throw e;
    return null;
  }
}

/** Schritte, die dieses Konto selbst tun kann, mit ihrem Stand. */
async function steps(ctx) {
  const backup = async () => {
    const b = await api.get('/operations/backups', { signal: ctx.signal, background: true }).catch(e => { if (isAbort(e)) throw e; return null; });
    return b?.supported ? b.enabled || b.items.length > 0 : null;
  };
  const [rights, printers, templates, jobs, users, saved] = await Promise.all([
    api.get('/library/folders', { signal: ctx.signal, background: true }).then(r => r.rootRights, () => []), can('printers.manage') ? count('/printers', ctx) : null, count('/library/files', ctx, { deep: 'true', 'filter.kind': 'template' }),
    can('print.submit') ? count('/print/jobs', ctx) : null, can('users.manage') ? count('/users', ctx) : null, can('operations.backup') ? backup() : null]);
  const write = rights.includes('write');
  return [
    printers === null ? null : { id: 'printer', done: printers > 0, href: '#/drucker/hinzufuegen' },
    !write && !templates ? null : { id: 'template', done: templates > 0, href: '#/vorlagen', extra: write ? button({ ...exampleAction(null, ctx), size: 'small' }) : null },
    jobs === null ? null : { id: 'print', done: jobs > 0, href: '#/druck' },
    users === null ? null : { id: 'users', done: users > 1, href: '#/benutzer' },
    saved === null ? null : { id: 'backup', done: saved, href: '#/verwaltung/einstellungen/operations.backup' },
  ].filter(Boolean);
}

registerTile({
  id: 'overview.start', order: 1, size: 'wide', permission: ['printers.manage', 'users.manage', 'operations.backup'], visible: () => !prefs.get(HIDDEN),
  async render(el, ctx) {
    const finish = () => prefs.set(HIDDEN, true);
    const draw = async () => {
      const list = await steps(ctx);
      const open = list.filter(s => !s.done);
      el.hidden = !open.length;
      if (!open.length) { await finish(); return; }
      const next = open[0];
      replace(el, h('div', { class: 'tile-head' }, h('h2', { class: 'card-title' }, t('ui.start.title')), button({ label: 'ui.start.hide', kind: 'ghost', size: 'small', onClick: async () => { try { await finish(); el.remove(); } catch (e) { toast(e); } } })),
        h('ol', { class: 'start-steps' }, list.map(s => h('li', { class: [s.done && 'is-done', s === next && 'is-next'] },
          h('span', { class: 'start-mark', 'aria-hidden': 'true' }, s.done ? icon('check', { size: 14 }) : null),
          h('div', {}, s.done ? h('span', { class: 'start-name' }, t('ui.start.' + s.id), h('span', { class: 'sr-only' }, ' – ', t('ui.start.done'))) : h('a', { class: 'start-name', href: s.href }, t('ui.start.' + s.id)),
            s.done ? null : h('span', { class: 'muted small' }, t(s.id === 'template' ? 'ui.start.templateText' : 'ui.start.' + s.id + 'Text')), s.done ? null : s.extra)))));
    };
    await draw();
    const again = debounce(() => draw().catch(e => { if (!isAbort(e)) console.warn(e); }), 1000);
    for (const topic of ['printers', 'library', 'jobs', 'users']) ctx.onDispose(live.on(topic, again));
    ctx.onDispose(() => again.cancel());
  },
});
