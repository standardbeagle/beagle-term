import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend, connectionListeners } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  connectionListeners: new Set<(change: unknown) => void>()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => {
      handlers.get(type)?.delete(handler);
    };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn((handler: (change: unknown) => void) => {
    connectionListeners.add(handler);
    return () => connectionListeners.delete(handler);
  })
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { widgetPanelStore, isPersistablePanelKind } from './widget-panels.svelte';
import { repoLabel } from './widget-panel-kinds.svelte';
import { gitResultEvent, createGitClient, GIT_DISCONNECTED } from './git';
import { nextRead } from '$lib/utils/read-order';

const DESKTOP = 'desktop-1';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

/** The payload of the most recent send of `method`. */
function lastSent(method: string): Record<string, unknown> {
  const call = mockSend.mock.calls.findLast(([type]) => type === method);
  return call![1] as Record<string, unknown>;
}

beforeEach(() => {
  mockSend.mockClear();
  widgetPanelStore.reset();
});

afterEach(() => {
  vi.useRealTimers();
});

describe('repoLabel', () => {
  it('names a panel by its last path segment, on either separator', () => {
    expect(repoLabel('/home/jdoe/api')).toBe('api');
    expect(repoLabel('C:\\src\\web')).toBe('web');
    expect(repoLabel('/home/jdoe/api/')).toBe('api');
    expect(repoLabel('api')).toBe('api');
  });
});

/**
 * A panel is bound to the repository it was spawned from and stays there. The alternative —
 * following the session's current cwd — makes an open panel silently change repository after a
 * `cd` while still showing the old title.
 */
describe('panel identity', () => {
  it('refreshes in place when the same repo reports again', () => {
    const target = { sessionManagerId: 'sm-1', repoPath: '/home/jdoe/api' };
    const first = widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitStatus', target, { Branch: 'main' });
    const again = widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitStatus', { ...target }, { Branch: 'dev' });

    expect(again.id).toBe(first.id);
    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(1);
    expect(first.data.Branch).toBe('dev');
  });

  it('spawns a second panel after a cd, rather than re-pointing the first', () => {
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitStatus',
      { sessionManagerId: 'sm-1', repoPath: '/home/jdoe/api' }, { Branch: 'main' });
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitStatus',
      { sessionManagerId: 'sm-1', repoPath: '/home/jdoe/web' }, { Branch: 'dev' });

    const panels = widgetPanelStore.panelsFor(DESKTOP);
    expect(panels).toHaveLength(2);
    expect(panels.map((p) => p.target.repoPath)).toEqual(['/home/jdoe/api', '/home/jdoe/web']);
    expect(panels[0].data.Branch).toBe('main');
  });

  it('keeps same-path repos on different hosts apart', () => {
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitStatus',
      { sessionManagerId: 'sm-local', repoPath: '/src/app' }, {});
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitStatus',
      { sessionManagerId: 'sm-wsl', repoPath: '/src/app' }, {});

    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(2);
  });

  it('keeps different widget kinds on the same repo apart', () => {
    const target = { sessionManagerId: 'sm-1', repoPath: '/src/app' };
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitStatus', target, {});
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitDag', target, {});
    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(2);
  });

  it('scopes panels to their desktop', () => {
    const target = { sessionManagerId: 'sm-1', repoPath: '/src/app' };
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitStatus', target, {});
    widgetPanelStore.spawnOrRefresh('desktop-2', 'gitStatus', target, {});

    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(1);
    expect(widgetPanelStore.panelsFor('desktop-2')).toHaveLength(1);
    expect(widgetPanelStore.panelsFor(null)).toEqual([]);
  });
});

/**
 * Disconnect and Close are separate controls answering different questions. Folding them together
 * would mean the only way to stop a panel querying a repository is to lose the view of it.
 */
