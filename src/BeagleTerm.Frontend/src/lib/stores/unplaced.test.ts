import { describe, it, expect, vi, beforeEach } from 'vitest';

// The Unplaced list asks again when a daemon says something changed, never only on its poll.
const handlers = new Map<string, (p: unknown) => void>();
const asked: unknown[] = [];
let answer: () => Promise<unknown> = async () => ({ ok: true, value: { status: 'ok', processes: [] } });

vi.mock('./messages', () => ({
  on: (type: string, h: (p: unknown) => void) => {
    handlers.set(type, h);
    return () => handlers.delete(type);
  },
  send: vi.fn(),
  onConnectionChange: () => () => {},
  discardQueued: vi.fn(),
}));
vi.mock('./rpc', () => ({
  tryRequest: (type: string, payload: unknown) => {
    asked.push({ type, payload });
    return answer();
  },
}));
vi.mock('./host-desktops.svelte', () => ({ connectedHosts: () => [], hostDesktopsStore: { listings: {} } }));
vi.mock('./session-manager.svelte', () => ({ sessionManagerStore: { sessionManagers: new Map() } }));
vi.mock('./connection.svelte', () => ({ connectionStore: { getConnectionState: () => undefined } }));
const links = vi.hoisted(() => ({ all: [] as unknown[] }));
vi.mock('./host-links.svelte', () => ({ hostLinks: links }));
const inline = vi.hoisted(() => ({ ids: [] as string[] }));
vi.mock('./desktop.svelte', () => ({ desktopStore: { desktops: [], inlineTerminalIds: () => inline.ids } }));

const { unplacedStore } = await import('./unplaced.svelte');

const tick = () => new Promise((r) => setTimeout(r, 0));

describe('unplacedStore', () => {
  beforeEach(() => {
    asked.length = 0;
    inline.ids = [];
    links.all = [];
    unplacedStore.reset();
    answer = async () => ({ ok: true, value: { status: 'ok', processes: [] } });
  });

  it('asks again when a daemon says the list changed, and stops listening when stopped', async () => {
    const stop = unplacedStore.start();
    await tick();
    expect(asked).toHaveLength(1);

    answer = async () => ({ ok: true, value: { status: 'ok', processes: [{ processId: 'p9', command: 'make' }] } });
    handlers.get('process:unplacedChanged')!({ host: null });
    await tick();
    expect(asked).toHaveLength(2);
    expect(unplacedStore.count).toBe(1);

    stop();
    expect(handlers.has('process:unplacedChanged')).toBe(false);
  });

  it('a refresh asked for while one runs waits for an answer asked after it: the running one may be from before', async () => {
    const replies: Array<(processes: unknown[]) => void> = [];
    answer = () => new Promise((r) => { replies.push((processes) => r({ ok: true, value: { status: 'ok', processes } })); });
    const first = unplacedStore.refresh();
    let settled = false;
    const pressed = unplacedStore.refresh().then(() => { settled = true; });
    replies[0]([]);
    await first;
    await tick();
    expect(asked).toHaveLength(2);
    expect(settled).toBe(false);
    replies[1]([{ processId: 'new', command: 'claude' }]);
    await pressed;
    expect(unplacedStore.count).toBe(1);
  });

  it('asks a host the window is connected to without a tab there, and this computer once', async () => {
    links.all = [{ connectionKey: 'local', uri: null }, { connectionKey: 'u@box:22', uri: 'workspace://u@box:22', hostLabel: 'box' }];
    answer = async () => ({ ok: true, value: { status: 'ok', processes: [{ processId: 'p9', command: 'claude' }] } });
    await unplacedStore.refresh();
    expect(asked.map((a) => (a as { payload: { host: string | null } }).payload.host)).toEqual([null, 'workspace://u@box:22']);
    expect(unplacedStore.hosts.map((h) => [h.key, h.label])).toEqual([['local', null], ['u@box:22', 'box']]);
  });

  it('keeps which daemon answered with the host', async () => {
    answer = async () => ({ ok: true, value: { status: 'ok', daemonInstanceId: 'd-1', processes: [{ processId: 'p9', command: 'make' }] } });
    await unplacedStore.refresh();
    expect(unplacedStore.hosts[0].daemonInstanceId).toBe('d-1');
  });

  it('a change during a refresh runs one more refresh after it, not a joined one', async () => {
    let release!: () => void;
    answer = () => new Promise((r) => { release = () => r({ ok: true, value: { status: 'ok', processes: [] } }); });
    const stop = unplacedStore.start();
    await tick();
    expect(asked).toHaveLength(1);

    handlers.get('process:unplacedChanged')!({});
    handlers.get('process:unplacedChanged')!({});   // a burst is one more ask, not two
    answer = async () => ({ ok: true, value: { status: 'ok', processes: [] } });
    release();
    await tick();
    await tick();
    expect(asked).toHaveLength(2);
    stop();
  });

  it('reads an ask the user put away as an idle terminal, and one he did not as waiting', async () => {
    const waiting = { command: 'sh', state: 'needs-input' };
    answer = async () => ({ ok: true, value: { status: 'ok', processes: [
      { ...waiting, processId: 'cleared', attention: { ask: 5, cleared: true, ignored: false } },
      { ...waiting, processId: 'ignored', attention: { ask: 6, cleared: false, ignored: true } },
      { ...waiting, processId: 'asks', attention: { ask: 7, cleared: false, ignored: false } },
      { ...waiting, processId: 'older-daemon' },
    ] } });
    await unplacedStore.refresh();
    const waits = unplacedStore.hosts[0].processes.filter((p) => p.state === 'needs-input').map((p) => p.processId);
    expect(waits).toEqual(['asks', 'older-daemon']);
  });

  it('counts the terminals this window shows in blocks as placed: a tile put back into the main panel is never "unplaced"', async () => {
    // mergeTile removes the tile's row at once; the block's attachment row follows its attach. The
    // daemon cannot see the block in between, so the window names it, or the Background column
    // appeared (and went) every time a terminal went back into the CLI flow.
    inline.ids = ['d-merged'];
    const stop = unplacedStore.start();
    await tick();
    const ask = asked[0] as { payload: { placed: string[] } };
    expect(ask.payload.placed).toContain('d-merged');
    stop();
  });
});
