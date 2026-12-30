/**
 * A process's session open is THIS window's request. Two windows on one instance render the same
 * layout, so they share process ids — and the open's answers are broadcasts. Matching them on the
 * process id alone let one window adopt another's session and `closeSession` its own.
 */
import { describe, it, expect, vi, beforeEach } from 'vitest';

const handlers = new Map<string, Set<(payload: unknown) => void>>();
const mockSend = vi.fn();

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {}),
  getConnectionStatus: vi.fn(() => 'connected')
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

const mockGetSessionManager = vi.fn();
const mockSessionManagers = new Map<string, unknown>();
const mockCreateSessionManager = vi.fn();
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    get sessionManagers() { return mockSessionManagers; },
    connectingMessageFor: () => null,
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    reconnect: vi.fn(),
    disconnect: vi.fn(() => Promise.resolve({ retained: false }))
  }
}));

import { desktopStore } from './desktop.svelte';
import { interruptions, QUIET_RETRY_DELAYS_MS } from './interruptions.svelte';
import { restoreStatus } from './restore-status.svelte';
import { notificationStore } from './notifications.svelte';
import { createProcessSessions } from './process-session';
import type { DesktopContext } from './desktop-shared';

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sent(type: string): Record<string, unknown>[] {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1] as Record<string, unknown>);
}

const flush = async () => { for (let i = 0; i < 5; i++) await Promise.resolve(); };

function proc(id: string) {
  return desktopStore.desktops.flatMap((d) => d.processes).find((p) => p.id === id);
}

describe('opening a process session is this window\'s request', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    mockGetSessionManager.mockImplementation((id: string) =>
      id === 'sm-wsl' ? { id, connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu' }
      : id === 'sm-local' ? { id, connectionKind: 'local', connectionUri: null } : undefined);
    mockSessionManagers.clear();
    mockCreateSessionManager.mockReset();
    mockCreateSessionManager.mockImplementation(() => Promise.resolve({ sessionManagerId: 'sm-x' }));
    notificationStore.dismissAll();
    interruptions.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', { desktops: [{ id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [] }] });
  });

  it('sends createSession correlated, and binds the reply that answers it', async () => {
    desktopStore.createPowerShellProcess('d1', 'sm-local', 'p1');
    const [request] = sent('createSession');
    expect(request).toMatchObject({ processId: 'p1', sessionManagerId: 'sm-local' });
    expect(typeof request.correlationId).toBe('string');

    emit('session:created', { correlationId: request.correlationId, sessionId: 'sess-1', processId: 'p1' });
    await flush();
    expect(proc('p1')!.sessionId).toBe('sess-1');
  });

  it('binding the session ends the status the open\'s progress set', async () => {
    desktopStore.createPowerShellProcess('d1', 'sm-wsl', 'p1');
    const [request] = sent('workspace:openTab');
    emit('workspace:progress', { host: 'wsl://Ubuntu', stage: 'bridge:verify', message: 'Verifying connection...' });
    expect(proc('p1')!.connectionStatus).toBe('Verifying connection...');
    emit('session:created', { correlationId: request.correlationId, sessionId: 'sess-1', processId: 'p1' });
    await flush();
    expect(proc('p1')!.sessionId).toBe('sess-1');
    expect(proc('p1')!.connectionStatus).toBeUndefined();
  });

  it('ignores another window\'s session:created for the same process id', async () => {
    desktopStore.createPowerShellProcess('d1', 'sm-local', 'p1');
    const [mine] = sent('createSession');
    emit('session:created', { correlationId: mine.correlationId, sessionId: 'sess-mine', processId: 'p1' });
    await flush();
    mockSend.mockClear();

    // The second window restored the same layout and opened its own session for p1.
    emit('session:created', { correlationId: 'other-window', sessionId: 'sess-theirs', processId: 'p1' });
    await flush();

    expect(proc('p1')!.sessionId).toBe('sess-mine');
    expect(sent('closeSession')).toEqual([]);
  });

  it('ignores another window\'s workspace:error for the same process id', async () => {
    desktopStore.createPowerShellProcess('d1', 'sm-wsl', 'p1');
    expect(sent('workspace:openTab')).toHaveLength(1);

    emit('workspace:error', { correlationId: 'other-window', host: 'wsl://Ubuntu', processId: 'p1', error: 'boom' });
    await flush();

    expect(proc('p1')).toBeDefined();
    expect(proc('p1')!.connectionStatus).toBeUndefined();
    expect(restoreStatus.connectFailure('p1')).toBeUndefined();
  });

  it('applies its own workspace:error', async () => {
    desktopStore.createPowerShellProcess('d1', 'sm-wsl', 'p1');
    const [request] = sent('workspace:openTab');
    emit('workspace:error', { correlationId: request.correlationId, host: 'wsl://Ubuntu', processId: 'p1', error: 'refused' });
    await flush();

    // A fresh stub this page created: removed, and the toast says why.
    expect(proc('p1')).toBeUndefined();
    expect(notificationStore.notifications.map((n) => n.title)).toEqual(['Workspace connection failed']);
  });

  it('ignores another window\'s session:error', async () => {
    desktopStore.createPowerShellProcess('d1', 'sm-local', 'p1');
    emit('session:error', { correlationId: 'other-window', processId: 'p1', error: 'boom' });
    await flush();
    expect(proc('p1')).toBeDefined();
  });
});