describe('disconnect is not close', () => {
  function spawn() {
    return widgetPanelStore.spawnOrRefresh(
      DESKTOP,
      'gitStatus',
      { sessionManagerId: 'sm-1', repoPath: '/src/app' },
      { Branch: 'main' }
    );
  }

  it('keeps the panel and its data when disconnected', () => {
    const panel = spawn();
    widgetPanelStore.disconnect(DESKTOP, panel.id);

    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(1);
    expect(panel.connected).toBe(false);
    expect(panel.data.Branch).toBe('main');
    expect(panel.client.connected).toBe(false);
  });

  it('does not overwrite frozen contents, but records that they went stale', () => {
    const panel = spawn();
    widgetPanelStore.disconnect(DESKTOP, panel.id);

    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitStatus',
      { sessionManagerId: 'sm-1', repoPath: '/src/app' }, { Branch: 'feature' });

    expect(panel.data.Branch).toBe('main');
    expect(panel.stale).toBe(true);
    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(1);
  });

  it('resumes against the same repository on reconnect', () => {
    const panel = spawn();
    widgetPanelStore.disconnect(DESKTOP, panel.id);
    widgetPanelStore.reconnect(DESKTOP, panel.id);

    expect(panel.connected).toBe(true);
    expect(panel.client.connected).toBe(true);
    expect(panel.target.repoPath).toBe('/src/app');

    widgetPanelStore.applyData(DESKTOP, panel.id, { Branch: 'feature' });
    expect(panel.data.Branch).toBe('feature');
    expect(panel.stale).toBe(false);
  });

  it('removes the panel on close', () => {
    const panel = spawn();
    widgetPanelStore.close(DESKTOP, panel.id);

    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(0);
    // A closed panel's client is permanently released, so a late reply cannot resurrect it.
    expect(panel.client.connected).toBe(false);
    panel.client.connect();
    expect(panel.client.connected).toBe(false);
  });
});

describe('git client', () => {
  it('stamps every call with the panel session and repository', async () => {
    const client = createGitClient({ sessionManagerId: 'sm-1', repoPath: '/src/app' });
    const call = client.call('git:statusRefresh');

    const sent = lastSent('git:statusRefresh');
    expect(sent.sessionId).toBe('sm-1');
    expect(sent.cwd).toBe('/src/app');
    expect(sent.correlationId).toBeTruthy();

    emit('git:statusRefresh:result', { correlationId: sent.correlationId, Branch: 'main' });
    await expect(call).resolves.toMatchObject({ ok: true });
  });

  it('short-circuits while disconnected instead of reaching the wire', async () => {
    const client = createGitClient({ sessionManagerId: 'sm-1', repoPath: '/src/app' });
    client.disconnect();

    const outcome = await client.call('git:statusRefresh');
    expect(outcome.ok).toBe(false);
    expect((outcome as { error: Error }).error.message).toBe(GIT_DISCONNECTED);
    expect(mockSend).not.toHaveBeenCalled();
  });

  it('settles an in-flight call when the panel is frozen mid-request', async () => {
    const client = createGitClient({ sessionManagerId: 'sm-1', repoPath: '/src/app' });
    const call = client.call('git:log', { count: 15 });
    client.disconnect();

    const outcome = await call;
    expect(outcome.ok).toBe(false);
    expect((outcome as { error: { code: string } }).error.code).toBe('aborted');
  });

  /** Mirrors `GitMessageHandler.ResultEvent` — the two historical exceptions included. */
  it('derives reply event names, exceptions and all', () => {
    expect(gitResultEvent('git:statusRefresh')).toBe('git:statusRefresh:result');
    expect(gitResultEvent('git:commitDetail')).toBe('git:commitDetailData');
    expect(gitResultEvent('git:bisect:good')).toBe('git:bisect:result');
    expect(gitResultEvent('git:bisect:start')).toBe('git:bisect:result');
  });

  it('does not deliver one repository reply to another panel', async () => {
    const api = createGitClient({ sessionManagerId: 'sm-1', repoPath: '/src/api' });
    const web = createGitClient({ sessionManagerId: 'sm-1', repoPath: '/src/web' });

    const apiCall = api.call<{ Branch?: string }>('git:statusRefresh');
    const apiId = lastSent('git:statusRefresh').correlationId;
    const webCall = web.call<{ Branch?: string }>('git:statusRefresh');
    const webId = lastSent('git:statusRefresh').correlationId;
    expect(apiId).not.toBe(webId);

    emit('git:statusRefresh:result', { correlationId: webId, Branch: 'web-branch' });
    const webOutcome = await webCall;
    expect((webOutcome as { value: { Branch: string } }).value.Branch).toBe('web-branch');

    emit('git:statusRefresh:result', { correlationId: apiId, Branch: 'api-branch' });
    const apiOutcome = await apiCall;
    expect((apiOutcome as { value: { Branch: string } }).value.Branch).toBe('api-branch');
  });
});

/**
 * Panels are persisted through the server-owned layout as desktop attachments. What is stored is
 * the BINDING, never the contents: a panel's data is a snapshot of a repository that will have
 * moved on, so it is re-derived on restore.
 */
