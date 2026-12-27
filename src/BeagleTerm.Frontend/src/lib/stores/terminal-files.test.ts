import { describe, expect, it, vi } from 'vitest';

const handlers = vi.hoisted(() => new Map<string, Set<(payload: unknown) => void>>());
vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: (type: string, handler: (payload: unknown) => void) => {
    handlers.set(type, (handlers.get(type) ?? new Set()).add(handler));
    return () => {};
  },
  onConnectionChange: () => () => {}, discardQueued: () => {}
}));

import { createTerminalFiles, terminalFiles } from './terminal-files.svelte';
import type { TryRequest } from '$lib/utils/host-file-transfer';

function setUp() {
  const calls: { method: string; payload: Record<string, unknown> }[] = [];
  const host = { refuse: null as string | null, hold: null as Promise<void> | null };
  const notify = vi.fn();
  let end: (id: string) => void = () => {};
  let ids = 0;
  const tryRequest = (async (method: string, payload: Record<string, unknown> = {}) => {
    calls.push({ method, payload });
    if (method === 'files:uploadBegin') {
      if (payload.name === host.refuse) return { ok: false, error: { message: 'No room', code: 'backend', payload: { code: 'disk-full' } } };
      return { ok: true, value: { uploadId: `u${++ids}` } };
    }
    if (method === 'files:uploadChunk') await host.hold;
    if (method === 'files:uploadEnd') return { ok: true, value: { path: `/h/${payload.uploadId}`, insert: `'/h/${payload.uploadId}'` } };
    return { ok: true, value: {} };
  }) as unknown as TryRequest;
  const files = createTerminalFiles({ tryRequest, notify, onEnded: (ended) => { end = ended; } });
  const typed: string[] = [];
  /** Holds every slice until the returned function is called. */
  const holdSlices = () => {
    let arrive = () => {};
    host.hold = new Promise((resolve) => { arrive = resolve; });
    return () => arrive();
  };
  return { calls, host, notify, files, typed, holdSlices, type: (text: string) => { typed.push(text); }, end: (id: string) => end(id) };
}

const file = (name: string) => new File(['ab'], name);

