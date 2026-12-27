import { describe, expect, it, vi } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(), on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {}
}));

import { createQuestionFiles, fileQuestionOf, postQuestion, SENDING, surfaceQuestion, takesFiles, type FileQuestion } from './question-files';
import type { TryRequest } from './host-file-transfer';
import type { Post } from '$lib/stores/post-model';

const Q = { hostKey: 'box', for: 'post:n-1', sessionManagerId: 'sm-old', posted: 't1' };

function host(over: { older?: boolean; refuse?: boolean } = {}) {
  const calls: { method: string; payload: Record<string, unknown> }[] = [];
  let ids = 0;
  const tryRequest = (async (method: string, payload: Record<string, unknown> = {}) => {
    calls.push({ method, payload });
    if (method === 'files:uploadBegin') return { ok: true, value: { uploadId: `u${++ids}`, ...(over.older ? {} : { forAnswer: true }) } };
    if (method === 'files:uploadChunk' && over.refuse) return { ok: false, error: { message: 'No room', code: 'backend', payload: { code: 'disk-full' } } };
    if (method === 'files:uploadEnd') return { ok: true, value: { path: '/h/f', insert: 'f', name: 'f', bytes: 2 } };
    return { ok: true, value: {} };
  }) as unknown as TryRequest;
  const release = vi.fn();
  const hold = vi.fn(() => release);
  const files = createQuestionFiles(tryRequest, () => ({ sessionManagerId: 'sm-now' }), hold);
  return { calls, files, hold, release, aborted: () => calls.filter((c) => c.method === 'files:uploadAbort').map((c) => c.payload.uploadId) };
}

const shot = () => new File(['ab'], 'shot.png', { type: 'image/png' });

async function attached(h: ReturnType<typeof host>, q: FileQuestion = Q) {
  const list = h.files.of(q);
  list.add([shot()]);
  await vi.waitFor(() => expect(list.items[0].state).toBe('complete'));
  return list;
}