describe('persistence', () => {
  function spawn(repoPath = '/src/app', owner: string | null = 'proc-1') {
    return widgetPanelStore.spawnOrRefresh(
      DESKTOP,
      'gitStatus',
      { sessionManagerId: 'sm-1', repoPath },
      { Branch: 'main' },
      owner
    );
  }

  it('records the binding, and the owning PROCESS rather than the session', () => {
    const panel = spawn();

    const call = mockSend.mock.calls.find(([type]) => type === 'desktop:recordAttachment');
    expect(call).toBeDefined();
    const payload = call![1] as Record<string, unknown>;
    expect(payload.id).toBe(panel.id);
    expect(payload.kind).toBe('widget');
    // A session manager id is minted per connect and means nothing after a restart.
    expect(payload.ownerProcessId).toBe('proc-1');
    expect(payload.payload).toEqual({
      widgetKind: 'gitStatus',
      repoPath: '/src/app',
      connected: true
    });
    // The contents are not stored.
    expect(JSON.stringify(payload)).not.toContain('Branch');
  });

  it('persists the frozen state, so Disconnect survives a restart', () => {
    const panel = spawn();
    mockSend.mockClear();

    widgetPanelStore.disconnect(DESKTOP, panel.id);

    const call = mockSend.mock.calls.findLast(([type]) => type === 'desktop:recordAttachment');
    expect((call![1] as { payload: { connected: boolean } }).payload.connected).toBe(false);
  });

  it('forgets the attachment on close, but not on teardown', () => {
    const panel = spawn();
    mockSend.mockClear();

    widgetPanelStore.close(DESKTOP, panel.id);
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: panel.id });

    // reset() is a reload tearing the store down. It must not be able to erase the layout.
    const other = spawn('/src/other');
    mockSend.mockClear();
    widgetPanelStore.reset();
    expect(mockSend.mock.calls.filter(([t]) => t === 'desktop:forgetAttachment')).toHaveLength(0);
    expect(other.id).toBeTruthy();
  });

  /**
   * A panel that cannot re-derive its own contents would come back permanently blank, which is
   * worse than not restoring it. A blame panel whose object named no file has nothing to re-ask.
   */
  it('does not persist a panel that cannot refresh itself', () => {
    mockSend.mockClear();
    widgetPanelStore.spawnOrRefresh(
      DESKTOP, 'gitBlame', { sessionManagerId: 'sm-1', repoPath: '/src/app' }, {}, 'proc-1'
    );
    expect(mockSend.mock.calls.filter(([t]) => t === 'desktop:recordAttachment')).toHaveLength(0);
    expect(isPersistablePanelKind('gitStatus')).toBe(true);
    expect(isPersistablePanelKind('gitDag')).toBe(true);
    expect(isPersistablePanelKind('testResult' as never)).toBe(false);
  });

  it('persists a DAG or blame panel with the arguments its command ran with', () => {
    mockSend.mockClear();
    const target = { sessionManagerId: 'sm-1', repoPath: '/src/app' };
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitDag', target, { Nodes: [], Count: 30, All: true }, 'proc-1');
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitBlame', target, { Path: 'src/a.ts', Lines: [], StartLine: 10, EndLine: 20 }, 'proc-1');
    const payloads = mockSend.mock.calls
      .filter(([t]) => t === 'desktop:recordAttachment')
      .map(([, p]) => (p as { payload: Record<string, unknown> }).payload);
    expect(payloads).toEqual([
      expect.objectContaining({ widgetKind: 'gitDag', args: { count: 30, all: true } }),
      expect.objectContaining({ widgetKind: 'gitBlame', args: { path: 'src/a.ts', startLine: 10, endLine: 20 } }),
    ]);
  });

  it('re-persists when the same repo\'s blame panel is refreshed onto another file', () => {
    const target = { sessionManagerId: 'sm-1', repoPath: '/src/app' };
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitBlame', target, { Path: 'a.ts', Lines: [] }, 'proc-1');
    mockSend.mockClear();
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitBlame', target, { Path: 'b.ts', Lines: [] }, 'proc-1');
    const call = mockSend.mock.calls.find(([t]) => t === 'desktop:recordAttachment');
    expect((call![1] as { payload: { args: unknown } }).payload.args).toEqual({ path: 'b.ts' });
  });
});

