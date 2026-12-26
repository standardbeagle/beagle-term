import { describe, expect, it } from 'vitest';
import { anyNew, askingPostsOf, markerText, postFinished, postOfSurface, questionKeys, questionTakingOver, routeSurface, surfaceAsks } from './post-placement';
import { asRead, asSnoozed } from '$lib/stores/post-model';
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

  it('waits as the daemon says, whatever else the post carries', () => {
    const says = (waits: string, extra = {}) => post('a1', 'p-a', { waits, ...extra });
    expect(askingPostsOf([says('none')], ['p-a'])).toEqual([]);
    expect(askingPostsOf([says('seen', { readAt: null })], ['p-a']).map((p) => p.waits)).toEqual(['seen']);
    // From before it said: the same rule from what it did send.
    expect(post('a1', 'p-a').waits).toBe('new');
    expect(post('a1', 'p-a', { readAt: 'x' }).waits).toBe('seen');
    expect(post('a1', 'p-a', { answerable: false }).waits).toBe('none');
    expect(post('a1', 'p-a', { dismissedAt: 'x' }).waits).toBe('none');
  });

  it('opening one takes the movement off the mark, never the mark', () => {
    const [a, b] = [post('a1', 'p-a'), post('a22', 'p-a')];
    expect(anyNew([a, b])).toBe(true);
    const opened = [asRead(a, 'now'), asRead(b, 'now')];
    expect(anyNew(opened)).toBe(false);
    expect(askingPostsOf(opened, ['p-a'])).toHaveLength(2);
    expect(asRead(post('a1', 'p-a', { answerable: false }), 'now').waits).toBe('none');
  });

  it("a terminal's marker counts only its own posts, never an adjacent agent's", () => {
    const list = [post('a1', 'p-a'), post('b1', 'p-b'), post('a2', 'p-a', { answerable: false }), post('a3', 'p-a', { dismissedAt: 'x' }), post('a4x', 'p-a', { readAt: '2026-12-01T10:00:00Z' })];
    // Opened and closed again: it still waits.
    expect(askingPostsOf(list, ['p-a']).map((p) => p.id)).toEqual(['a1', 'a4x']);
    expect(askingPostsOf(list, ['p-b']).map((p) => p.id)).toEqual(['b1']);
    expect(askingPostsOf(list, [null, undefined])).toEqual([]);
    // Put off: on no count until it is back.
    expect(askingPostsOf([asSnoozed(list[0], '2026-12-01T18:00:00Z', 'now'), list[4]], ['p-a']).map((p) => p.id)).toEqual(['a4x']);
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

describe('a new question takes over a column left on a finished one', () => {
  const at = (id: string, minute: number, extra: Record<string, unknown> = {}) =>
    post(id, 'agent', { createdAt: `2026-12-01T09:${String(minute).padStart(2, '0')}:00Z`, ...extra });
  const finished = at('done', 0, { answerable: false });
  const interviewDone = at('iv', 0, { surface: { id: 's', kind: 'frame', placement: 'panel', data: { app: 'beagle-interview/1', status: 'done' }, hasPage: false, actions: [] } });

  it('knows a finished post: not answerable, or an interview its agent finished', () => {
    expect(postFinished(finished)).toBe(true);
    expect(postFinished(interviewDone)).toBe(true);
    expect(postFinished(at('q', 1))).toBe(false);
  });

  it('switches to a question that arrived after the column last changed', () => {
    const waiting = at('old', 1);
    const known = questionKeys([waiting]);
    const arrived = at('new', 2);
    expect(questionTakingOver(interviewDone, [waiting, arrived], known)?.id).toBe('new');
  });

  it('never yanks a column the user pointed at an old finished post to a question already waiting', () => {
    const waiting = at('old', 1);
    expect(questionTakingOver(finished, [waiting], questionKeys([waiting]))).toBeUndefined();
  });

  it('never switches a column showing a live question', () => {
    const live = at('live', 1);
    expect(questionTakingOver(live, [live, at('new', 2)], questionKeys([live]))).toBeUndefined();
  });

  it('prefers a question from the shown post\'s own project', () => {
    const other = at('other', 1, { projectKey: 'folder:/w/other' });
    const mine = at('mine', 3);
    expect(questionTakingOver(finished, [other, mine], new Set())?.id).toBe('mine');
  });
});
