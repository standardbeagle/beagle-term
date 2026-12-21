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
  hostKeyOfRoute: () => undefined,
  hostLinks: {
    onLinked: (h: typeof links.linked) => { links.linked = h; return () => {}; },
    onGone: (h: typeof links.gone) => { links.gone = h; return () => {}; }
  }
}));
const showToast = vi.fn();
vi.mock('./notifications.svelte', () => ({ notificationStore: { showToast: (...a: unknown[]) => showToast(...a) } }));

import { uiActionsStore } from './ui-actions.svelte';

const HOSTS: Record<string, string> = { 'sm-local': 'local', 'host:local': 'local', 'sm-wsl': 'wsl:Ubuntu' };
let now = 1_000;

const action = (id: string, over: Record<string, unknown> = {}) => ({
  id, title: id, targets: ['folder', 'palette'], when: 'any', command: ['true'], source: 'installed', ...over
});

beforeEach(() => {
  uiActionsStore.stop();
  uiActionsStore.reset();
  uiActionsStore.start();
  uiActionsStore.setDeps({ hostOf: (sm) => HOSTS[sm] ?? null, now: () => now });
  tryRequest.mockReset();
  tryRequest.mockResolvedValue({ ok: true, value: {} });
  showToast.mockReset();
  now = 1_000;
});

describe('ui actions store: the hosts\' lists', () => {
  it('lists a host when it links, and replaces its list whole on each change', async () => {
    tryRequest.mockResolvedValueOnce({ ok: true, value: { daemonInstanceId: 'd1', actions: [action('a'), action('b')] } });
    links.linked!({ sessionManagerId: 'host:local' });
    await Promise.resolve(); await Promise.resolve();
    expect(tryRequest).toHaveBeenCalledWith('action:list', { sessionManagerId: 'host:local' });
    expect(uiActionsStore.at({ sessionManagerId: 'sm-local', target: 'palette' }).map((a) => a.id)).toEqual(['a', 'b']);

    handlers.get('action:changed')!({ sessionManagerId: 'sm-local', daemonInstanceId: 'd1', actions: [action('c')] });
    expect(uiActionsStore.at({ sessionManagerId: 'host:local', target: 'palette' }).map((a) => a.id)).toEqual(['c']);
  });

  it('a daemon that restarted replaces the list, and a host that goes takes its actions with it', () => {
    const changed = handlers.get('action:changed')!;
    changed({ sessionManagerId: 'sm-local', daemonInstanceId: 'd1', actions: [action('old')] });
    changed({ sessionManagerId: 'sm-local', daemonInstanceId: 'd2', actions: [action('new')] });
    changed({ sessionManagerId: 'sm-wsl', daemonInstanceId: 'w1', actions: [action('w')] });
    expect(uiActionsStore.hosts['local']).toMatchObject({ daemonInstanceId: 'd2' });
    expect(uiActionsStore.at({ sessionManagerId: 'sm-local', target: 'palette' }).map((a) => a.id)).toEqual(['new']);
    links.gone!('local', 'host:local');
    expect(uiActionsStore.at({ sessionManagerId: 'sm-local', target: 'palette' })).toEqual([]);
    handlers.get('connection:stateChanged')!({ connectionKey: 'wsl:Ubuntu', state: 'disconnected' });
    expect(uiActionsStore.hosts).toEqual({});
  });

  it('treats an older daemon\'s `unsupported` as a host with no actions', async () => {
    handlers.get('action:changed')!({ sessionManagerId: 'sm-local', daemonInstanceId: 'd1', actions: [action('a')] });
    tryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'no', payload: { code: 'unsupported' } } });
    await uiActionsStore.refresh('sm-local');
    expect(uiActionsStore.hosts).toEqual({});
    // Nor is it asked about a folder.
    tryRequest.mockClear();
    await uiActionsStore.ensure({ sessionManagerId: 'sm-local', target: 'folder', path: '/src' });
    expect(tryRequest).not.toHaveBeenCalled();
  });

  it('offers only the actions naming the place', () => {
    handlers.get('action:changed')!({
      sessionManagerId: 'sm-local', daemonInstanceId: 'd1',
      actions: [action('f', { targets: ['folder'] }), action('h', { targets: ['host'] })]
    });
    expect(uiActionsStore.at({ sessionManagerId: 'sm-local', target: 'host' }).map((a) => a.id)).toEqual(['h']);
  });
});