describe('restore', () => {
  const attachment = (over: Record<string, unknown> = {}) => ({
    id: 'panel-1',
    kind: 'widget',
    ownerProcessId: 'proc-1',
    payload: { widgetKind: 'gitStatus', repoPath: '/src/app', connected: true },
    ...over
  });

  it('rebuilds the panel and refills it from the repository', async () => {
    widgetPanelStore.restore(DESKTOP, [attachment()], () => 'sm-new');

    const panel = widgetPanelStore.panelsFor(DESKTOP)[0];
    expect(panel.id).toBe('panel-1');
    expect(panel.target).toEqual({ sessionManagerId: 'sm-new', repoPath: '/src/app' });
    expect(panel.connected).toBe(true);
    // Contents were not restored — they are fetched.
    expect(panel.data).toEqual({});

    const sent = lastSent('git:statusRefresh');
    expect(sent.cwd).toBe('/src/app');
    expect(sent.sessionId).toBe('sm-new');

    emit('git:statusRefresh:result', {
      correlationId: sent.correlationId,
      branch: 'main',
      staged: [],
      unstaged: [],
      untracked: []
    });
    await Promise.resolve();
    await Promise.resolve();
    // Normalised into the shape the widget reads, not the RPC shape.
    expect(panel.data.Branch).toBe('main');
  });

  it('comes back frozen when it was frozen', () => {
    widgetPanelStore.restore(
      DESKTOP,
      [attachment({ payload: { widgetKind: 'gitStatus', repoPath: '/src/app', connected: false } })],
      () => 'sm-new'
    );
    const panel = widgetPanelStore.panelsFor(DESKTOP)[0];
    expect(panel.connected).toBe(false);
    expect(mockSend.mock.calls.filter(([t]) => t === 'git:statusRefresh')).toHaveLength(0);
  });

  it('records a failed refill on the panel, and Reconnect retries it without a Disconnect first', async () => {
    widgetPanelStore.restore(DESKTOP, [attachment()], () => 'sm-new');
    const panel = widgetPanelStore.panelsFor(DESKTOP)[0];
    expect(panel.loadError).toBeNull();

    emit('git:statusRefresh:result', {
      correlationId: lastSent('git:statusRefresh').correlationId,
      error: 'not a git repository'
    });
    await Promise.resolve();
    await Promise.resolve();

    // Kept, still connected, and saying why it is empty — not a silent blank panel.
    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(1);
    expect(panel.connected).toBe(true);
    expect(panel.loadError).toBe('not a git repository');

    const before = mockSend.mock.calls.filter(([t]) => t === 'git:statusRefresh').length;
    widgetPanelStore.reconnect(DESKTOP, panel.id);
    const retries = mockSend.mock.calls.filter(([t]) => t === 'git:statusRefresh');
    expect(retries).toHaveLength(before + 1);

    emit('git:statusRefresh:result', {
      correlationId: lastSent('git:statusRefresh').correlationId,
      branch: 'main',
      staged: [],
      unstaged: [],
      untracked: []
    });
    await Promise.resolve();
    await Promise.resolve();
    expect(panel.data.Branch).toBe('main');
    expect(panel.loadError).toBeNull();
  });

  it('does not report a refill the user cut short by disconnecting as a load error', async () => {
    widgetPanelStore.restore(DESKTOP, [attachment()], () => 'sm-new');
    const panel = widgetPanelStore.panelsFor(DESKTOP)[0];

    widgetPanelStore.disconnect(DESKTOP, panel.id);
    await Promise.resolve();
    await Promise.resolve();

    expect(panel.connected).toBe(false);
    expect(panel.loadError).toBeNull();
  });

  it('leaves a healthy connected panel alone on reconnect', () => {
    widgetPanelStore.restore(DESKTOP, [attachment()], () => 'sm-new');
    const panel = widgetPanelStore.panelsFor(DESKTOP)[0];
    const before = mockSend.mock.calls.filter(([t]) => t === 'git:statusRefresh').length;

    widgetPanelStore.reconnect(DESKTOP, panel.id);

    expect(mockSend.mock.calls.filter(([t]) => t === 'git:statusRefresh')).toHaveLength(before);
  });

  /**
   * A binding we cannot resolve right now is not proof the repository is gone. Deleting layout
   * state on a failed restore is what eroded desktops to nothing before.
   */
  it('keeps a panel whose session has not connected yet, frozen, then adopts and thaws it', async () => {
    widgetPanelStore.restore(DESKTOP, [attachment()], () => undefined);

    const panel = widgetPanelStore.panelsFor(DESKTOP)[0];
    expect(panel.connected).toBe(false);
    expect(panel.wantsConnection).toBe(true);
    expect(panel.target.sessionManagerId).toBe('');
    expect(mockSend.mock.calls.filter(([t]) => t === 'desktop:forgetAttachment')).toHaveLength(0);
    // Nothing is sent to a session that does not exist.
    expect(mockSend.mock.calls.filter(([t]) => t === 'git:statusRefresh')).toHaveLength(0);

    mockSend.mockClear();
    widgetPanelStore.bindSession(DESKTOP, 'proc-1', 'sm-late');
    expect(panel.target.sessionManagerId).toBe('sm-late');
    // Thawed: it was frozen only because we could not resolve it, and the user never asked for
    // it to be frozen (the payload said connected). Every restored panel used to come back
    // frozen here — and then be PERSISTED frozen, so it stayed that way on every reload after.
    expect(panel.connected).toBe(true);
    expect(lastSent('git:statusRefresh').sessionId).toBe('sm-late');
    expect((lastSent('desktop:recordAttachment').payload as { connected: boolean }).connected).toBe(true);
  });

  /**
   * A restored panel whose owner never resolved is frozen at `sessionManagerId: ''` forever —
   * nothing about a NEW spawn (a fresh `git status` run with its own live session) matches it by
   * `sameGitTarget`, since that compares session ids too. Before this, that spawn created a
   * second panel for the same repository instead of thawing the one already there.
   */
  it('adopts a frozen unowned panel from a later spawnOrRefresh instead of duplicating it', () => {
    widgetPanelStore.restore(DESKTOP, [attachment({ ownerProcessId: null })], () => undefined);
    const frozen = widgetPanelStore.panelsFor(DESKTOP)[0];
    expect(frozen.target.sessionManagerId).toBe('');
    mockSend.mockClear();

    const adopted = widgetPanelStore.spawnOrRefresh(
      DESKTOP, 'gitStatus', { sessionManagerId: 'sm-fresh', repoPath: '/src/app' },
      { Branch: 'main' }, 'proc-2'
    );

    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(1);
    expect(adopted.id).toBe(frozen.id);
    expect(adopted.ownerProcessId).toBe('proc-2');
    expect(adopted.target.sessionManagerId).toBe('sm-fresh');
    expect(adopted.connected).toBe(true);
    expect(adopted.data.Branch).toBe('main');
    expect((lastSent('desktop:recordAttachment').payload as { connected: boolean }).connected).toBe(true);
  });

  /**
   * A panel whose owner has simply not reconnected yet also sits at sessionManagerId ''. A spawn
   * from a DIFFERENT process (or another host whose repoPath string happens to match — ~/app on
   * WSL and on SSH) must not take it over: that is a theft, not a thaw, and when the real owner
   * connects, `bindSession` is what revives it.
   */
  it('does not adopt a panel whose owner has not reconnected yet, from another process', () => {
    widgetPanelStore.restore(DESKTOP, [attachment()], () => undefined);
    const frozen = widgetPanelStore.panelsFor(DESKTOP)[0];
    mockSend.mockClear();

    const spawned = widgetPanelStore.spawnOrRefresh(
      DESKTOP, 'gitStatus', { sessionManagerId: 'sm-other', repoPath: '/src/app' },
      { Branch: 'main' }, 'proc-2'
    );

    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(2);
    expect(spawned.id).not.toBe(frozen.id);
    expect(frozen.ownerProcessId).toBe('proc-1');
    expect(frozen.target.sessionManagerId).toBe('');

    // And the frozen panel still thaws through its own owner when it connects.
    widgetPanelStore.bindSession(DESKTOP, 'proc-1', 'sm-late');
    expect(frozen.target.sessionManagerId).toBe('sm-late');
    expect(frozen.connected).toBe(true);
  });

  /**
   * Adoption is a rebinding, not a revival. A spawn that adopts a panel the USER froze must not
   * flip it back to live — Disconnect would mean nothing if any later `git status` undid it.
   */
  it('adopting a user-frozen panel keeps it disconnected and records the refresh as staleness', () => {
    widgetPanelStore.restore(
      DESKTOP,
      [attachment({ ownerProcessId: null, payload: { widgetKind: 'gitStatus', repoPath: '/src/app', connected: false } })],
      () => undefined
    );
    const frozen = widgetPanelStore.panelsFor(DESKTOP)[0];
    expect(frozen.wantsConnection).toBe(false);
    mockSend.mockClear();

    const adopted = widgetPanelStore.spawnOrRefresh(
      DESKTOP, 'gitStatus', { sessionManagerId: 'sm-fresh', repoPath: '/src/app' },
      { Branch: 'main' }, 'proc-2'
    );

    expect(adopted.id).toBe(frozen.id);
    expect(adopted.wantsConnection).toBe(false);
    expect(adopted.connected).toBe(false);
    expect(adopted.stale).toBe(true);
    expect(mockSend.mock.calls.filter(([t]) => t === 'git:statusRefresh')).toHaveLength(0);
    expect((lastSent('desktop:recordAttachment').payload as { connected: boolean }).connected).toBe(false);
  });

  it('persists the user\'s decision, not the momentary resolvability', () => {
    widgetPanelStore.restore(DESKTOP, [attachment()], () => undefined);
    mockSend.mockClear();

    // A frozen-while-waiting panel must never be written back as frozen-by-choice.
    const panel = widgetPanelStore.panelsFor(DESKTOP)[0];
    widgetPanelStore.bindSession(DESKTOP, 'proc-1', 'sm-late');
    expect((lastSent('desktop:recordAttachment').payload as { connected: boolean }).connected).toBe(true);

    // Whereas a panel the user froze stays frozen through a rebind, and is persisted that way.
    widgetPanelStore.disconnect(DESKTOP, panel.id);
    mockSend.mockClear();
    widgetPanelStore.bindSession(DESKTOP, 'proc-1', 'sm-later');
    expect(panel.connected).toBe(false);
    expect(mockSend.mock.calls.filter(([t]) => t === 'git:statusRefresh')).toHaveLength(0);
    expect((lastSent('desktop:recordAttachment').payload as { connected: boolean }).connected).toBe(false);
  });

  it('rebinds a connected panel to its new session and refetches', () => {
    widgetPanelStore.restore(DESKTOP, [attachment()], () => 'sm-old');
    mockSend.mockClear();

    widgetPanelStore.bindSession(DESKTOP, 'proc-1', 'sm-new');

    const panel = widgetPanelStore.panelsFor(DESKTOP)[0];
    expect(panel.target.sessionManagerId).toBe('sm-new');
    expect(lastSent('git:statusRefresh').sessionId).toBe('sm-new');
  });

  it('ignores attachments of other kinds and malformed payloads', () => {
    widgetPanelStore.restore(
      DESKTOP,
      [
        { id: 'a', kind: 'pty', payload: null },
        { id: 'b', kind: 'widget', payload: { widgetKind: 'gitStatus' } },
        { id: 'c', kind: 'widget', payload: { repoPath: '/src/app' } },
        { id: 'd', kind: 'widget', payload: null }
      ],
      () => 'sm-1'
    );
    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(0);
  });

  it('is idempotent, so a second layout does not double the panels', () => {
    widgetPanelStore.restore(DESKTOP, [attachment()], () => 'sm-1');
    widgetPanelStore.restore(DESKTOP, [attachment()], () => 'sm-1');
    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(1);
  });
});

