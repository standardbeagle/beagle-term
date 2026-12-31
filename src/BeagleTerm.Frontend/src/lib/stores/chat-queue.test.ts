import { describe, it, expect, vi, beforeEach } from 'vitest';

const calls = vi.hoisted(() => [] as { method: string; payload: unknown }[]);
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: (method: string, payload: unknown) => {
    calls.push({ method, payload });
    return Promise.resolve({ ok: true, value: { queue: { items: [] } } });
  }
}));

import { chipLabel, composerSendAction, parseChatQueue, parseSentItem, sameQueueTarget, sendQueueOp, waitingCount } from './chat-queue';

describe('composerSendAction — what Enter does in a chat with a queue', () => {
  it('is a new thread with Alt held, turn or no turn', () => {
    expect(composerSendAction(false, false, true)).toBe('thread');
    expect(composerSendAction(true, false, true)).toBe('thread');
  });

  it('sends when no turn runs, queues while one does', () => {
    expect(composerSendAction(false, false)).toBe('send');
    expect(composerSendAction(true, false)).toBe('queue');
  });

  it('is Interrupt & send with Ctrl/Cmd held', () => {
    expect(composerSendAction(true, true)).toBe('interrupt');
    expect(composerSendAction(false, true)).toBe('interrupt');
  });
});

describe('parseChatQueue', () => {
  it('reads a thread\'s result, and drops what is malformed in it', () => {
    const row = { id: 't', text: 'z', chatId: 'p2', branch: 'b' };
    const q = parseChatQueue({ telling: true, threads: [
      { ...row, told: true, result: { outcome: 'done', message: 'ok', files: 1, names: ['a', 3], review: true } },
      { ...row, result: { outcome: 'failed' } },
      { ...row, result: { message: 'no outcome' } },
      { ...row, result: null }
    ] })!;
    expect(q.telling).toBe(true);
    expect(q.threads.map((t) => [t.told, t.result])).toEqual([
      [true, { outcome: 'done', message: 'ok', files: 1, names: ['a'], review: true }],
      [false, { outcome: 'failed', message: null, files: null, names: [], review: false }],
      [false, { outcome: null, message: 'no outcome', files: null, names: [], review: false }],
      [false, null]
    ]);
  });

  it('reads why a thread cannot start yet', () => {
    const q = parseChatQueue({ items: [
      { id: 'm', text: 'x', state: 'moving', waiting: '2 of 2 agents running' }, { id: 'n', text: 'y', state: 'moving', waiting: null }
    ] })!;
    expect(q.items.map((i) => i.waiting)).toEqual(['2 of 2 agents running', undefined]);
  });

  it('reads a message on its way to a thread, and the threads the chat started', () => {
    const q = parseChatQueue({
      items: [{ id: 'm', text: 'x', state: 'moving', thread: { cwd: '/w', branch: 'thread/m', uncommitted: 2 } }, { id: 'n', text: 'y', state: 'moving' }],
      threads: [{ id: 't', text: 'z', chatId: 'p2', branch: 'thread/t', uncommitted: 3 }, { id: 'broken' }]
    })!;
    expect(q.items.map((i) => [i.state, i.threadReady])).toEqual([['moving', true], ['moving', false]]);
    expect(q.threads).toEqual([{ id: 't', text: 'z', chatId: 'p2', branch: 'thread/t', uncommitted: 3, result: null, telling: false, told: false }]);
    expect(waitingCount(q)).toBe(0);
  });

  it('reads the daemon wire shape', () => {
    const q = parseChatQueue({
      items: [
        { id: 'a', text: 'one', state: 'queued', createdAt: 5, interrupt: false },
        { id: 'b', text: 'two', state: 'uncertain', createdAt: 6, interrupt: true }
      ],
      paused: 'You stopped the turn.',
      heldForUpgrade: true,
      interrupting: 'b'
    });
    expect(q).toEqual({
      items: [
        { id: 'a', text: 'one', state: 'queued', createdAt: 5, interrupt: false, threadReady: false },
        { id: 'b', text: 'two', state: 'uncertain', createdAt: 6, interrupt: true, threadReady: false }
      ],
      paused: 'You stopped the turn.',
      heldForUpgrade: true,
      interrupting: 'b',
      threads: [],
      telling: false
    });
  });

  it('is null when the host sent no queue (an older daemon), and drops malformed items', () => {
    expect(parseChatQueue(undefined)).toBeNull();
    expect(parseChatQueue('x')).toBeNull();
    const q = parseChatQueue({ items: [{ id: '', text: 'x' }, { text: 'no id' }, { id: 'ok', text: 't', state: 'bogus' }] });
    expect(q?.items).toEqual([{ id: 'ok', text: 't', state: 'queued', createdAt: 0, interrupt: false, threadReady: false }]);
    expect(q?.paused).toBeNull();
  });

  it('reads what Claude refused a prompt for, and leaves out what it does not know', () => {
    expect(parseChatQueue({ items: [], refusal: { why: 'limit', until: 5, goesOn: true } })?.refusal).toEqual({ why: 'limit', until: 5, goesOn: true });
    expect(parseChatQueue({ items: [], refusal: { why: 'signed-out', until: null } })?.refusal).toEqual({ why: 'signed-out', until: null, goesOn: false });
    expect(parseChatQueue({ items: [], refusal: { why: 'weather' } })).not.toHaveProperty('refusal');
    expect(parseChatQueue({ items: [], refusal: null })).not.toHaveProperty('refusal');
  });

  it('reads that the prompts are not on disk, and leaves it out otherwise', () => {
    expect(parseChatQueue({ items: [], notSaved: true })?.notSaved).toBe(true);
    expect(parseChatQueue({ items: [], notSaved: false })).not.toHaveProperty('notSaved');
    expect(parseChatQueue({ items: [], saveProblem: 'the disk is full', canSendUnsaved: true }))
      .toMatchObject({ saveProblem: 'the disk is full', canSendUnsaved: true });
    expect(parseChatQueue({ items: [], saveProblem: null, canSendUnsaved: false })).not.toHaveProperty('canSendUnsaved');
  });

  it('reads the item the daemon just sent', () => {
    expect(parseSentItem({ id: 'a', text: 'go', state: 'delivered' })?.text).toBe('go');
    expect(parseSentItem(null)).toBeNull();
  });
});

