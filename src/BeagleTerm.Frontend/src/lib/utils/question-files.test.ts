import { describe, expect, it, vi } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(), on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {}
}));

import { createQuestionFiles, fileQuestionOf, postQuestion, SENDING, surfaceQuestion, takesFiles } from './question-files';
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

async function attached(h: ReturnType<typeof host>, q = Q) {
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