describe('restore — panels whose command took arguments', () => {
  it('re-asks git:dag with the stored count and normalises the graph for the widget', async () => {
    widgetPanelStore.restore(DESKTOP, [{
      id: 'dag-1', kind: 'widget', ownerProcessId: 'proc-1',
      payload: { widgetKind: 'gitDag', repoPath: '/src/app', connected: true, args: { count: 30, all: true } }
    }], () => 'sm-1');
    const panel = widgetPanelStore.panelsFor(DESKTOP)[0];
    const sent = lastSent('git:dag');
    expect(sent).toMatchObject({ count: 30, all: true, cwd: '/src/app', sessionId: 'sm-1' });
    emit('git:dag:result', {
      correlationId: sent.correlationId,
      nodes: [{ hash: 'h1', shortHash: 'h1', subject: 's', parents: [], refs: [], column: 0 }],
      edges: [{ from: 'h1', to: 'h0' }],
      maxColumns: 2
    });
    await Promise.resolve();
    await Promise.resolve();
    expect(panel.data).toMatchObject({ MaxColumns: 2, Count: 30, All: true });
    expect((panel.data.Nodes as Array<Record<string, unknown>>)[0]).toMatchObject({ Hash: 'h1', Subject: 's', Column: 0 });
    expect((panel.data.Edges as Array<Record<string, unknown>>)[0]).toEqual({ From: 'h1', To: 'h0' });
  });

  it('re-asks git:blame for the stored file and lines, keeping author names as they are', async () => {
    widgetPanelStore.restore(DESKTOP, [{
      id: 'blame-1', kind: 'widget', ownerProcessId: 'proc-1',
      payload: { widgetKind: 'gitBlame', repoPath: '/src/app', connected: true, args: { path: 'a.ts', startLine: 5, endLine: 9 } }
    }], () => 'sm-1');
    const panel = widgetPanelStore.panelsFor(DESKTOP)[0];
    const sent = lastSent('git:blame');
    expect(sent).toMatchObject({ path: 'a.ts', startLine: 5, endLine: 9 });
    emit('git:blame:result', {
      correlationId: sent.correlationId,
      path: 'a.ts',
      lines: [{ hash: 'h', lineNumber: 5, content: 'x' }],
      authors: { 'ann lee': 1 }
    });
    await Promise.resolve();
    await Promise.resolve();
    expect(panel.data).toMatchObject({ Path: 'a.ts', StartLine: 5, EndLine: 9, Authors: { 'ann lee': 1 } });
    expect((panel.data.Lines as Array<Record<string, unknown>>)[0]).toMatchObject({ LineNumber: 5, Content: 'x' });
  });

  it('drops a stored blame panel that names no file rather than restoring it blank', () => {
    widgetPanelStore.restore(DESKTOP, [{
      id: 'blame-2', kind: 'widget', ownerProcessId: 'proc-1',
      payload: { widgetKind: 'gitBlame', repoPath: '/src/app', connected: true }
    }], () => 'sm-1');
    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(0);
  });
});