describe('sendQueueOp', () => {
  beforeEach(() => { calls.length = 0; });

  it('passes the op as a fact, as one acp:queue request', async () => {
    await sendQueueOp({ kind: 'acp', sessionId: 's1' }, { op: 'interrupt', text: 'now' });
    await sendQueueOp({ kind: 'acp', sessionId: 's1' }, { op: 'remove', itemId: 'i1' });
    expect(calls).toEqual([
      { method: 'acp:queue', payload: { sessionId: 's1', op: 'interrupt', text: 'now' } },
      { method: 'acp:queue', payload: { sessionId: 's1', op: 'remove', itemId: 'i1' } }
    ]);
  });

  it('addresses a /claude chat by its process, on its session manager (process:queue)', async () => {
    await sendQueueOp({ kind: 'process', processId: 'p1', sessionManagerId: 'sm1' }, { op: 'add', text: 'next' });
    await sendQueueOp({ kind: 'process', processId: 'p1' }, { op: 'resume' });
    expect(calls).toEqual([
      { method: 'process:queue', payload: { processId: 'p1', sessionManagerId: 'sm1', op: 'add', text: 'next' } },
      { method: 'process:queue', payload: { processId: 'p1', op: 'resume' } }
    ]);
  });
});

describe('sameQueueTarget', () => {
  it('matches the same chat of the same adapter only', () => {
    expect(sameQueueTarget({ kind: 'acp', sessionId: 'a' }, { kind: 'acp', sessionId: 'a' })).toBe(true);
    expect(sameQueueTarget({ kind: 'acp', sessionId: 'a' }, { kind: 'acp', sessionId: 'b' })).toBe(false);
    expect(sameQueueTarget({ kind: 'process', processId: 'a' }, { kind: 'process', processId: 'a', sessionManagerId: 's' })).toBe(true);
    expect(sameQueueTarget({ kind: 'acp', sessionId: 'a' }, { kind: 'process', processId: 'a' })).toBe(false);
  });
});

describe('chipLabel', () => {
  it('shows the first line, trimmed', () => {
    expect(chipLabel('  hello\nworld ')).toBe('hello');
    expect(chipLabel('x'.repeat(100), 10)).toBe('xxxxxxxxx…');
  });

  it('reads the title of a message that looks separate, and nothing else for it', () => {
    const read = (suggested: unknown) => parseChatQueue({ items: [{ id: 'a', text: 't', state: 'queued', suggested }] })!.items[0].suggested;
    expect(read('Release changelog')).toBe('Release changelog');
    expect(read('')).toBeUndefined();
    expect(read({})).toBeUndefined();
  });
});
