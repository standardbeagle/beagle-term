import { describe, expect, it } from 'vitest';
import { createArrivals, panelItems } from './panel-items';
import type { Post } from '$lib/stores/post-model';
import type { QuestionItem } from './questions';

const post = (id: string, extra: Record<string, unknown> = {}) => ({
  id, hostKey: 'local', kind: 'action', severity: 'info', title: `Title ${id}`, projectName: 'shop', from: { name: 'claude', agent: 'claude', processId: 'p' },
  createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z', postedAt: '2026-12-01T09:00:00Z', readAt: null, dismissedAt: null,
  state: 'open', answerable: true, resolved: null, pressed: null, cleared: false, actions: [], hasHtml: false, ...extra
}) as unknown as Post;
const asking = (p: Post) => ({ key: `post:${p.hostKey}:${p.id}`, kind: 'post', post: p }) as unknown as QuestionItem;

describe('panelItems', () => {
  it('questions first in the order given, then what is to be read, each once', () => {
    const q1 = post('q1');
    const q2 = post('q2', { hasHtml: true });
    const update = post('u', { kind: 'update', answerable: false });
    const items = panelItems([asking(q2), asking(q1)], [q1, update, q2], () => false);
    expect(items.map((i) => [i.key, i.asks, i.detail])).toEqual([
      ['post:local:q2', true, 'claude \u00b7 shop \u00b7 page, question'],
      ['post:local:q1', true, 'claude \u00b7 shop \u00b7 question'],
      ['post:local:u', false, 'claude \u00b7 shop \u00b7 to read']
    ]);
  });

  it('what only a daemon lists has a row too, and says where it is dealt with', () => {
    const listed = (key: string, item: object) =>
      ({ key, kind: 'listed', title: key, since: 1, where: 'shop', item: { noticeId: null, surfaceId: null, owner: null, ...item } }) as unknown as QuestionItem;
    const items = panelItems([listed('prompt', { owner: { processId: 'p' } }), listed('outage', { noticeId: 'n9' })], [], () => false);
    expect(items.map((i) => [i.key, i.kind, i.asks, i.detail])).toEqual([
      ['prompt', 'listed', true, 'shop \u00b7 asked in its terminal'], ['outage', 'listed', true, 'shop']
    ]);
  });

  it('says of a chat that it asks in its chat', () => {
    const thread = (key: string, node: object) => ({ key, kind: 'thread', title: key, since: 1, where: 'Desktop 1', entry: { item: { kind: 'thread', node } } }) as unknown as QuestionItem;
    const listed = { key: 'l', kind: 'listed', title: 'l', since: 1, where: 'shop', item: { noticeId: null, surfaceId: null, owner: { processId: 'acp-s1' } } } as unknown as QuestionItem;
    expect(panelItems([thread('chat', { kind: 'agent' }), thread('term', { kind: 'process' }), listed], [], () => false).map((i) => i.what))
      .toEqual(['asked in its chat', 'asked in its terminal', 'asked in its chat']);
  });

  it('what was read leaves the list, unless it was looked at since the panel opened', () => {
    const read = post('r', { kind: 'update', answerable: false, readAt: '2026-12-01T10:00:00Z', cleared: true });
    const putAway = post('q', { cleared: true });
    expect(panelItems([], [read, putAway], () => false)).toEqual([]);
    expect(panelItems([], [read], (k) => k === 'post:local:r')).toHaveLength(1);
  });

  it('what was put off leaves the list at once, looked at or not, unless it is the one on screen', () => {
    const off = post('off', { cleared: true, snoozedUntil: '2026-12-01T18:00:00Z' });
    expect(panelItems([], [off], () => true)).toEqual([]);
    expect(panelItems([], [off], () => false, 'post:local:off').map((i) => i.what)).toEqual(['snoozed']);
  });
});

describe('createArrivals', () => {
  it('what a host holds when it is first heard is no arrival; what comes after is, once, oldest first', () => {
    const arrived = createArrivals();
    expect(arrived([], [])).toEqual([]);
    expect(arrived([post('old')], ['local'])).toEqual([]);
    const later = post('b', { createdAt: '2026-12-01T09:02:00Z' });
    const sooner = post('a', { createdAt: '2026-12-01T09:01:00Z' });
    expect(arrived([post('old'), later, sooner], ['local']).map((p) => p.id)).toEqual(['a', 'b']);
    expect(arrived([post('old'), later, sooner], ['local'])).toEqual([]);
  });

  it('the first question of a host that had none counts, and so does one asked anew', () => {
    const arrived = createArrivals();
    arrived([], ['local', 'far']);
    expect(arrived([post('f', { hostKey: 'far' })], ['local', 'far'])).toHaveLength(1);
    expect(arrived([post('f', { hostKey: 'far', postedAt: '2026-12-01T11:00:00Z' })], ['local', 'far'])).toHaveLength(1);
  });

  it('one that comes back by itself after a snooze arrives again; one the user woke does not', () => {
    const arrived = createArrivals();
    const [due, woken] = [post('due'), post('woken')];
    arrived([due, woken], ['local']);
    const off = { readAt: '2026-12-01T10:00:00Z', cleared: true, snoozedUntil: '2026-12-01T11:00:00Z' };
    expect(arrived([post('due', off), post('woken', off)], ['local'])).toEqual([]);
    expect(arrived([due, post('woken', { readAt: off.readAt })], ['local']).map((p) => p.id)).toEqual(['due']);
    expect(arrived([due, woken], ['local'])).toEqual([]);
  });
});