describe('files on a terminal', () => {
  it("go to the terminal's host, and their paths are typed together, as the host types them", async () => {
    const t = setUp();
    t.files.shown('p1', t.type);
    t.files.attach('p1', () => 'sm-wsl', [file('a.pdf'), file('b.png')]);
    await vi.waitFor(() => expect(t.typed).toEqual(["'/h/u1' '/h/u2' "]));
    expect(t.calls.every((c) => c.payload.sessionManagerId === 'sm-wsl')).toBe(true);
    expect(t.files.of('p1').items).toEqual([]);
  });

  it('are typed once, when the terminal is drawn again, if they arrived while it was moved', async () => {
    const t = setUp();
    const arrive = t.holdSlices();
    const hide = t.files.shown('p1', t.type);
    t.files.attach('p1', () => 'sm', [file('a')]);
    hide();
    arrive();
    await vi.waitFor(() => expect(t.files.of('p1').items[0].state).toBe('complete'));
    expect(t.typed).toEqual([]);

    t.files.shown('p1', t.type)();
    t.files.shown('p1', t.type);
    expect(t.typed).toEqual(["'/h/u1' "]);
  });

  it('go on reaching the terminal that is drawn when the one before it goes later', async () => {
    const t = setUp();
    const hideOld = t.files.shown('p1', () => { throw new Error('gone'); });
    t.files.shown('p1', t.type);
    hideOld();
    t.files.attach('p1', () => 'sm', [file('a')]);
    await vi.waitFor(() => expect(t.typed).toHaveLength(1));
  });

  it('that were refused stay with the reason and Retry, and hold back no other', async () => {
    const t = setUp();
    t.host.refuse = 'big.iso';
    t.files.shown('p1', t.type);
    t.files.attach('p1', () => 'sm', [file('big.iso'), file('b')]);
    await vi.waitFor(() => expect(t.typed).toEqual(["'/h/u1' "]));
    const list = t.files.of('p1');
    expect(list.items).toMatchObject([{ name: 'big.iso', state: 'failed', error: 'No room' }]);
    t.host.refuse = null;
    list.retry(list.items[0].id);
    await vi.waitFor(() => expect(t.typed).toEqual(["'/h/u1' ", "'/h/u2' "]));
  });

  it('are given up when the program ends', async () => {
    const t = setUp();
    const arrive = t.holdSlices();
    t.files.shown('p1', t.type);
    t.files.attach('p1', () => 'sm', [file('a')]);
    await vi.waitFor(() => expect(t.calls.some((c) => c.method === 'files:uploadChunk')).toBe(true));
    t.end('p1');
    arrive();
    await vi.waitFor(() => expect(t.calls.at(-1)).toMatchObject({ method: 'files:uploadAbort', payload: { uploadId: 'u1' } }));
    expect(t.typed).toEqual([]);
  });

  it('are given up too when the first of them was an offered picture', async () => {
    const t = setUp();
    t.holdSlices();
    t.files.shown('p1', t.type);
    t.files.offer('p1', () => 'sm', [file('image.png')]);
    const list = t.files.of('p1');
    list.takeOffer();
    await vi.waitFor(() => expect(t.calls.some((c) => c.method === 'files:uploadChunk')).toBe(true));
    t.end('p1');
    expect(list.items).toEqual([]);
  });

  it.each([
    ['process:exited', { processId: 'p1' }],
    ['process:killed', { processId: 'p1' }],
    ['process:activity', { processId: 'p1', gone: true }],
    ['process:interrupted', { processIds: ['p0', 'p1'], reason: 'daemon-restarted' }]
  ])('are given up when %s tells of the end', (type, payload) => {
    terminalFiles.attach('p1', () => 'sm', [file('a')]);
    const list = terminalFiles.of('p1');
    expect(list.items).toHaveLength(1);
    for (const hear of handlers.get('process:activity')!) hear({ processId: 'p1', state: 'idle' });
    for (const hear of handlers.get('process:interrupted')!) hear({ processIds: ['p1'], reason: 'unverified' });
    expect(list.items).toHaveLength(1);
    for (const hear of handlers.get(type)!) hear(payload);
    expect(list.items).toEqual([]);
  });

  it('reach the terminal that is still drawn when a later view of it goes', async () => {
    const t = setUp();
    t.files.shown('p1', t.type);
    t.files.shown('p1', () => { throw new Error('gone'); })();
    t.files.attach('p1', () => 'sm', [file('a')]);
    await vi.waitFor(() => expect(t.typed).toHaveLength(1));
  });

  it('go on by the way that reaches the host now', async () => {
    const t = setUp();
    const arrive = t.holdSlices();
    t.files.shown('p1', t.type);
    let manager = 'sm-old';
    t.files.attach('p1', () => manager, [file('a')]);
    await vi.waitFor(() => expect(t.calls.some((c) => c.method === 'files:uploadChunk')).toBe(true));
    manager = 'sm-new';
    arrive();
    await vi.waitFor(() => expect(t.typed).toHaveLength(1));
    expect(t.calls.at(-1)).toMatchObject({ method: 'files:uploadEnd', payload: { sessionManagerId: 'sm-new' } });
  });

  it('are sent nowhere while the host of the terminal is not known, and folders are named', () => {
    const t = setUp();
    t.files.attach('p1', () => undefined, [file('a')], 1);
    expect(t.calls).toEqual([]);
    expect(t.notify).toHaveBeenCalledWith('Folders are not attached', expect.stringContaining('directory listing'));
    expect(t.notify).toHaveBeenCalledWith('Could not attach the file', expect.stringContaining('not connected'));
  });

  it('that lay beside a pasted text are offered, until the next paste', async () => {
    const t = setUp();
    t.files.shown('p1', t.type);
    t.files.offer('p1', () => 'sm', [file('image.png')]);
    expect(t.calls).toEqual([]);
    t.files.of('p1').takeOffer();
    await vi.waitFor(() => expect(t.typed).toHaveLength(1));
    t.files.offer('p1', () => 'sm', [file('image.png')]);
    t.files.offer('p1', () => 'sm', []);
    expect(t.files.of('p1').offered).toEqual([]);
  });
});
