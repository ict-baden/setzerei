// SPDX-License-Identifier: MIT
// Herkunft einer Datei: von welchem Server sie kommt und wer sie dort freigegeben hat.

import { t, h, add, replace, api, seg, ago, can, chip, fmt, notice, registerFilePanel, shownName } from '../kit.js';
import { sourceHref } from './exchange-common.js';

const read = (file, ctx) => api.get('/library/files/' + seg(file.id) + '/origin', { signal: ctx.signal, background: true });
const nameOf = (x) => (x ? shownName(x) : null);

registerFilePanel({
  id: 'exchange.bar', bar: true, order: 5, visible: (f) => !!f.protectedBy,
  render(el, ctx, file) {
    replace(el, notice('info', t('exchange.origin.protected', { name: file.protectedBy })));
  },
});

registerFilePanel({
  id: 'exchange.origin', label: 'exchange.origin.title', icon: 'swap', order: 30, visible: (f) => !!f.protectedBy || f.foreign,
  async render(el, ctx, file) {
    const o = await read(file, ctx);
    add(el,
      o.source ? h('p', { class: 'row' }, t('exchange.origin.from'), can('operations.sync') ? h('a', { href: sourceHref(o.source.id) }, o.source.name) : h('strong', {}, o.source.name), o.goneAt ? chip(t('exchange.action.gone'), { tone: 'warning', title: fmt.dateTime(o.goneAt) }) : null) : null,
      o.withdrawnAt ? notice('warning', t('exchange.origin.withdrawn', { at: fmt.dateTime(o.withdrawnAt) })) : null,
      o.revisions.some(r => !r.verified && (r.author || r.publisher)) ? h('p', { class: 'muted small' }, t('exchange.origin.unverifiedText')) : null,
      !o.revisions.length ? h('p', { class: 'muted' }, t('exchange.origin.none')) : h('ol', { class: 'revisions' }, o.revisions.map(r => h('li', {},
        h('div', { class: 'revision-head' }, h('strong', { class: 'revision-number' }, r.revision), chip(t(r.kind === 'import' ? 'exchange.origin.imported' : 'exchange.origin.synced', { server: r.sourceName, number: r.number ?? '–' })), !r.verified && (r.author || r.publisher) ? chip(t('exchange.origin.unverified'), { tone: 'warning', icon: 'alert', title: t('exchange.origin.unverifiedText') }) : null),
        r.author ? h('p', { class: 'muted small' }, t('exchange.origin.author', { name: r.author, at: r.authoredAt ? fmt.dateTimeShort(r.authoredAt) : '–' })) : null,
        r.publisher ? h('p', { class: 'muted small' }, t('exchange.origin.publisher', { name: r.publisher, at: r.publishedAt ? fmt.dateTimeShort(r.publishedAt) : '–' })) : null,
        r.approvals?.length ? h('ol', { class: 'steps' }, r.approvals.map(a => h('li', { class: a.status ? 'tone-' + a.status : undefined }, h('span', { class: 'row steps-state' }, nameOf(a.step) ?? t('approval.event.changed'), a.signed ? chip(t('exchange.origin.signed'), { icon: 'check' }) : null), h('span', { class: 'muted small' }, [a.by, fmt.dateTimeShort(a.at), nameOf(a.workflow), a.server].filter(Boolean).join(' · ')), a.comment ? h('p', { class: 'file-text' }, a.comment) : null))) : null,
        h('p', { class: 'muted small' }, t('exchange.origin.arrived'), ' ', ago(r.fetchedAt), r.importedBy ? ' · ' + t('exchange.origin.importedBy', { name: r.importedBy.name }) : null)))));
  },
});