describe('the files on a question', () => {
  it('say which question they are for, go to its host as it is reached now, and go with its answer once', async () => {
    const h = host();
    const list = await attached(h);
    expect(h.calls[0]).toEqual({ method: 'files:uploadBegin', payload: { sessionManagerId: 'sm-now', name: 'shot.png', size: 2, for: 'post:n-1', type: 'image/png' } });
    const give = vi.fn(async () => ({ refused: null }));
    await h.files.send(Q, give);
    await h.files.send(Q, give);
    expect(give.mock.calls).toEqual([[['u1']], [[]]]);
    expect(list.items).toEqual([]);
    // They are the agent's now, whatever becomes of the question.
    h.files.over(Q);
    expect(h.aborted()).toEqual([]);
    expect(h.hold).toHaveBeenCalledTimes(1);
    expect(h.release).toHaveBeenCalledTimes(1);
  });

  it('hold the answer back while one is on its way or failed', async () => {
    const h = host({ refuse: true });
    const list = h.files.of(Q);
    list.add([shot()]);
    const give = vi.fn(async () => ({ refused: null }));
    expect((await h.files.send(Q, give)).refused).toBe('Waiting for a file to arrive.');
    await vi.waitFor(() => expect(list.items[0].state).toBe('failed'));
    expect((await h.files.send(Q, give)).refused).toMatch(/was not sent/);
    expect(give).not.toHaveBeenCalled();
  });

  it('stay on the question when the answer was refused, and are given up when it was settled elsewhere', async () => {
    const h = host();
    const list = await attached(h);
    await h.files.send(Q, async () => ({ refused: 'No' }));
    expect(list.items).toHaveLength(1);
    await h.files.send(Q, async () => ({ refused: null, settled: true }));
    expect(list.items).toEqual([]);
    expect(h.aborted()).toEqual(['u1']);
  });

  it('are not given up under an answer that is on its way', async () => {
    const h = host();
    await attached(h);
    let answer!: (v: { refused: null }) => void;
    const going = h.files.send(Q, () => new Promise((r) => { answer = r; }));
    // The host's own word that the question is answered can come before the reply.
    h.files.over(Q);
    expect((await h.files.send(Q, async () => ({ refused: null }))).refused).toBe(SENDING);
    answer({ refused: null });
    await going;
    expect(h.aborted()).toEqual([]);
  });

  it('are given up when an answer is refused and the question was over meanwhile', async () => {
    const h = host();
    const list = await attached(h);
    await h.files.send(Q, async () => {
      h.files.over(Q);
      return { refused: 'The terminal that asked has ended' };
    });
    expect(list.items).toEqual([]);
    expect(h.aborted()).toEqual(['u1']);
    expect(h.release).toHaveBeenCalledTimes(1);
  });

  it('go with a page whose agent goes on in another terminal, and not with one that asks something else', async () => {
    const page = (processId: string, round: number, over: Record<string, unknown> = {}) => ({
      id: 'n-1', hostKey: 'box', sessionManagerId: 'sm', postedAt: 't1', state: 'open', from: { processId },
      surface: { id: 'iv', data: { app: 'beagle-interview/1', round }, actions: [] }, ...over
    }) as unknown as Post;
    const h = host();
    const list = await attached(h, postQuestion(page('p1', 1)));
    h.files.changed(page('p1', 1), page('p2', 1));
    expect(h.files.of(postQuestion(page('p2', 1)))).toBe(list);
    expect(h.aborted()).toEqual([]);
    list.add([shot()]);
    await vi.waitFor(() => expect(list.items[1].state).toBe('complete'));
    expect(h.calls.filter((c) => c.method === 'files:uploadBegin').map((c) => c.payload.for)).toEqual(['surface:p1/iv#1', 'surface:p2/iv#1']);
    // A frame without the page's data says nothing about its round.
    h.files.changed(page('p2', 1), page('p2', 1, { surface: { id: 'iv', data: null, actions: [] } }));
    expect(list.items).toHaveLength(2);
    h.files.changed(page('p2', 1), page('p2', 2));
    expect(list.items).toEqual([]);
    expect(h.aborted()).toEqual(['u1', 'u2']);
  });

  it('are given up when a page is over, which comes without the page’s data', async () => {
    const page = (id: string, state: string, data: unknown) => ({
      id: 'n-1', hostKey: 'box', sessionManagerId: 'sm', postedAt: 't1', state, from: { processId: 'p1' }, surface: { id, data, actions: [] }
    }) as unknown as Post;
    const asked = page('iv', 'open', { app: 'beagle-interview/1', round: 1 });
    const h = host();
    const list = await attached(h, postQuestion(asked));
    const other = await attached(h, postQuestion(page('iv#1', 'open', { app: 'beagle-interview/1', round: 1 })));
    h.files.changed(asked, page('iv', 'withdrawn', null));
    expect(list.items).toEqual([]);
    expect(h.release).toHaveBeenCalledTimes(1);
    // Removed after a frame that had no data: nothing names the round any more.
    const again = await attached(h, postQuestion(asked));
    h.files.over(postQuestion(page('iv', 'open', null)));
    expect(again.items).toEqual([]);
    // Another page whose name begins the same keeps its own.
    expect(other.items).toHaveLength(1);
  });

  it('are given up when the question is posted again under its id, or closed', async () => {
    const notice = (postedAt: string, state = 'open') => ({ id: 'n-1', hostKey: 'box', sessionManagerId: 'sm', postedAt, state, surface: null, from: {} }) as unknown as Post;
    const h = host();
    const first = await attached(h, postQuestion(notice('t1')));
    h.files.changed(notice('t1'), notice('t2'));
    expect(first.items).toEqual([]);
    const second = await attached(h, postQuestion(notice('t2')));
    h.files.changed(notice('t2'), notice('t2', 'answered'));
    expect(second.items).toEqual([]);
    expect(h.aborted()).toEqual(['u1', 'u2']);
  });

  it('are at most as many as an answer carries, and the list says so', () => {
    const list = host().files.of(Q);
    list.add(Array.from({ length: 33 }, shot));
    expect(list.items).toHaveLength(32);
    expect(list.note).toMatch(/at most 32 files/);
  });

  it('are not taken by a session server that would drop them from the answer', async () => {
    const h = host({ older: true });
    const list = h.files.of(Q);
    list.add([shot()]);
    await vi.waitFor(() => expect(list.items[0].state).toBe('failed'));
    expect(list.items[0].error).toMatch(/older and takes no files with an answer/);
    expect(h.aborted()).toEqual(['u1']);
  });

  it('are another question’s when it is posted again, or on the next round', () => {
    const h = host();
    expect(h.files.of({ ...Q, posted: 't2' })).not.toBe(h.files.of(Q));
    const round = (n: number) => surfaceQuestion({ ownerProcessId: 'p', id: 'iv', data: { app: 'beagle-interview/1', round: n }, sessionManagerId: 'sm' }, 'box');
    expect(round(2).for).toBe('surface:p/iv#2');
    expect(h.files.of(round(1))).not.toBe(h.files.of(round(2)));
  });
});

describe('what a post’s files are for', () => {
  const post = (over: Record<string, unknown>) => ({
    id: 'n-1', hostKey: 'local', sessionManagerId: 'sm', postedAt: 't', answerable: true, replyable: false, question: null, round: null, surface: null,
    from: { processId: 'p' }, ...over
  }) as unknown as Post;
  const ask = { type: 'event' };

  it('is its page, where it has one', () => {
    expect(postQuestion(post({})).for).toBe('post:n-1');
    expect(postQuestion(post({ surface: { id: 'rv', data: {}, actions: [] } })).for).toBe('surface:p/rv#');
  });

  it('is nothing on a post that asks nothing, or a program’s question without words', () => {
    expect(takesFiles(post({}))).toBe(false);
    expect(takesFiles(post({ replyable: true }))).toBe(true);
    expect(takesFiles(post({ replyable: true, answerable: false }))).toBe(false);
    expect(takesFiles(post({ surface: { id: 'rv', data: {}, actions: [{ id: 'ok', effect: ask }] } }))).toBe(true);
    const round = (...questions: unknown[]) => post({ round: { protocol: 'question', questions } });
    expect(takesFiles(round({ id: 'a', kind: 'choice', freeText: false }))).toBe(false);
    expect(fileQuestionOf(round({ id: 'a', kind: 'choice', freeText: false }, { id: 'b', kind: 'text', freeText: false }))).toBe('b');
  });
});
