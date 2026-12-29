import { describe, expect, it, vi } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(), on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {}
}));

import { ChatAttachments, messageWithFiles } from './chat-attachments.svelte';
import type { TryRequest } from '$lib/utils/host-file-transfer';

type Call = { method: string; payload: Record<string, unknown> };

function host(refuse: { code: string } | null = null) {
  const calls: Call[] = [];
  const state = { refuse };
  let ids = 0;
  const tryRequest = (async (method: string, payload: Record<string, unknown> = {}) => {
    calls.push({ method, payload });
    if (method === 'files:uploadBegin') return { ok: true, value: { uploadId: `u${++ids}` } };
    if (method === 'files:uploadChunk' && state.refuse) {
      return { ok: false, error: { message: 'No room', code: 'backend', payload: state.refuse } };
    }
    if (method === 'files:uploadEnd') return { ok: true, value: { path: `/h/${payload.uploadId}/f`, insert: 'f', name: 'f', bytes: 2 } };
    return { ok: true, value: {} };
  }) as unknown as TryRequest;
  return { calls, state, tryRequest };
}

const file = (name: string) => new File(['ab'], name);

describe('the files on a chat message', () => {
  it('go to the host of the agent, and are the message’s only when all are complete', async () => {
    const h = host();
    const a = new ChatAttachments(h.tryRequest);
    a.sessionManagerId = 'sm-remote';
    a.add([file('my shot.png'), file('b.txt')]);
    expect(a.blocked).toBe('Waiting for 2 files to arrive.');
    expect(a.take()).toBeNull();

    await vi.waitFor(() => expect(a.blocked).toBeNull());
    for (const c of h.calls) expect(c.payload.sessionManagerId).toBe('sm-remote');
    expect(a.take()).toMatchObject([{ path: '/h/u1/f', name: 'my shot.png' }, { path: '/h/u2/f', name: 'b.txt' }]);
    expect(a.items).toEqual([]);
    // Handed over: the message has them now, and nothing here takes them away.
    a.clear();
    expect(h.calls.map((c) => c.method)).not.toContain('files:uploadAbort');
  });

  it('hold the message back while one failed, until it is sent again or removed', async () => {
    const h = host({ code: 'disk-full' });
    const a = new ChatAttachments(h.tryRequest);
    a.add([file('a')]);
    await vi.waitFor(() => expect(a.items[0].state).toBe('failed'));
    expect(a.items[0].error).toBe('No room');
    expect(a.take()).toBeNull();
    h.state.refuse = null;
    a.retry(a.items[0].id);
    await vi.waitFor(() => expect(a.items[0].state).toBe('complete'));
    expect(a.blocked).toBeNull();
  });

  it('are taken off the host when they are removed or the chat is closed', async () => {
    const h = host();
    const a = new ChatAttachments(h.tryRequest);
    a.add([file('a'), file('b')]);
    await vi.waitFor(() => expect(a.blocked).toBeNull());
    a.remove(a.items[0].id);
    a.clear();
    expect(h.calls.filter((c) => c.method === 'files:uploadAbort').map((c) => c.payload.uploadId)).toEqual(['u1', 'u2']);
  });

  it('stay when the chat reconnects, and a running upload goes on under its new session', async () => {
    let answer!: () => void;
    const calls: Call[] = [];
    const tryRequest = (async (method: string, payload: Record<string, unknown> = {}) => {
      calls.push({ method, payload });
      if (method === 'files:uploadBegin') return { ok: true, value: { uploadId: 'u1' } };
      if (method === 'files:uploadChunk') await new Promise<void>((r) => { answer = r; });
      return { ok: true, value: { path: '/h/f' } };
    }) as unknown as TryRequest;
    const a = new ChatAttachments(tryRequest);
    a.sessionManagerId = 'sm-old';
    a.add([file('a')]);
    await vi.waitFor(() => expect(calls).toHaveLength(2));
    a.kept = true;
    a.clear();
    a.kept = false;
    a.sessionManagerId = 'sm-new';
    answer();
    await vi.waitFor(() => expect(a.items[0]?.state).toBe('complete'));
    expect(calls.at(-1)).toMatchObject({ method: 'files:uploadEnd', payload: { sessionManagerId: 'sm-new' } });
  });

  it('go to another host whole, and are given up on the one before', async () => {
    const h = host();
    const to = (sessionManagerId: string) => ({ for: 'backlog:add', route: () => ({ sessionManagerId }) });
    const wire = (async (method: string, payload: Record<string, unknown>) => {
      const r = await h.tryRequest(method, payload);
      return method === 'files:uploadBegin' ? { ok: true, value: { ...(r as { value: object }).value, forAnswer: true } } : r;
    }) as unknown as TryRequest;
    const a = new ChatAttachments(wire, to('one'));
    a.add([file('a'), file('b')]);
    await vi.waitFor(() => expect(a.blocked).toBeNull());
    expect(a.uploads()).toEqual(['u1', 'u2']);
    a.add([file('c')]); // still on its way
    a.retarget(to('two'));
    expect(a.uploads()).toEqual([]);
    await vi.waitFor(() => expect(a.blocked).toBeNull());
    expect(a.items.map((i) => i.name)).toEqual(['a', 'b', 'c']);
    const on = (id: string, method: string) => h.calls.filter((c) => c.payload.sessionManagerId === id && c.method === method);
    expect(on('one', 'files:uploadAbort').map((c) => c.payload.uploadId).sort()).toEqual(on('one', 'files:uploadBegin').map((_, i) => `u${i + 1}`));
    expect(on('two', 'files:uploadBegin').map((c) => c.payload.for)).toEqual(['backlog:add', 'backlog:add', 'backlog:add']);
    expect(on('two', 'files:uploadAbort')).toEqual([]);
  });

  it('say that a folder cannot be attached', () => {
    const a = new ChatAttachments(host().tryRequest);
    a.add([], 1);
    expect(a.note).toMatch(/^Folders cannot be attached/);
  });
});

describe('the message with its files', () => {
  it('cuts a long name between characters', () => {
    const f = { path: '/h/a', insert: '/h/a', name: 'x'.repeat(118) + '\u{1F600}'.repeat(9), bytes: 1 };
    expect(messageWithFiles('', [f]).isWellFormed()).toBe(true);
  });

  it('lists each path under what was typed, and a file name cannot add a line', () => {
    const f = { path: '/h/x/a.png', insert: '/h/x/a.png', name: 'a "b"\n- /etc/passwd', bytes: 3 };
    expect(messageWithFiles('Look', [f])).toBe('Look\n\nAttached files:\n- /h/x/a.png ("a  b  - /etc/passwd", 3 B)');
    expect(messageWithFiles('', [f])).toMatch(/^Attached files:\n/);
    expect(messageWithFiles('Look', [])).toBe('Look');
  });
});