/**
 * Attaching a discovered PowerShell session must adopt THAT session manager. The daemon indexes
 * managers by session key, so the identity a connect presents decides which runspace it gets:
 * the adopted tab used to connect under its own new process id, and the daemon built a fresh
 * runspace — a usable prompt without the variables the user attached for.
 *
 * The connect is mocked with the daemon's key contract: the original key reaches the original
 * manager, any other key builds a new one.
 */
describe('attaching a discovered PowerShell session', () => {
  const ORIGINAL_KEY = 'original-process-key';
  const ORIGINAL_MANAGER = 'original-existing-runspace';

  const attachReply = {
    correlationId: 'attach-req', sessionId: ORIGINAL_MANAGER, sessionManagerId: ORIGINAL_MANAGER,
    sessionKey: ORIGINAL_KEY, name: 'WS: Ubuntu', host: 'Ubuntu', desktopId: 'd1', type: 'ps'
  };

  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    const wsl = { id: 'sm-wsl', connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu', connectionKey: 'Ubuntu' };
    mockSessionManagers.clear();
    // The page's existing connection to the host, which the attach dialog listed sessions on.
    mockSessionManagers.set('sm-wsl', wsl);
    mockGetSessionManager.mockReset();
    mockGetSessionManager.mockImplementation((id: string) => (id === 'sm-wsl' ? wsl : undefined));
    mockCreateSessionManager.mockReset();
    mockCreateSessionManager.mockImplementation(
      (_kind: unknown, _uri: unknown, _cwd: unknown, key: unknown) =>
        Promise.resolve({ sessionManagerId: key === ORIGINAL_KEY ? ORIGINAL_MANAGER : `fresh-runspace-for-${key}` }));
    notificationStore.dismissAll();
    interruptions.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', { desktops: [{ id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [] }] });
  });

  async function adopt(reply: typeof attachReply): Promise<string> {
    const adopted = await desktopStore.adoptAttachedSession(reply);
    if ('refused' in adopted) throw new Error(adopted.refused);
    return adopted.processId;
  }

  it('an attach reply on the bus opens no tab; only the window that asked adopts it', async () => {
    emit('session:created', attachReply);
    await flush();
    expect(desktopStore.desktops[0].processes).toHaveLength(0);
  });

  it('connects under the adopted manager\'s key and binds the original manager, not a fresh one', async () => {
    const processId = await adopt(attachReply);
    expect(processId).toBeTruthy();
    // The new tab is its own process; its identity on the daemon is the adopted session's key.
    expect(processId).not.toBe(ORIGINAL_KEY);

    // Let the asynchronous rebind settle: the connect, then the session open.
    await flush();
    expect(mockCreateSessionManager).toHaveBeenCalledTimes(1);
    expect(mockCreateSessionManager).toHaveBeenCalledWith('wsl', 'wsl://Ubuntu', undefined, ORIGINAL_KEY);
    expect(proc(processId)!.sessionManagerId).toBe(ORIGINAL_MANAGER);

    const [open] = sent('workspace:openTab');
    expect(open).toMatchObject({ host: 'wsl://Ubuntu', processId, sessionManagerId: ORIGINAL_MANAGER });
    emit('session:created', { correlationId: open.correlationId, sessionId: ORIGINAL_MANAGER, processId, host: 'wsl://Ubuntu' });
    await flush();
    expect(proc(processId)!.sessionId).toBe(ORIGINAL_MANAGER);
    // The adopted session's transcript is what the tab shows.
    expect(sent('getHistory')).toContainEqual(expect.objectContaining({ sessionId: ORIGINAL_MANAGER }));
  });

  it('persists the key, so a reload reconnects to the same manager', async () => {
    const processId = await adopt(attachReply);
    await flush();
    const [added] = sent('desktop:addProcess');
    expect(added).toMatchObject({ desktopId: 'd1', process: { id: processId, type: 'powershell', sessionKey: ORIGINAL_KEY } });

    // The reload: the layout comes back with that row, and the restore connects it.
    handlers.clear();
    mockSend.mockClear();
    mockCreateSessionManager.mockClear();
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        processes: [{ ...(added.process as Record<string, unknown>), isForeground: true }]
      }]
    });
    await flush();

    expect(mockCreateSessionManager).toHaveBeenCalledWith('wsl', 'wsl://Ubuntu', undefined, ORIGINAL_KEY);
    expect(mockCreateSessionManager).not.toHaveBeenCalledWith(expect.anything(), expect.anything(), undefined, processId);
    expect(proc(processId)!.sessionManagerId).toBe(ORIGINAL_MANAGER);
    expect(proc(processId)!.sessionKey).toBe(ORIGINAL_KEY);
  });

  it('opens no tab for a reply that does not name the session\'s key', async () => {
    const { sessionKey: _omitted, ...keyless } = attachReply;
    expect(await desktopStore.adoptAttachedSession(keyless)).toHaveProperty('refused');
    await flush();
    expect(desktopStore.desktops[0].processes).toHaveLength(0);
    expect(mockCreateSessionManager).not.toHaveBeenCalled();
  });
});

