import { describe, expect, it } from 'vitest';
import { askingPostsOf, markerText, postOfSurface, routeSurface, surfaceAsks } from './post-placement';
import { parsePost, type Post } from '$lib/stores/posts.svelte';

const post = (id: string, owner: string, extra: Record<string, unknown> = {}): Post =>
  parsePost({ id, projectKey: 'folder:/w/app', kind: 'action', from: { processId: owner, name: owner }, createdAt: `2026-12-01T09:00:0${id.length}Z`, answerable: true, ...extra }, 'local', 'sm1')!;

describe('post placement', () => {
  it('a surface that asks nothing is a live display, wherever it was placed', () => {
    for (const placement of ['pinned', 'panel', 'overlay', 'inline'])
      expect(routeSurface({ kind: 'markdown', data: { placement }, review: null }, true)).toBe('display');
    expect(routeSurface({ kind: 'table', data: {} }, true)).toBe('display');
  });

  it('a question goes to the column, whatever placement it asked for — panel and overlay included', () => {
    expect(routeSurface({ kind: 'markdown', data: {}, review: { state: 'pending' } }, true)).toBe('post');
    expect(routeSurface({ kind: 'frame', data: { app: 'beagle-interview/1' } }, true)).toBe('post');
    expect(surfaceAsks({ kind: 'form', data: {}, review: { state: 'submitted' } })).toBe(true);
  });

  it('a host from before posts keeps its questions where they were (it has no post to open)', () => {
    expect(routeSurface({ kind: 'frame', data: { app: 'beagle-interview/1' } }, false)).toBe('legacy');
    expect(routeSurface({ kind: 'markdown', data: {} }, false)).toBe('display');
  });

  it("a terminal's marker counts only its own posts, never an adjacent agent's", () => {
    const list = [post('a1', 'p-a'), post('b1', 'p-b'), post('a2', 'p-a', { answerable: false }), post('a3', 'p-a', { dismissedAt: 'x' })];
    expect(askingPostsOf(list, ['p-a']).map((p) => p.id)).toEqual(['a1']);
    expect(askingPostsOf(list, ['p-b']).map((p) => p.id)).toEqual(['b1']);
    expect(askingPostsOf(list, [null, undefined])).toEqual([]);
  });

  it('two agents asking at once stay two posts, each with its owner, oldest first per owner', () => {
    const list = [post('aaa', 'p-a'), post('b', 'p-b'), post('a', 'p-a')];
    expect(askingPostsOf(list, ['p-a']).map((p) => p.id)).toEqual(['a', 'aaa']);
    expect(askingPostsOf(list, ['p-b']).map((p) => p.from.processId)).toEqual(['p-b']);
    expect(markerText(1)).toBe('Asks you something');
    expect(markerText(2)).toBe('Asks you 2 things');
  });

  it("finds a surface's post on its host: the open round, else the thread's latest", () => {
    const answered = post('r1', 'p-a', { surface: { id: 'iv', actions: [] }, state: 'answered', createdAt: '2026-12-01T09:00:00Z' });
    const open = post('r2', 'p-a', { surface: { id: 'iv', actions: [] }, createdAt: '2026-12-01T09:05:00Z' });
    const other = post('x', 'p-b', { surface: { id: 'iv', actions: [] } });
    expect(postOfSurface([answered, open, other], 'local', 'p-a', 'iv')?.id).toBe('r2');
    expect(postOfSurface([answered, other], 'local', 'p-a', 'iv')?.id).toBe('r1');
    expect(postOfSurface([answered], 'u@h:22', 'p-a', 'iv')).toBeUndefined();
  });
});
