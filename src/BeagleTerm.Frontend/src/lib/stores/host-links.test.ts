import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, bus, tryRequest, managers } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(p: unknown) => void>>(),
  bus: { change: null as ((c: { status: string; reconnected: boolean }) => void) | null },
  tryRequest: vi.fn(),
  managers: new Map<string, { id: string; connectionKind: string; connectionKey?: string; state: string }>()
}));
vi.mock('./messages', () => ({
  on: (type: string, h: (p: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(h);
    return () => handlers.get(type)?.delete(h);
  },
  send: vi.fn(),
  onConnectionChange: (h: typeof bus.change) => { bus.change = h; return () => { bus.change = null; }; },
  discardQueued: vi.fn()
}));
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));
vi.mock('./session-manager.svelte', () => ({
  sessionManagerStore: {
    getSessionManager: (id: string) => managers.get(id),
    managersOn: (key: string) => [...managers.values()].filter((m) => (m.connectionKind === 'local' ? 'local' : m.connectionKey) === key)
  }
}));

import { hostLinks, hostKeyOfRoute, type HostLink } from './host-links.svelte';

const emit = (type: string, p: unknown) => handlers.get(type)?.forEach((h) => h(p));
const link = (connectionKey: string, epoch: number): HostLink => ({ sessionManagerId: `host:${connectionKey}`, connectionKey, epoch });
const answer = (...links: HostLink[]) => tryRequest.mockResolvedValue({ ok: true, value: { links } });
const settled = () => new Promise((r) => setTimeout(r, 0));

describe('host links', () => {
  const linked: string[] = [];
  const gone: string[] = [];
  let undo: Array<() => void> = [];

  beforeEach(async () => {
    managers.clear();
    tryRequest.mockReset();
    answer();
    hostLinks.reset();
    linked.length = gone.length = 0;
    undo = [hostLinks.onLinked((l) => linked.push(`${l.connectionKey}#${l.epoch}`)), hostLinks.onGone((key) => gone.push(key))];
    hostLinks.start();
    await settled();
  });
  afterEach(() => {
    hostLinks.stop();
    undo.forEach((u) => u());
  });

  it('tells a host once per connection, with no session manager on it', () => {
    emit('host:linked', link('local', 1));
    emit('host:linked', link('local', 1));
    emit('host:linked', link('local', 2));
    expect(linked).toEqual(['local#1', 'local#2']);
  });

  it('learns the hosts linked before the page loaded', async () => {
    hostLinks.stop();
    answer(link('local', 1), link('me@buildhost2:22', 2));
    hostLinks.start();
    await settled();
    expect(linked).toEqual(['local#1', 'me@buildhost2:22#2']);
  });

  it('tells every host again after the page lost the backend, and drops one that went meanwhile', async () => {
    emit('host:linked', link('local', 1));
    emit('host:linked', link('me@buildhost2:22', 2));
    linked.length = 0;
    answer(link('local', 1));
    bus.change!({ status: 'connected', reconnected: true });
    await settled();
    expect(linked).toEqual(['local#1']);
    expect(gone).toEqual(['me@buildhost2:22']);
  });

  it('asks again on the first connect when its first question was never answered', async () => {
    hostLinks.stop();
    hostLinks.reset();
    tryRequest.mockResolvedValue({ ok: false, error: { message: 'timeout' } });
    hostLinks.start();
    await settled();
    answer(link('local', 1));
    bus.change!({ status: 'connected', reconnected: false });
    await settled();
    expect(linked).toEqual(['local#1']);
  });

  it('a host is gone when neither its link nor a session manager is left, whichever goes last', () => {
    managers.set('sm1', { id: 'sm1', connectionKind: 'ssh', connectionKey: 'me@buildhost2:22', state: 'connected' });
    emit('host:linked', link('me@buildhost2:22', 1));
    emit('host:unlinked', link('me@buildhost2:22', 1));
    expect(gone).toEqual([]);
    emit('sm:disconnected', { sessionManagerId: 'sm1' });
    expect(gone).toEqual(['me@buildhost2:22']);

    emit('host:linked', link('me@buildhost2:22', 2));
    managers.clear();
    emit('sm:disconnected', { sessionManagerId: 'sm1' });
    expect(gone).toHaveLength(1);
    emit('host:unlinked', link('me@buildhost2:22', 2));
    expect(gone).toHaveLength(2);
  });

  it('routes to the link, else to a session there, connected first', () => {
    managers.set('sm1', { id: 'sm1', connectionKind: 'ssh', connectionKey: 'buildhost2', state: 'failed' });
    managers.set('sm2', { id: 'sm2', connectionKind: 'ssh', connectionKey: 'buildhost2', state: 'connected' });
    expect(hostLinks.routeTo('buildhost2')).toBe('sm2');
    emit('host:linked', link('buildhost2', 1));
    expect(hostLinks.routeTo('buildhost2')).toBe('host:buildhost2');
    expect(hostLinks.managerOn('buildhost2')).toBe('sm2');
    expect(hostLinks.routeTo('buildhost3')).toBeUndefined();
  });

  it('knows the host of a link\'s id and of a session manager\'s', () => {
    managers.set('sm1', { id: 'sm1', connectionKind: 'local', state: 'connected' });
    expect(hostKeyOfRoute('host:me@buildhost2:22')).toBe('me@buildhost2:22');
    expect(hostKeyOfRoute('sm1')).toBe('local');
    expect(hostKeyOfRoute('sm-unknown')).toBeUndefined();
  });
});