/**
 * A reconnect rebind re-sends the open for a process that already has a session. Its OWN answer
 * naming a different session is adopted (a daemon restart minted a new id); the superseded local
 * registration is closed, a remote one is not (its daemon already went), and the same id again is
 * a no-op. Driven through the open's own request, never a broadcast.
 */
describe('a rebind\'s own answer', () => {
  type Proc = {
    id: string; type: string; state: string; sessionManagerId: string; sessionId?: string;
    source?: { kind: string; uri: string };
    connectionStatus?: string;
  };
  let procs: Proc[];
  /** The desktop the tabs are on, and each status written with the desktop it was written to. */
  let desktopId: string;
  let marked: [string, string][];
  let sessions: ReturnType<typeof createProcessSessions>;
  let unsubs: (() => void)[] = [];

  beforeEach(() => {
    for (const u of unsubs) u();
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    procs = [];
    desktopId = 'd1';
    marked = [];
    const ctx = {
      getDesktops: () => [{ id: desktopId, processes: procs }],
      updateProcess: (d: string, id: string, fn: (p: Proc) => Proc) => {
        procs = procs.map((p) => (p.id === id ? fn(p) : p));
        const status = procs.find((p) => p.id === id)?.connectionStatus;
        if (status) marked.push([d, status]);
      },
      addProcess: vi.fn(), removeProcess: vi.fn(), getProcessState: vi.fn()
    } as unknown as DesktopContext;
    sessions = createProcessSessions({ ctx, rebindProcess: vi.fn(() => Promise.resolve(null)) });
    unsubs = sessions.subscribe();
  });

  async function openAndAnswer(processId: string, host: string | null, sessionId: string) {
    const sessionManagerId = procs.find((p) => p.id === processId)!.sessionManagerId;
    sessions.openSession(processId, { sessionManagerId, host });
    const request = [...mockSend.mock.calls].reverse()
      .find(([t]) => t === 'createSession' || t === 'workspace:openTab')![1] as { correlationId: string };
    emit('session:created', { correlationId: request.correlationId, sessionId, processId });
    await flush();
  }

  it('a failed open is marked on the desktop its tab was moved to before the failure showed', async () => {
    vi.useFakeTimers();
    try {
      procs.push({ id: 'p4', type: 'powershell', state: 'running', sessionManagerId: 'sm-local', sessionId: 'sess-old' });
      sessions.openSession('p4', { sessionManagerId: 'sm-local', host: null });
      emit('session:error', { correlationId: sent('createSession')[0].correlationId, processId: 'p4', error: 'boom' });
      await flush();
      desktopId = 'd2';

      await vi.advanceTimersByTimeAsync(QUIET_RETRY_DELAYS_MS.reduce((a, b) => a + b, 0) + 1);

      expect(marked).toEqual([['d2', 'Connection failed: boom']]);
      expect(restoreStatus.connectFailure('p4')).toMatchObject({ desktopId: 'd2' });
    } finally {
      restoreStatus.clearConnectFailure('p4');
      vi.useRealTimers();
    }
  });

  it('adopts a new id on a LOCAL process and closes the superseded registration', async () => {
    procs.push({ id: 'p1', type: 'powershell', state: 'running', sessionManagerId: 'sm-local' });
    await openAndAnswer('p1', null, 'sess-first');
    expect(procs[0].sessionId).toBe('sess-first');
    mockSend.mockClear();

    await openAndAnswer('p1', null, 'sess-second');
    expect(procs[0].sessionId).toBe('sess-second');
    expect(mockSend).toHaveBeenCalledWith('closeSession', { sessionId: 'sess-first' });
  });

  it('adopts a new id on a REMOTE process without closing anything', async () => {
    procs.push({
      id: 'p2', type: 'powershell', state: 'running', sessionManagerId: 'sm-ssh',
      source: { kind: 'ssh', uri: 'ssh://box' }
    });
    await openAndAnswer('p2', 'ssh://box', 'sess-a');
    mockSend.mockClear();

    await openAndAnswer('p2', 'ssh://box', 'sess-b');
    expect(procs[0].sessionId).toBe('sess-b');
    expect(mockSend).not.toHaveBeenCalledWith('closeSession', expect.anything());
  });

  it('the same id again is a no-op', async () => {
    procs.push({ id: 'p3', type: 'powershell', state: 'running', sessionManagerId: 'sm-local' });
    await openAndAnswer('p3', null, 'sess-only');
    mockSend.mockClear();

    await openAndAnswer('p3', null, 'sess-only');
    expect(procs[0].sessionId).toBe('sess-only');
    expect(mockSend).not.toHaveBeenCalledWith('closeSession', expect.anything());
  });

  /** The tab's session manager went while its session was being opened; it connected again and opened another. */
  describe('two opens for one tab, the older answered last', () => {
    function twoOpens(source?: Proc['source']) {
      const host = source?.uri ?? null;
      procs.push({ id: 'p4', type: 'powershell', state: 'running', sessionManagerId: 'sm-old', source });
      sessions.openSession('p4', { sessionManagerId: 'sm-old', host });
      procs = procs.map((p) => ({ ...p, sessionManagerId: 'sm-new' }));
      sessions.openSession('p4', { sessionManagerId: 'sm-new', host });
      const [older, newer] = sent(host ? 'workspace:openTab' : 'createSession') as { correlationId: string }[];
      return { older, newer };
    }

    it.each([
      ['local', undefined, [{ sessionId: 'sess-old' }]],
      ['remote', { kind: 'ssh', uri: 'ssh://box' }, []]
    ])('a %s tab keeps the session of the manager it is on', async (_, source, closed) => {
      const { older, newer } = twoOpens(source);
      emit('session:created', { correlationId: newer.correlationId, sessionId: 'sess-new', processId: 'p4' });
      emit('session:created', { correlationId: older.correlationId, sessionId: 'sess-old', processId: 'p4' });
      await flush();

      expect(procs[0].sessionId).toBe('sess-new');
      expect(sent('closeSession')).toEqual(closed);
    });

    it('answered first, the older one is not the tab\'s session either', async () => {
      const { older, newer } = twoOpens();
      emit('session:created', { correlationId: older.correlationId, sessionId: 'sess-old', processId: 'p4' });
      await flush();
      expect(procs[0].sessionId).toBeUndefined();
      emit('session:created', { correlationId: newer.correlationId, sessionId: 'sess-new', processId: 'p4' });
      await flush();

      expect(procs[0].sessionId).toBe('sess-new');
      expect(sent('closeSession')).toEqual([{ sessionId: 'sess-old' }]);
    });

    it('an older open that fails does not mark the tab failed', async () => {
      const { older } = twoOpens({ kind: 'ssh', uri: 'ssh://box' });
      const report = vi.spyOn(interruptions, 'report');
      emit('workspace:error', { correlationId: older.correlationId, host: 'ssh://box', processId: 'p4', error: 'Session manager not found' });
      await flush();

      expect(report).not.toHaveBeenCalled();
      report.mockRestore();
    });
  });
});