/** Typed as `git rebase <base>`: the panel says which base it is about from the start, also while it cannot load it. */
describe('a rebase preview opened on another base', () => {
  const target = { sessionManagerId: 'sm-1', repoPath: '/src/app' };
  const settled = async () => { for (let i = 0; i < 5; i++) await Promise.resolve(); };
  const answer = (sent: Record<string, unknown>, onto: string) => emit(gitResultEvent('git:historyPreview'), { correlationId: sent.correlationId, onto });
  async function onMain() {
    const panel = widgetPanelStore.open(DESKTOP, 'gitHistory', target, { onto: 'main' }, 'proc-1');
    answer(lastSent('git:historyPreview'), 'main');
    await settled();
    expect(panel.data).toMatchObject({ onto: 'main', requestedOnto: 'main' });
    expect(panel.data.pending).toBeUndefined();
    return panel;
  }

  it('marks what is on screen as from before, until the new one is there', async () => {
    const panel = await onMain();
    widgetPanelStore.open(DESKTOP, 'gitHistory', target, { onto: 'release' });
    expect(panel.data).toMatchObject({ onto: 'main', requestedOnto: 'release', pending: true });
    const asked = lastSent('git:historyPreview');
    expect(asked).toMatchObject({ onto: 'release' });
    emit(gitResultEvent('git:historyPreview'), { correlationId: asked.correlationId, error: 'busy' });
    await settled();
    expect(panel.loadError).toBe('busy');
    expect(panel.data).toMatchObject({ requestedOnto: 'release', pending: 'failed' });
    expect(panel.args).toEqual({ onto: 'release' });
  });

  it('keeps the base for a disconnected panel, and loads it on Reconnect', async () => {
    const panel = await onMain();
    widgetPanelStore.disconnect(DESKTOP, panel.id);
    mockSend.mockClear();
    widgetPanelStore.open(DESKTOP, 'gitHistory', target, { onto: 'release' });
    expect(mockSend.mock.calls.some(([type]) => type === 'git:historyPreview')).toBe(false);
    expect(panel).toMatchObject({ connected: false, stale: true, args: { onto: 'release' } });
    expect(panel.data).toMatchObject({ onto: 'main', requestedOnto: 'release', pending: true });
    widgetPanelStore.reconnect(DESKTOP, panel.id);
    expect(lastSent('git:historyPreview')).toMatchObject({ onto: 'release' });
  });

  it('takes over the restored panel that has no session, instead of adding a second', () => {
    widgetPanelStore.restore(DESKTOP, [{
      id: 'h-1', kind: 'widget', ownerProcessId: null,
      payload: { widgetKind: 'gitHistory', repoPath: '/src/app', connected: true, args: { onto: 'main' } }
    }], () => undefined);
    const panel = widgetPanelStore.open(DESKTOP, 'gitHistory', target, { onto: 'release' }, 'proc-1');
    expect(panel.id).toBe('h-1');
    expect(widgetPanelStore.panelsFor(DESKTOP)).toHaveLength(1);
    expect(panel).toMatchObject({ connected: true, ownerProcessId: 'proc-1' });
    expect(lastSent('git:historyPreview')).toMatchObject({ onto: 'release' });
  });
});

