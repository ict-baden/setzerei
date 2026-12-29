// SPDX-License-Identifier: MIT
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { BOX, chunkByStep, layout, newStepId, passed, placeOf, problems } from '../../src/Setzerei/wwwroot/ui/workflow.js';

const step = (id, status, more = {}) => ({ id, name: id, nameKey: null, status, initial: false, signature: false, notify: 'next', recipients: [], recipientsOpen: false, ...more });
const go = (from, to, more = {}) => ({ from, to, name: from + '-' + to, nameKey: null, roleIds: ['r'], otherPerson: 'none', timed: false, commentRequired: false, ...more });
const STEPS = [step('draft', 'inWork', { initial: true }), step('review', 'locked'), step('released', 'published'), step('withdrawn', 'locked')];
const WAYS = [go('draft', 'review'), go('review', 'released'), go('review', 'draft'), go('released', 'withdrawn'), go('withdrawn', 'released')];

test('Fortschritt: bis zur Freigabe, ein späterer Schritt nur, wenn die Fassung dort steht', () => {
  assert.deepEqual(passed(STEPS, 'review').map(s => s.id + ':' + s.place), ['draft:done', 'review:now', 'released:next']);
  assert.deepEqual(passed(STEPS, 'released').map(s => s.place), ['done', 'done', 'now']);
  assert.deepEqual(passed(STEPS, 'withdrawn').map(s => s.id + ':' + s.place), ['draft:done', 'review:done', 'released:done', 'withdrawn:now']);
  assert.deepEqual(passed([STEPS[0], STEPS[1]], 'draft').map(s => s.place), ['now', 'next']);
});

test('Sammelentscheidung: je Schritt eine Gruppe mit jedem Wechsel, der für eine Datei offensteht, und wer nicht dabei ist', () => {
  const other = { to: 'released', refusal: { key: 'approval.otherPerson' } };
  const file = (id, at, to, refused = []) => ({ id, step: { id: at }, transitions: to.map(x => ({ to: x })), refused });
  const { groups, omitted } = chunkByStep([
    file('a', 'review', ['draft'], [other]), file('b', 'draft', ['review']), file('c', 'review', ['released', 'draft']), file('d', 'withdrawn', [], [{ to: 'released', refusal: { key: 'approval.roleMissing' } }]), file('e', 'review', ['released']),
  ]);
  assert.deepEqual(groups.map(g => [g.items.map(i => i.id), g.options.map(o => [o.to, o.items.map(i => i.id), o.left.map(l => [l.item.id, l.refusal?.key])])]), [
    [['a', 'c', 'e'], [['draft', ['a', 'c'], [['e', undefined]]], ['released', ['c', 'e'], [['a', 'approval.otherPerson']]]]],
    [['b'], [['review', ['b'], []]]],
  ]);
  assert.deepEqual(omitted.map(x => x.id), ['d']);
  assert.deepEqual(chunkByStep([]), { groups: [], omitted: [] });
});

test('Grafik: Anfang links, jeder Schritt eine Spalte hinter seinem ersten Vorgänger, nichts überdeckt sich', () => {
  const { nodes, edges, width, height } = layout([...STEPS, step('lost', 'locked')], WAYS);
  assert.deepEqual(['draft', 'review', 'released', 'withdrawn', 'lost'].map(id => nodes.get(id).column), [0, 1, 2, 3, 4]);
  assert.equal(edges.length, WAYS.length);
  assert.ok(edges.every(e => /^M/.test(e.path) && !/NaN|undefined/.test(e.path) && e.x > 0 && e.x < width && e.y > 0 && e.y < height));
  const boxes = [...nodes.values()];
  for (const [i, a] of boxes.entries()) for (const b of boxes.slice(i + 1)) assert.ok(Math.abs(a.x - b.x) >= BOX.width || Math.abs(a.y - b.y) >= BOX.height);
  assert.ok(layout([], []).width > 0);
});

test('Grafik: mehrere Schritte in einer Spalte und Abkürzungen über Spalten hinweg', () => {
  const steps = [step('a', 'inWork', { initial: true }), step('b', 'locked'), step('c', 'locked'), step('d', 'published')];
  const { nodes, edges } = layout(steps, [go('a', 'b'), go('a', 'c'), go('b', 'd'), go('c', 'd'), go('a', 'ghost')]);
  assert.equal(nodes.get('b').column, nodes.get('c').column);
  assert.notEqual(nodes.get('b').y, nodes.get('c').y);
  assert.equal(edges.length, 4); // der Übergang ins Leere fehlt
});

test('Prüfung: ein guter Ablauf hat keine Mängel, jeder Fehler nennt seine Stelle', () => {
  const found = (steps, ways) => problems({ steps, transitions: ways }).map(p => p.key.replace('approval.check.', '') + '@' + (p.step ?? p.transition ?? ''));
  assert.deepEqual(found(STEPS, WAYS), []);
  assert.ok(found(STEPS.map(s => (s.id === 'released' ? { ...s, status: 'locked' } : s)), WAYS).some(x => x.startsWith('published')));
  assert.ok(found([...STEPS, step('lost', 'locked')], WAYS).includes('unreachable@lost'));
  assert.ok(found([...STEPS, step('lost', 'locked')], WAYS).includes('deadEnd@lost'));
  assert.ok(found(STEPS.map(s => (s.id === 'review' ? { ...s, name: ' ' } : s)), WAYS).includes('nameMissing@review'));
  assert.ok(found(STEPS.map(s => (s.id === 'review' ? { ...s, name: 'DRAFT' } : s)), WAYS).some(x => x.startsWith('stepName@')));
  assert.ok(found(STEPS, WAYS.map((w, i) => (i === 1 ? { ...w, roleIds: [] } : w))).includes('roles@1'));
  assert.ok(found(STEPS, [...WAYS, go('draft', 'review')]).some(x => x.startsWith('transitionTwice@')));
  assert.ok(found(STEPS, [...WAYS, go('draft', 'draft')]).includes('transitionSelf@5'));
  assert.ok(found(STEPS.map(s => (s.id === 'released' ? { ...s, notify: 'list' } : s)), WAYS).includes('recipients@released'));
});

test('Neue Schritte bekommen eine freie Kennung, Fehler des Servers finden ihre Stelle', () => {
  const ids = new Set(STEPS.map(s => s.id));
  const steps = [...STEPS];
  for (let i = 0; i < 20; i++) { const id = newStepId(steps); assert.ok(!ids.has(id), id); ids.add(id); steps.push(step(id, 'locked')); }
  assert.deepEqual(placeOf('steps.1.name', { steps: STEPS, transitions: WAYS }), { step: 'review' });
  assert.deepEqual(placeOf('transitions.2.roleIds', { steps: STEPS, transitions: WAYS }), { transition: 2 });
});
