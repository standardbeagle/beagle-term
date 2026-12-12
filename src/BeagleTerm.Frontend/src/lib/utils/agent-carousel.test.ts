import { describe, it, expect } from 'vitest';
import { parsePost, type Post } from '$lib/stores/post-model';
import type { Surface } from '$lib/stores/surfaces.svelte';
import { carouselItems, carouselStripText, nextCurrent, stepIndex, postItemKey } from './agent-carousel';

/**
 * The agent detail view's carousel: which of an agent's posts and surfaces it holds, in what order, and which
 * card is current after the list changes. Pure — the component only renders this.
 */

const post = (id: string, extra: Record<string, unknown> = {}): Post => parsePost({
  id,
  projectKey: 'origin:github.com/acme/app',
  projectName: 'app',
  kind: 'update',
  severity: 'info',
  title: `Post ${id}`,
  actions: [],
  from: { processId: 'p-agent', name: 'claude · app', agent: 'claude' },
  createdAt: '2026-12-01T09:00:00Z',
  updatedAt: '2026-12-01T09:00:00Z',
  readAt: null,
  state: 'open',
  ...extra
}, 'local', 'sm1')!;

const question = (id: string, at: string, extra: Record<string, unknown> = {}) => post(id, {
  kind: 'action', createdAt: at, updatedAt: at, answerable: true,
  question: { options: [{ id: 'a', label: 'A' }], recommended: [], multiple: false, freeText: false },
  ...extra
});

const surface = (id: string, extra: Partial<Surface> = {}): Surface => ({
  id, ownerProcessId: 'p-agent', kind: 'markdown', title: `Surface ${id}`, placement: 'panel', data: { text: id },
  actions: [], state: 'open', seq: 1, sessionManagerId: 'sm1', ...extra
} as Surface);

const keys = (items: { key: string }[]) => items.map((i) => i.key);

describe('carouselItems', () => {
  it("holds only this agent's posts and displays", () => {
    const items = carouselItems(
      [post('mine'), post('theirs', { from: { processId: 'p-other', name: null, agent: null } })],
      [surface('s-mine'), surface('s-theirs', { ownerProcessId: 'p-other' })],
      ['p-agent']
    );
    expect(items.map((i) => (i.kind === 'post' ? i.post.id : i.surface.id)).sort()).toEqual(['mine', 's-mine']);
  });

  it('is empty with no owner, so the carousel is not drawn', () => {
    expect(carouselItems([post('a')], [surface('s')], [])).toEqual([]);
    expect(carouselItems([post('a')], [surface('s')], [null, undefined])).toEqual([]);
  });

  it('puts what needs the user first (oldest question first), then the newest of the rest', () => {
    const items = carouselItems(
      [
        post('old-update', { updatedAt: '2026-12-01T08:00:00Z' }),
        question('q-late', '2026-12-01T10:00:00Z'),
        post('new-update', { updatedAt: '2026-12-01T11:00:00Z' }),
        question('q-early', '2026-12-01T09:30:00Z'),
        post('blocked', { kind: 'update', demand: 'blocked', updatedAt: '2026-12-01T12:00:00Z' })
      ],
      [surface('note', { placement: 'pinned', updatedAt: '2026-12-01T10:30:00Z' })],
      ['p-agent']
    );
    expect(items.map((i) => (i.kind === 'post' ? i.post.id : i.surface.id)))
      .toEqual(['q-early', 'q-late', 'blocked', 'new-update', 'note', 'old-update']);
    expect(items.slice(0, 3).every((i) => i.needsYou)).toBe(true);
  });

  it('drops a question once it is answered, dismissed or withdrawn — wherever that happened', () => {
    const items = carouselItems(
      [
        question('open', '2026-12-01T09:00:00Z'),
        question('answered', '2026-12-01T09:00:00Z', { state: 'answered', answerable: false }),
        question('settled-elsewhere', '2026-12-01T09:00:00Z', { answerable: false }),
        post('dismissed', { dismissedAt: '2026-12-01T09:05:00Z' }),
        post('withdrawn', { state: 'withdrawn' })
      ],
      [],
      ['p-agent']
    );
    expect(keys(items)).toEqual([postItemKey({ hostKey: 'local', id: 'open' })]);
  });

  it('keeps news only until it is read or resolved', () => {
    const items = carouselItems(
      [post('unread'), post('read', { readAt: '2026-12-01T09:01:00Z' }),
        post('resolved', { resolved: { reason: 'answered', at: '2026-12-01T09:01:00Z' } })],
      [],
      ['p-agent']
    );
    expect(items.map((i) => (i.kind === 'post' ? i.post.id : ''))).toEqual(['unread']);
  });

  it('shows pinned notes and panels, never inline/overlay ones, closed ones, or an asking surface that is a post', () => {
    const items = carouselItems([], [
      surface('pinned', { placement: 'pinned' }),
      surface('panel'),
      surface('inline', { placement: 'inline' }),
      surface('overlay', { placement: 'overlay' }),
      surface('closed', { state: 'closed' }),
      surface('asks', { review: { state: 'pending', since: '2026-12-01T09:00:00Z' } }),
      surface('interview', { kind: 'frame', data: { app: 'beagle-interview/1' } })
    ], ['p-agent'], (s) => (s.review ? 'post' : 'display'));
    expect(items.map((i) => (i.kind === 'surface' ? i.surface.id : '')).sort()).toEqual(['panel', 'pinned']);
  });

  it("keeps an old host's asking surface (no posts there) as a needs-you card", () => {
    const items = carouselItems([], [surface('legacy-q', { review: { state: 'pending', since: 'x' } }), surface('note')],
      ['p-agent'], (s) => (s.review ? 'legacy' : 'display'));
    expect(items[0]).toMatchObject({ kind: 'surface', needsYou: true });
    expect(items[0].kind === 'surface' && items[0].surface.id).toBe('legacy-q');
  });
});