describe('ui actions store: a folder\'s answer', () => {
  beforeEach(() => {
    handlers.get('action:changed')!({ sessionManagerId: 'sm-local', daemonInstanceId: 'd1', actions: [action('a'), action('b')] });
  });

  it('asks the host about the folder, and offers what it did not rule out once it answers', async () => {
    const place = { sessionManagerId: 'sm-local', target: 'folder' as const, path: '/src/app' };
    tryRequest.mockResolvedValueOnce({ ok: true, value: {
      daemonInstanceId: 'd1', actions: [action('a', { applicable: true }), action('b', { applicable: false, reason: 'not a repo' })]
    } });
    const asked = uiActionsStore.ensure(place);
    expect(uiActionsStore.at(place)).toEqual([]);
    await asked;
    expect(tryRequest).toHaveBeenCalledWith('action:list', { sessionManagerId: 'sm-local', target: 'folder', path: '/src/app' });
    expect(uiActionsStore.at(place).map((a) => a.id)).toEqual(['a']);
  });

  it('reuses a fresh answer, asks again once it is stale or the list changed', async () => {
    const place = { sessionManagerId: 'sm-local', target: 'folder' as const, path: '/src' };
    tryRequest.mockResolvedValue({ ok: true, value: { actions: [action('a', { applicable: true })] } });
    await uiActionsStore.ensure(place);
    await uiActionsStore.ensure(place);
    expect(tryRequest).toHaveBeenCalledTimes(1);
    now += 10_000;
    await uiActionsStore.ensure(place);
    expect(tryRequest).toHaveBeenCalledTimes(2);
    handlers.get('action:changed')!({ sessionManagerId: 'sm-local', daemonInstanceId: 'd1', actions: [action('a')] });
    expect(uiActionsStore.at(place)).toEqual([]);
    await uiActionsStore.ensure(place);
    expect(tryRequest).toHaveBeenCalledTimes(3);
  });

  it('does not ask a host known to have no action for the place, nor one not heard from', async () => {
    await uiActionsStore.ensure({ sessionManagerId: 'sm-local', target: 'worktree', path: '/src' });
    await uiActionsStore.ensure({ sessionManagerId: 'sm-wsl', target: 'folder', path: '/src' });
    expect(tryRequest).not.toHaveBeenCalled();
  });
});

describe('ui actions store: runs', () => {
  const a = { id: 'lint', title: 'Lint', targets: ['folder' as const], when: 'any', source: 'installed' as const };

  it('runs on the host with the facts of where it was chosen, and remembers the run', async () => {
    tryRequest.mockResolvedValueOnce({ ok: true, value: { runId: 'r1', processId: 'p9' } });
    expect(await uiActionsStore.run('sm-local', a, { path: '/src', desktopId: 'd' })).toBe('r1');
    expect(tryRequest).toHaveBeenCalledWith('action:run', { sessionManagerId: 'sm-local', id: 'lint', context: { path: '/src', desktopId: 'd' } });
    expect(uiActionsStore.runs).toEqual([{ runId: 'r1', processId: 'p9', startedAt: 1_000, ended: false }]);
  });

  it('shows a refusal as a toast naming the action', async () => {
    tryRequest.mockResolvedValueOnce({ ok: false, error: { message: 'The folder is not in a repository', payload: { code: 'not-applicable' } } });
    expect(await uiActionsStore.run('sm-local', a, {})).toBeNull();
    expect(showToast).toHaveBeenCalledWith('Could not run "Lint"', 'The folder is not in a repository', 'error');
  });

  it('shows a result once, and a failed run as an error; the run then ends', async () => {
    tryRequest.mockResolvedValueOnce({ ok: true, value: { runId: 'r1', processId: 'p9' } });
    await uiActionsStore.run('sm-local', a, {});
    const resulted = handlers.get('action:resulted')!;
    resulted({ run: { runId: 'r1', actionId: 'lint', title: 'Lint', state: 'running', result: { toast: '2 issues', tone: 'warn' } } });
    resulted({ run: { runId: 'r1', actionId: 'lint', title: 'Lint', state: 'failed', exitCode: 1, result: { toast: '2 issues', tone: 'warn' } } });
    expect(showToast.mock.calls).toEqual([
      ['Lint', '2 issues', 'warning'],
      ['"Lint" failed', 'It exited with code 1.', 'error']
    ]);
    expect(uiActionsStore.runs[0].ended).toBe(true);
  });
});
