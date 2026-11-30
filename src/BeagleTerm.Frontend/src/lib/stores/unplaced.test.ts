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
vi.mock('./desktop.svelte', () => ({ desktopStore: { desktops: [] } }));

const { unplacedStore } = await import('./unplaced.svelte');

const tick = () => new Promise((r) => setTimeout(r, 0));

describe('unplacedStore', () => {
  beforeEach(() => {
    asked.length = 0;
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
});