/** The host answers two questions in the order it finishes them, not in the order they were asked. */
describe('a panel asked again before its first answer', () => {
  const target = { sessionManagerId: 'sm-1', repoPath: '/src/app' };
  const answer = (sent: Record<string, unknown>, count: number) => emit('git:dag:result', {
    correlationId: sent.correlationId, nodes: [], edges: [], maxColumns: count
  });
  const settled = async () => { for (let i = 0; i < 5; i++) await Promise.resolve(); };

  it('shows and keeps what was asked last, though the first answer comes after it', async () => {
    const panel = widgetPanelStore.open(DESKTOP, 'gitDag', target, { count: 30 });
    const first = lastSent('git:dag');
    widgetPanelStore.open(DESKTOP, 'gitDag', target, { count: 5 });
    const second = lastSent('git:dag');
    expect(second.correlationId).not.toBe(first.correlationId);

    answer(second, 5);
    await settled();
    answer(first, 30);
    await settled();

    expect(panel.data).toMatchObject({ MaxColumns: 5, Count: 5 });
    expect(panel.args).toMatchObject({ count: 5 });
    expect(lastSent('desktop:recordAttachment')).toMatchObject({ payload: { args: { count: 5 } } });
  });

  it('shows the first answer when the newer one fails', async () => {
    const panel = widgetPanelStore.open(DESKTOP, 'gitDag', target, { count: 30 });
    const first = lastSent('git:dag');
    widgetPanelStore.open(DESKTOP, 'gitDag', target, { count: 30 });
    const second = lastSent('git:dag');
    emit('git:error', { correlationId: second.correlationId, error: 'busy' });
    await settled();
    answer(first, 30);
    await settled();
    expect(panel.data).toMatchObject({ MaxColumns: 30 });
  });

  it('is not held up by an older answer the widget asked for itself', async () => {
    const panel = widgetPanelStore.open(DESKTOP, 'gitDag', target, { count: 30 });
    answer(lastSent('git:dag'), 30);
    await settled();
    const older = nextRead();
    widgetPanelStore.open(DESKTOP, 'gitDag', target, { count: 30 });
    const newer = lastSent('git:dag');

    widgetPanelStore.applyData(DESKTOP, panel.id, { MaxColumns: 7, Count: 30, Nodes: [], Edges: [] }, { asked: older });
    answer(newer, 8);
    await settled();
    expect(panel.data).toMatchObject({ MaxColumns: 8 });
    // And the other way round: the widget's older answer comes last.
    widgetPanelStore.applyData(DESKTOP, panel.id, { MaxColumns: 7, Count: 30, Nodes: [], Edges: [] }, { asked: older });
    expect(panel.data).toMatchObject({ MaxColumns: 8 });
  });

  it('takes the scope it was given, though the scope before is refreshed meanwhile', async () => {
    const panel = widgetPanelStore.open(DESKTOP, 'gitDag', target, { count: 30 });
    answer(lastSent('git:dag'), 30);
    await settled();
    widgetPanelStore.open(DESKTOP, 'gitDag', target, { count: 5 });
    const rescoped = lastSent('git:dag');
    const old = { MaxColumns: 31, Count: 30, Nodes: [], Edges: [] };

    widgetPanelStore.applyData(DESKTOP, panel.id, old, { asked: nextRead(), automatic: true });
    answer(rescoped, 5);
    await settled();
    expect(panel.data).toMatchObject({ MaxColumns: 5 });
    expect(panel.args).toMatchObject({ count: 5 });
    // Once it has landed, a refresh is of that scope.
    widgetPanelStore.applyData(DESKTOP, panel.id, { ...old, MaxColumns: 6, Count: 5 }, { asked: nextRead(), automatic: true });
    expect(panel.data).toMatchObject({ MaxColumns: 6 });
  });

  it('keeps what a command in the terminal showed since', async () => {
    const panel = widgetPanelStore.open(DESKTOP, 'gitDag', target, { count: 30 });
    const asked = lastSent('git:dag');
    widgetPanelStore.spawnOrRefresh(DESKTOP, 'gitDag', target, { MaxColumns: 9, Count: 9, Nodes: [], Edges: [] });

    answer(asked, 30);
    await settled();

    expect(panel.data).toMatchObject({ MaxColumns: 9 });
  });
});
