import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers } = vi.hoisted(() => ({ handlers: new Map<string, (p: unknown) => void>() }));
vi.mock('./messages', () => ({
  send: vi.fn(),
  on: (type: string, h: (p: unknown) => void) => { handlers.set(type, h); return () => handlers.delete(type); },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
const tryRequest = vi.fn();
vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));
const links = vi.hoisted(() => ({
  linked: null as ((l: { sessionManagerId: string }) => void) | null,
  gone: null as ((hostKey: string, routeId: string) => void) | null
}));
vi.mock('./host-links.svelte', () => ({
  hostLinks: {
    onLinked: (h: typeof links.linked) => { links.linked = h; return () => {}; },
    onGone: (h: typeof links.gone) => { links.gone = h; return () => {}; }
  }
}));

import { statusItemsStore } from './status-items.svelte';
import type { StatusCommandSetting } from '$lib/utils/status-items';

const HOSTS: Record<string, { key: string; label: string }> = {
  'sm-local': { key: 'local', label: 'This PC' },
  'sm-local-2': { key: 'local', label: 'This PC' },
  'sm-wsl': { key: 'wsl:Ubuntu', label: 'Ubuntu' }
};
let connected = ['sm-local', 'sm-local-2', 'sm-wsl'];
let configured: StatusCommandSetting[] | null = [];

const item = (id: string, text: string, over: Record<string, unknown> = {}) => ({ id, source: 'pushed', key: id, text, clickAction: 'focus', ...over });

beforeEach(() => {
  statusItemsStore.stop();
  statusItemsStore.reset();
  statusItemsStore.start();
  tryRequest.mockReset();
  tryRequest.mockResolvedValue({ ok: true, value: {} });
  connected = ['sm-local', 'sm-local-2', 'sm-wsl'];
  configured = [];
  statusItemsStore.setDeps({
    hostOf: (sm) => HOSTS[sm] ?? null,
    connectedHosts: () => connected,
    configured: () => configured
  });
});

describe('status items store', () => {
  it('keeps one copy of a host\'s list however many tabs hear it, and replaces it whole', () => {
    const changed = handlers.get('status:changed')!;
    changed({ sessionManagerId: 'sm-local', daemonInstanceId: 'd-local', items: [item('a', '1'), item('b', '2')] });
    changed({ sessionManagerId: 'sm-local-2', daemonInstanceId: 'd-local', items: [item('a', '1')] });
    expect(statusItemsStore.items.map((i) => i.text)).toEqual(['1']);
    expect(statusItemsStore.items[0]).toMatchObject({ hostKey: 'local', hostLabel: 'This PC', sessionManagerId: 'sm-local', uid: 'd-local:a' });
    expect(statusItemsStore.manyHosts).toBe(false);
  });

  it('lists this computer first and says when items come from several hosts', () => {
    const changed = handlers.get('status:changed')!;
    changed({ sessionManagerId: 'sm-wsl', daemonInstanceId: 'd-wsl', items: [item('w', 'wsl')] });
    changed({ sessionManagerId: 'sm-local', daemonInstanceId: 'd-local', items: [item('l', 'local')] });
    expect(statusItemsStore.items.map((i) => i.text)).toEqual(['local', 'wsl']);
    expect(statusItemsStore.manyHosts).toBe(true);
  });

  it('forgets a host when the last tab through it is gone, or its link drops', () => {
    const changed = handlers.get('status:changed')!;
    changed({ sessionManagerId: 'sm-local', daemonInstanceId: 'd-local', items: [item('l', 'local')] });
    changed({ sessionManagerId: 'sm-local-2', daemonInstanceId: 'd-local', items: [item('l', 'local')] });
    changed({ sessionManagerId: 'sm-wsl', daemonInstanceId: 'd-wsl', items: [item('w', 'wsl')] });
    links.gone!('local', 'sm-local');
    expect(statusItemsStore.items).toHaveLength(2);
    links.gone!('local', 'sm-local-2');
    expect(statusItemsStore.items.map((i) => i.text)).toEqual(['wsl']);
    handlers.get('connection:stateChanged')!({ connectionKey: 'wsl:Ubuntu', state: 'disconnected' });
    expect(statusItemsStore.items).toEqual([]);
  });

  it('drops the items of a daemon that was replaced while the link stayed up', () => {
    const changed = handlers.get('status:changed')!;
    changed({ sessionManagerId: 'sm-wsl', daemonInstanceId: 'd-wsl', items: [item('w', 'wsl')] });
    changed({ sessionManagerId: 'sm-local', daemonInstanceId: 'd-old', items: [item('ai', '20% used')] });
    changed({ sessionManagerId: 'sm-local-2', daemonInstanceId: 'd-old', items: [item('ai', '20% used')] });
    // An upgrade: the new daemon is heard on one of the host's routes, and nothing said the old one went.
    changed({ sessionManagerId: 'sm-local', daemonInstanceId: 'd-new', items: [item('ai', '36% used')] });
    expect(statusItemsStore.items.map((i) => i.text)).toEqual(['36% used', 'wsl']);
  });

  it('on connect, lists the host and tells it the commands configured for it', async () => {
    configured = [
      { id: 'cmd-a', label: 'AI', command: 'ai-usage', host: 'local', intervalSeconds: 30 },
      { id: 'cmd-b', label: 'Up', command: 'uptime', host: 'wsl:Ubuntu', intervalSeconds: null }
    ];
    tryRequest.mockImplementation(async (method: string) =>
      method === 'status:list' ? { ok: true, value: { daemonInstanceId: 'd-wsl', items: [item('w', 'wsl')] } } : { ok: true, value: {} });
    links.linked!({ sessionManagerId: 'sm-wsl' });
    await vi.waitFor(() => expect(statusItemsStore.items).toHaveLength(1));
    expect(tryRequest).toHaveBeenCalledWith('status:list', { sessionManagerId: 'sm-wsl' });
    expect(tryRequest).toHaveBeenCalledWith('status:configure', {
      sessionManagerId: 'sm-wsl', items: [{ id: 'cmd-b', label: 'Up', command: 'uptime', intervalSeconds: null }]
    });
  });

  it('while the configured commands are not known, tells no host anything: "none" would end them', () => {
    configured = null;
    statusItemsStore.configureAll();
    links.linked!({ sessionManagerId: 'sm-wsl' });
    expect(tryRequest.mock.calls.filter((c) => c[0] === 'status:configure')).toEqual([]);
  });

  it('after a Settings change, tells every connected host its set once — including a host that now has none', () => {
    configured = [{ id: 'cmd-a', label: 'AI', command: 'ai-usage', host: 'local', intervalSeconds: 30 }];
    statusItemsStore.configureAll();
    const calls = tryRequest.mock.calls.filter((c) => c[0] === 'status:configure');
    expect(calls).toHaveLength(2);
    expect(calls.map((c) => c[1].sessionManagerId)).toEqual(['sm-local', 'sm-wsl']);
    expect(calls[1][1].items).toEqual([]);
  });

  it('a click on a configured item asks its host to run it again', async () => {
    handlers.get('status:changed')!({ sessionManagerId: 'sm-wsl', daemonInstanceId: 'd-wsl',
      items: [item('c:up', 'up 3 days', { source: 'configured', clickAction: 'rerun' })] });
    await statusItemsStore.rerun(statusItemsStore.items[0]);
    expect(tryRequest).toHaveBeenCalledWith('status:run', { sessionManagerId: 'sm-wsl', id: 'c:up' });
  });
});