describe('nextCurrent', () => {
  const list = (...posts: Post[]) => carouselItems(posts, [], ['p-agent']);
  const a = post('a', { updatedAt: '2026-12-01T09:00:00Z' });
  const b = post('b', { updatedAt: '2026-12-01T09:10:00Z' });
  const c = post('c', { updatedAt: '2026-12-01T09:20:00Z' });

  it('starts on the first card', () => {
    const items = list(a, b);
    expect(nextCurrent(items, null, new Set(), false)).toBe(items[0].key);
  });

  it('makes a card that arrived current', () => {
    const before = list(a, b);
    const known = new Set(keys(before));
    const after = list(a, b, c);
    expect(nextCurrent(after, postItemKey(a), known, false)).toBe(postItemKey(c));
  });

  it('prefers an arriving question over arriving news', () => {
    const known = new Set(keys(list(a)));
    const q = question('q', '2026-12-01T09:00:00Z');
    expect(nextCurrent(list(a, c, q), postItemKey(a), known, false)).toBe(postItemKey(q));
  });

  it('leaves the card under a user who is working in the carousel', () => {
    const known = new Set(keys(list(a, b)));
    expect(nextCurrent(list(a, b, c), postItemKey(a), known, true)).toBe(postItemKey(a));
  });

  it('gives way to the first card when the current one left (an answered question)', () => {
    const items = list(b, c);
    expect(nextCurrent(items, postItemKey(a), new Set(keys(list(a, b, c))), false)).toBe(items[0].key);
  });

  it('is null with nothing to show', () => {
    expect(nextCurrent([], 'x', new Set(['x']), false)).toBeNull();
  });
});

describe('stepIndex and the strip', () => {
  it('wraps round both ways', () => {
    expect(stepIndex(0, -1, 3)).toBe(2);
    expect(stepIndex(2, 1, 3)).toBe(0);
    expect(stepIndex(1, 1, 3)).toBe(2);
    expect(stepIndex(0, 1, 0)).toBe(0);
  });

  it('says how many notices, and how many need the user', () => {
    const items = carouselItems([post('a'), question('q', '2026-12-01T09:00:00Z'), post('b')], [], ['p-agent']);
    expect(carouselStripText(items)).toBe('3 notices · 1 needs you');
    expect(carouselStripText(items.slice(1, 2))).toBe('1 notice');
  });
});
