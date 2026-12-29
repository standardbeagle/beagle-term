import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers, mockSend, mockGetSessionManager, mockDisconnect } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  mockDisconnect: vi.fn((..._args: unknown[]): Promise<{ retained: boolean }> => Promise.resolve({ retained: false })),
  mockGetSessionManager: vi.fn((..._args: any[]): any => undefined)
}));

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

const mockCreateSessionManager = vi.fn((..._args: any[]) => Promise.resolve({ sessionManagerId: 'sm-local-default' }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    // Scoped connect-progress text (see session-manager.svelte.ts): the desktop facade reads it
    // per session rather than as one global string, so the mock must answer per session too.
    connectingMessageFor: () => null,
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    reconnect: vi.fn(),
    disconnect: (...args: unknown[]) => mockDisconnect(...args),
  }
}));

function setupSessionManager(id: string, connectionKind: string, connectionUri: string | null) {
  const prev = mockGetSessionManager.getMockImplementation();
  mockGetSessionManager.mockImplementation((smId: string) => {
    if (smId === id) return { id, connectionKind, connectionUri };
    return prev ? prev(smId) : undefined;
  });
}


import { desktopStore } from './desktop.svelte';
import { processStore } from './process.svelte';
import { notificationStore } from './notifications.svelte';
import { hostLinks } from './host-links.svelte';
import { restoreStatus } from './restore-status.svelte';
import type { DesktopProcess } from '$lib/types/desktop';

function procsOf(desktopId: string): DesktopProcess[] {
  return desktopStore.desktops.find((d) => d.id === desktopId)?.processes ?? [];
}

function foregroundProcess(): DesktopProcess | null {
  const desktop = desktopStore.desktops[0];
  if (!desktop?.foregroundProcessId) return null;
  return desktop.processes.find((p) => p.id === desktop.foregroundProcessId) ?? null;
}

describe('createPowerShellProcess', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    mockCreateSessionManager.mockReset();
    mockCreateSessionManager.mockReturnValue(Promise.resolve({ sessionManagerId: 'sm-local-default' }));
    desktopStore.cleanup();
    desktopStore.initialize();
    // Thin renderer: seed the backend's authoritative layout (one default desktop)
    // via desktop:restored, the way the backend would, so tests have a desktop.
    handlers.get('desktop:restored')?.forEach((h) => h({
      desktops: [{ id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [] }]
    }));
  });

  it('calls createSessionManager for local sessions (no sessionManagerId)', async () => {
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId);

    // Local sessions pass a stable per-process key (the process id) as the 4th arg
    // so each desktop gets its own runspace and reattaches across reloads.
    expect(mockCreateSessionManager).toHaveBeenCalledWith('local', null, undefined, expect.any(String));
    // Flush the async re-entry so createSession is sent
    await Promise.resolve();
    await Promise.resolve();

    const createSessionCall = mockSend.mock.calls.find((c) => c[0] === 'createSession');
    const openTabCall = mockSend.mock.calls.find((c) => c[0] === 'workspace:openTab');
    expect(createSessionCall).toBeDefined();
    expect(createSessionCall![1]).toMatchObject({ name: 'PowerShell' });
    expect(openTabCall).toBeUndefined();
  });

  it('sends workspace:openTab for WSL remote sessions', () => {
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    const openTabCall = mockSend.mock.calls.find((c) => c[0] === 'workspace:openTab');
    const createSessionCall = mockSend.mock.calls.find((c) => c[0] === 'createSession');
    expect(openTabCall).toBeDefined();
    expect(openTabCall![1]).toMatchObject({ host: 'wsl://Ubuntu' });
    expect(createSessionCall).toBeUndefined();
  });

  it('persists the remote source on the process so restore reconnects remotely', () => {
    // Without a persisted source, a restored remote desktop falls back to a local
    // session (sourceKind/sourceUri persist as null). The process must carry it.
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    const proc = foregroundProcess();
    expect(proc?.source).toMatchObject({ kind: 'wsl', uri: 'wsl://Ubuntu' });
  });

  it('does not set a source for local sessions', () => {
    setupSessionManager('sm-local', 'local', null);
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-local');

    const proc = foregroundProcess();
    expect(proc?.source).toBeUndefined();
  });

  it('sends workspace:openTab for SSH remote sessions', () => {
    setupSessionManager('sm-ssh', 'ssh', 'workspace://testuser@beagle-test-ssh');
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    const openTabCall = mockSend.mock.calls.find((c) => c[0] === 'workspace:openTab');
    const createSessionCall = mockSend.mock.calls.find((c) => c[0] === 'createSession');
    expect(openTabCall).toBeDefined();
    expect(openTabCall![1]).toMatchObject({ host: 'workspace://testuser@beagle-test-ssh' });
    expect(createSessionCall).toBeUndefined();
  });

  it('sets sessionManagerId on the process immediately', () => {
    setupSessionManager('sm-ssh', 'ssh', 'ssh://user@remote:22');
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.sessionManagerId).toBe('sm-ssh');
  });

  it('a local process is the foreground at once, and binds its session when the connect lands', async () => {
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId);

    // Before the connect resolves: the tab is already in front, as a stub with no session, so a
    // command typed now cannot land on the desktop's previous foreground.
    const stub = foregroundProcess();
    expect(stub).not.toBeNull();
    expect(stub!.sessionManagerId).toBeUndefined();
    expect(stub!.connectionStatus).toBe('Connecting...');

    await Promise.resolve();
    setupSessionManager('sm-local-default', 'local', null);
    const proc = foregroundProcess();
    expect(proc!.id).toBe(stub!.id);
    expect(proc!.sessionManagerId).toBe('sm-local-default');
    expect(proc!.connectionStatus).toBeUndefined();
  });

  it('names remote process from connectionUri hostname', () => {
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.name).toBe('Ubuntu');
  });

  it('names remote process "PowerShell" when sessionManagerId is provided and local', () => {
    setupSessionManager('sm-local', 'local', null);
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-local');

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.name).toBe('PowerShell');
  });

  it('process type is powershell', () => {
    setupSessionManager('sm-ssh', 'ssh', 'ssh://host');
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.type).toBe('powershell');
  });

  it('process state is running after creation', () => {
    setupSessionManager('sm-ssh', 'ssh', 'ssh://host');
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.state).toBe('running');
  });
});

/**
 * A kill names what the process shows and lets the daemon decide (SessionManagerStopRule). The page
 * used to decide itself — "the last process on THIS page using the manager" — which could not see
 * detached desktops or other windows, and disposed managers they still used.
 */
describe('killProcess names what it ends', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockDisconnect.mockClear();
    mockDisconnect.mockImplementation(() => Promise.resolve({ retained: false }));
    mockGetSessionManager.mockReset();
    mockCreateSessionManager.mockReset();
    mockCreateSessionManager.mockReturnValue(Promise.resolve({ sessionManagerId: 'sm-local-default' }));
    desktopStore.cleanup();
    desktopStore.initialize();
    handlers.get('desktop:restored')?.forEach((h) => h({
      desktops: [
        { id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [] },
        { id: 'd2', name: 'Desktop 2', sortOrder: 1, isActive: false, processes: [] }
      ]
    }));
  });

  /** Facts a spawn or session reply would have recorded on the process (vitest's server build keeps plain objects). */
  function patch(desktopId: string, processId: string, fields: Partial<DesktopProcess>) {
    Object.assign(procsOf(desktopId).find((p) => p.id === processId)!, fields);
  }

  async function settle() {
    await Promise.resolve();
    await Promise.resolve();
  }

  it('a PowerShell tab says which process it is ending — the backend names what that is', () => {
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess('d1', 'sm-wsl');
    const proc = procsOf('d1')[0];

    desktopStore.killProcess('d1', proc.id);

    expect(mockDisconnect).toHaveBeenCalledWith('sm-wsl', expect.objectContaining({ desktopId: 'd1', processId: proc.id, type: 'powershell' }));
  });

  it('each of two tabs sharing a manager ends only itself; no page-side last-user verdict', () => {
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess('d1', 'sm-wsl');
    desktopStore.createPowerShellProcess('d2', 'sm-wsl');
    const p1 = procsOf('d1')[0];
    const p2 = procsOf('d2')[0];

    desktopStore.killProcess('d1', p1.id);
    expect(mockDisconnect).toHaveBeenLastCalledWith('sm-wsl', expect.objectContaining({ desktopId: 'd1', processId: p1.id }));

    desktopStore.killProcess('d2', p2.id);
    expect(mockDisconnect).toHaveBeenLastCalledWith('sm-wsl', expect.objectContaining({ desktopId: 'd2', processId: p2.id }));
    expect(mockSend.mock.calls.find((c) => c[0] === 'sm:disconnect')).toBeUndefined();
  });

  it('closes the GUI-side session only once the daemon confirmed the manager gone', async () => {
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess('d1', 'sm-wsl');
    desktopStore.createPowerShellProcess('d2', 'sm-wsl');
    const p1 = procsOf('d1')[0];
    patch('d1', p1.id, { sessionId: 'sess-1' });

    mockDisconnect.mockImplementationOnce(() => Promise.resolve({ retained: true }));
    desktopStore.killProcess('d1', p1.id);
    await settle();
    expect(mockSend.mock.calls.find((c) => c[0] === 'closeSession')).toBeUndefined();

    const p2 = procsOf('d2')[0];
    patch('d2', p2.id, { sessionId: 'sess-2' });
    desktopStore.killProcess('d2', p2.id);
    await settle();
    expect(mockSend.mock.calls.find((c) => c[0] === 'closeSession')![1]).toEqual({ sessionId: 'sess-2' });
  });

  it('does not disconnect a process without a sessionManagerId', () => {
    mockCreateSessionManager.mockReturnValue(new Promise(() => {}));
    desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
    const proc = procsOf('d1')[0];
    expect(proc.sessionManagerId).toBeUndefined();

    desktopStore.killProcess('d1', proc.id);

    expect(mockDisconnect).not.toHaveBeenCalled();
  });

  it('a PTY tile says it is ending, with its terminal; pty:close still goes', () => {
    desktopStore.createPtyProcess('d1', 'shell', [], 'sm-pty');
    handlers.get('pty:created')?.forEach((h) => h({ sessionId: 'pty-sess-1', command: 'shell' }));
    const proc = procsOf('d1').find((p) => p.type === 'pty')!;
    patch('d1', proc.id, { daemonProcessId: 'dp-1' });
    mockSend.mockClear();

    desktopStore.killProcess('d1', proc.id);

    expect(mockSend.mock.calls.find((c) => c[0] === 'pty:close')![1]).toEqual({ sessionId: 'pty-sess-1' });
    expect(mockDisconnect).toHaveBeenCalledOnce();
    const [smId, ending] = mockDisconnect.mock.calls[0] as [string, Record<string, unknown>];
    expect(smId).toBe('sm-pty');
    expect(ending).toMatchObject({ desktopId: 'd1', processId: proc.id, type: 'pty', daemonProcessId: 'dp-1' });
    expect(ending, 'the page names nothing; the backend reads it from the layout').not.toHaveProperty('processIds');
    // Never a per-process kill of everything the manager runs.
    expect(mockSend.mock.calls.find((c) => c[0] === 'process:kill')).toBeUndefined();
  });

  it('says so when the terminal of a closed tile could not be ended', async () => {
    const toast = vi.spyOn(notificationStore, 'showToast');
    desktopStore.createPtyProcess('d1', 'shell', [], 'sm-pty');
    mockDisconnect.mockImplementationOnce(() => Promise.resolve({ retained: false, terminalKept: 'Another window holds it' }));
    desktopStore.killProcess('d1', procsOf('d1').find((p) => p.type === 'pty')!.id);
    await settle();
    expect(toast).toHaveBeenCalledWith('The terminal may still be running', 'Another window holds it', 'warning');
    toast.mockRestore();
  });

  it('a tile whose session never connected ends its terminal through its host, or says it could not', async () => {
    const toast = vi.spyOn(notificationStore, 'showToast');
    const kill = vi.spyOn(processStore, 'killProcess').mockResolvedValue({ ok: false, reason: 'unknown-process', message: 'No way there' });
    const route = vi.spyOn(hostLinks, 'routeTo').mockImplementation((k) => (k === 'local' ? undefined : `host:${k}`));
    desktopStore.createPtyProcess('d1', 'shell', [], 'sm-pty');
    const proc = procsOf('d1').find((p) => p.type === 'pty')!;
    patch('d1', proc.id, { daemonProcessId: 'dp-far', sessionManagerId: undefined, source: { kind: 'ssh', uri: 'workspace://u@box:22' } });

    desktopStore.killProcess('d1', proc.id);
    await settle();

    expect(kill).toHaveBeenCalledWith('dp-far', { sessionManagerId: 'host:u@box:22' });
    expect(toast).toHaveBeenCalledWith('The terminal may still be running', 'No way there', 'warning');
    for (const m of [toast, kill, route]) m.mockRestore();
  });

  it('a legacy PTY tile with no daemonProcessId ends just itself, never every process', () => {
    desktopStore.createPtyProcess('d1', 'shell', [], 'sm-legacy');
    const proc = procsOf('d1').find((p) => p.type === 'pty')!;
    expect(proc.daemonProcessId).toBeUndefined();
    mockSend.mockClear();

    desktopStore.killProcess('d1', proc.id);

    expect(mockDisconnect).toHaveBeenCalledWith('sm-legacy', expect.objectContaining({ processId: proc.id, daemonProcessId: null }));
    expect(mockSend.mock.calls.find((c) => c[0] === 'process:kill')).toBeUndefined();
  });

  it('a pane riding another session carries the session key it rides', () => {
    desktopStore.createPtyProcess('d1', 'shell', [], 'sm-leader', undefined, undefined, 'leader-key');
    const proc = procsOf('d1').find((p) => p.type === 'pty')!;
    patch('d1', proc.id, { daemonProcessId: 'pane-dp', sessionKey: 'leader-key' });

    desktopStore.killProcess('d1', proc.id);

    expect(mockDisconnect).toHaveBeenCalledWith('sm-leader', expect.objectContaining({ processId: proc.id, daemonProcessId: 'pane-dp', sessionKey: 'leader-key' }));
  });

  it('createPtyProcess passes the new process id as the SM session key (reattachable, no orphan)', async () => {
    desktopStore.createPtyProcess('d1');

    expect(mockCreateSessionManager).toHaveBeenCalledWith('local', null, undefined, expect.any(String));
    const sessionKey = mockCreateSessionManager.mock.calls[0][3];

    await settle();

    const proc = procsOf('d1').find((p) => p.type === 'pty');
    expect(proc).toBeDefined();
    expect(proc!.id).toBe(sessionKey);
  });
});

describe('a pending connection that completes after it was cancelled', () => {
  let resolveConnect: (v: { sessionManagerId: string }) => void;

  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockDisconnect.mockClear();
    mockGetSessionManager.mockReset();
    mockCreateSessionManager.mockReset();
    mockCreateSessionManager.mockReturnValue(
      new Promise((res) => { resolveConnect = res; })
    );
    desktopStore.cleanup();
    desktopStore.initialize();
    handlers.get('desktop:restored')?.forEach((h) => h({
      desktops: [
        { id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [] },
        { id: 'd2', name: 'Desktop 2', sortOrder: 1, isActive: false, processes: [] }
      ]
    }));
  });

  async function settle() {
    await Promise.resolve();
    await Promise.resolve();
  }

  it('does not open a tab for a killed stub, and disconnects the manager it created', async () => {
    desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
    const stub = desktopStore.desktops.find((d) => d.id === 'd1')!.processes[0];
    desktopStore.killProcess('d1', stub.id);
    mockSend.mockClear();

    resolveConnect({ sessionManagerId: 'sm-late' });
    await settle();

    expect(mockSend.mock.calls.find((c) => c[0] === 'workspace:openTab')).toBeUndefined();
    expect(mockDisconnect).toHaveBeenCalledWith('sm-late', expect.objectContaining({ desktopId: 'd1', processId: stub.id, type: 'powershell' }));
    expect(desktopStore.desktops.find((d) => d.id === 'd1')!.processes).toHaveLength(0);
  });

  it('ends only its own stub when another process shares the manager — the daemon keeps the rest', async () => {
    setupSessionManager('sm-late', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess('d2', 'sm-late');
    const sibling = desktopStore.desktops.find((d) => d.id === 'd2')!.processes[0];
    desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
    const stub = desktopStore.desktops.find((d) => d.id === 'd1')!.processes[0];
    desktopStore.killProcess('d1', stub.id);

    resolveConnect({ sessionManagerId: 'sm-late' });
    await settle();

    expect(mockDisconnect).toHaveBeenCalledWith('sm-late', expect.objectContaining({ processId: stub.id }));
    expect(mockDisconnect.mock.calls.map((c) => (c[1] as { processId: string }).processId)).not.toContain(sibling.id);
  });

  it('a Mosh tab is a terminal with the login shell from the start, and opens no console', async () => {
    desktopStore.createAndConnectProcess('d1', 'mosh', 'mosh://dev@devbox', 'devbox');
    const tab = () => desktopStore.desktops.find((d) => d.id === 'd1')!.processes[0];
    expect(tab()).toMatchObject({ type: 'pty', command: '', args: [], sessionKey: tab().id, source: { kind: 'mosh', uri: 'mosh://dev@devbox' } });

    resolveConnect({ sessionManagerId: 'sm-mosh' });
    await settle();

    expect(tab().sessionManagerId).toBe('sm-mosh');
    expect(mockSend.mock.calls.find((c) => c[0] === 'workspace:openTab' || c[0] === 'createSession')).toBeUndefined();
    const outputs = desktopStore.executionsForDesktop('d1').flatMap((e) => e.outputs);
    expect(outputs.filter((o) => o.type === 'pty')).toHaveLength(1);
  });

  it('still opens the tab when the stub survived', async () => {
    desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');

    resolveConnect({ sessionManagerId: 'sm-ok' });
    await settle();

    expect(mockSend.mock.calls.find((c) => c[0] === 'workspace:openTab')![1])
      .toMatchObject({ sessionManagerId: 'sm-ok' });
    expect(mockDisconnect).not.toHaveBeenCalled();
  });

  it.each(['local', 'remote'])('a %s shell moved to another desktop while it connects gets its session there', async (where) => {
    if (where === 'local') desktopStore.createPowerShellProcess('d1');
    else desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
    const { id } = procsOf('d1').at(-1)!;
    expect(desktopStore.moveProcess(id, 'd2')).toBe(true);

    resolveConnect({ sessionManagerId: 'sm-moved' });
    await settle();

    expect(mockDisconnect).not.toHaveBeenCalled();
    expect(procsOf('d2').find((p) => p.id === id)).toMatchObject({ sessionManagerId: 'sm-moved', connectionStatus: undefined });
  });

  it.each(['local', 'remote'])('a %s shell another window moves to a desktop that is no tab here while it connects runs on', async (where) => {
    if (where === 'local') desktopStore.createPowerShellProcess('d1');
    else desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
    desktopStore.remote.leaveProcess(procsOf('d1').at(-1)!.id);

    resolveConnect({ sessionManagerId: 'sm-moved' });
    await settle();

    expect(mockDisconnect).not.toHaveBeenCalled();
  });

  it('disconnects a local manager whose desktop was closed while it connected', async () => {
    desktopStore.createPowerShellProcess('d2');
    desktopStore.closeDesktop('d2');

    resolveConnect({ sessionManagerId: 'sm-local-late' });
    await settle();

    expect(mockDisconnect).toHaveBeenCalledWith('sm-local-late', expect.objectContaining({ desktopId: 'd2', processId: expect.any(String) }));
    expect(mockSend.mock.calls.find((c) => c[0] === 'createSession')).toBeUndefined();
  });

  // The user moves a tab that is still connecting. Its first desktop alone would read as "closed", which ended the
  // session on screen on the other desktop and left the tab at "Connecting..." for good.
  describe('for a tab moved to another desktop meanwhile', () => {
    const tabOn = (desktopId: string) => desktopStore.desktops.find((d) => d.id === desktopId)!.processes[0];

    it('binds a remote tab where it is now, and ends nothing', async () => {
      const id = desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
      expect(desktopStore.moveProcess(id, 'd2')).toBe(true);

      resolveConnect({ sessionManagerId: 'sm-moved' });
      await settle();

      expect(mockDisconnect).not.toHaveBeenCalled();
      expect(tabOn('d2')).toMatchObject({ id, sessionManagerId: 'sm-moved', connectionStatus: undefined });
      expect(mockSend.mock.calls.find((c) => c[0] === 'workspace:openTab')![1]).toMatchObject({ sessionManagerId: 'sm-moved' });
    });

    it('binds a local tab where it is now, and ends nothing', async () => {
      desktopStore.createPowerShellProcess('d1');
      const id = tabOn('d1').id;
      desktopStore.moveProcess(id, 'd2');

      resolveConnect({ sessionManagerId: 'sm-moved' });
      await settle();

      expect(mockDisconnect).not.toHaveBeenCalled();
      expect(tabOn('d2')).toMatchObject({ id, sessionManagerId: 'sm-moved', connectionStatus: undefined });
    });

    it('shows a failed connect on the moved tab, with its Retry', async () => {
      let fail!: (e: Error) => void;
      mockCreateSessionManager.mockReturnValue(new Promise((_, rej) => { fail = rej; }));
      const id = desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
      desktopStore.moveProcess(id, 'd2');

      fail(new Error('host unreachable'));
      await vi.waitFor(() => expect(restoreStatus.connectFailure(id)).toMatchObject({ desktopId: 'd2' }));

      expect(tabOn('d2').connectionStatus).not.toBe('Connecting...');
      restoreStatus.clearConnectFailure(id);
    });

    it('leaves the session to the window that shows it, when another client moved it to a desktop that is no tab here', async () => {
      const id = desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
      desktopStore.remote.leaveProcess(id);

      resolveConnect({ sessionManagerId: 'sm-moved' });
      await settle();

      expect(mockDisconnect).not.toHaveBeenCalled();
    });

    // A new tab's session has run nothing yet, so it follows the rule of one that never moved (above).
    it('ends its unused session when the desktop it was moved to is closed, as for a tab that stayed', async () => {
      const id = desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
      desktopStore.moveProcess(id, 'd2');
      desktopStore.closeDesktop('d2');

      resolveConnect({ sessionManagerId: 'sm-moved' });
      await settle();

      expect(mockDisconnect).toHaveBeenCalledWith('sm-moved', expect.objectContaining({ processId: id }));
    });

    it('still ends the session of a tab closed on the desktop it was moved to', async () => {
      const id = desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
      desktopStore.moveProcess(id, 'd2');
      desktopStore.killProcess('d2', id);

      resolveConnect({ sessionManagerId: 'sm-late' });
      await settle();

      expect(mockDisconnect).toHaveBeenCalledWith('sm-late', expect.objectContaining({ processId: id }));
    });
  });
});

/**
 * A failed connect of a stub this page created used to be recorded only as status text. Nothing
 * else could tell that no session was coming, so a launcher command queued against the tab
 * (App.svelte `pendingLaunches`, which reads `restoreStatus.connectFailure`) waited for good.
 */
// Its tab closed and opened again while the first connect is out: the tab comes back cold, and connects again.
describe("a new shell's first connect, overtaken by the reopened tab's", () => {
  const settle = async () => { for (let i = 0; i < 6; i++) await Promise.resolve(); };
  const emit = (type: string, payload: unknown) => handlers.get(type)?.forEach((h) => h(payload));

  it.each([
    ['local', 'before'], ['local', 'after'], ['remote', 'before'], ['remote', 'after']
  ])('a %s one that fails %s the other lands leaves the tab and says nothing', async (where, when) => {
    handlers.clear();
    mockSend.mockClear();
    restoreStatus.reset();
    const connects: Array<{ land: () => void; fail: () => void }> = [];
    mockCreateSessionManager.mockReset();
    mockCreateSessionManager.mockImplementation(() => new Promise((resolve, reject) => {
      connects.push({ land: () => resolve({ sessionManagerId: 'sm-1' }), fail: () => reject(new Error('host unreachable')) });
    }));
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', { desktops: [{ id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [] }] });
    if (where === 'local') desktopStore.createPowerShellProcess('d1');
    else desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
    const { id } = desktopStore.desktops[0].processes[0];
    desktopStore.createDesktop('Other');
    desktopStore.closeDesktop('d1');
    desktopStore.reattachDesktop('d1');
    const asked = mockSend.mock.calls.find((c) => c[0] === 'desktop:reattach')![1] as { correlationId: string };
    emit('desktop:reattached', {
      id: 'd1', correlationId: asked.correlationId,
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, foregroundProcessId: id, attachments: [],
        processes: [{
          id, name: 'shell', type: 'powershell', state: 'running', isForeground: true,
          ...(where === 'local' ? { sourceKind: 'local' } : { sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu' })
        }]
      }]
    });
    await settle();
    expect(connects, 'the new tab and the reopened one both connect').toHaveLength(2);

    if (when === 'before') connects[0].fail();
    await settle();
    connects[1].land();
    await settle();
    if (when === 'after') connects[0].fail();
    await settle();

    expect(restoreStatus.connectFailure(id)).toBeUndefined();
    const shell = desktopStore.desktops.find((d) => d.id === 'd1')?.processes[0];
    expect(shell).toMatchObject({ id, sessionManagerId: 'sm-1', connectionStatus: undefined });
  });
});

describe('createAndConnectProcess records a failed connect', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    mockCreateSessionManager.mockReset();
    restoreStatus.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
    handlers.get('desktop:restored')?.forEach((h) => h({
      desktops: [{ id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [] }]
    }));
  });

  async function settle() {
    await Promise.resolve();
    await Promise.resolve();
    await Promise.resolve();
  }

  it('reports the failure against the kept stub, with a retry that reconnects it', async () => {
    mockCreateSessionManager.mockReturnValueOnce(Promise.reject(new Error('host unreachable')));
    desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
    const stub = desktopStore.desktops[0].processes[0];
    await settle();

    const failure = restoreStatus.connectFailure(stub.id);
    expect(failure).toMatchObject({ processId: stub.id, desktopId: 'd1', message: 'host unreachable' });
    expect(desktopStore.desktops[0].processes[0].connectionStatus).toBe('Connection failed: host unreachable');

    mockCreateSessionManager.mockReturnValue(Promise.resolve({ sessionManagerId: 'sm-retried' }));
    restoreStatus.retryConnect(stub.id);
    await settle();

    // Same session key (the process id) and the same host as the first attempt.
    expect(mockCreateSessionManager).toHaveBeenLastCalledWith('wsl', 'wsl://Ubuntu', undefined, stub.id);
    expect(restoreStatus.connectFailure(stub.id)).toBeUndefined();
    expect(desktopStore.desktops[0].processes[0].sessionManagerId).toBe('sm-retried');
  });

  it('says which connects the user asked for: the open and a pressed Retry, not a rebind', async () => {
    mockCreateSessionManager.mockReturnValue(Promise.reject(new Error('host unreachable')));
    desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu', { byUser: true });
    const stub = desktopStore.desktops[0].processes[0];
    expect(mockCreateSessionManager).toHaveBeenLastCalledWith('wsl', 'wsl://Ubuntu', undefined, stub.id, { byUser: true });
    await settle();

    restoreStatus.retryConnect(stub.id, true);
    await settle();
    expect(mockCreateSessionManager).toHaveBeenCalledTimes(2);
    expect(mockCreateSessionManager).toHaveBeenLastCalledWith('wsl', 'wsl://Ubuntu', undefined, stub.id, { byUser: true });

    await desktopStore.rebindProcess(stub.id);
    expect(mockCreateSessionManager).toHaveBeenCalledTimes(3);
    expect(mockCreateSessionManager).toHaveBeenLastCalledWith('wsl', 'wsl://Ubuntu', undefined, stub.id);
  });

  it('a profile tab connects through its profile, and so does its Retry', async () => {
    // A saved key-file / password-only profile's URI says nothing about how it authenticates; the
    // profile id is what makes the backend connect with the profile's policy. The retry is the
    // restore path's rebind, so it proves that path reads the id off the process too.
    mockCreateSessionManager.mockReturnValueOnce(Promise.reject(new Error('Permission denied (publickey)')));
    desktopStore.createAndConnectProcess('d1', 'ssh', 'workspace://deploy@build:22', 'build', { profileId: 'prof-key' });
    const stub = desktopStore.desktops[0].processes[0];
    expect(stub.connectionProfileId).toBe('prof-key');
    expect(mockCreateSessionManager).toHaveBeenLastCalledWith(
      'ssh', 'workspace://deploy@build:22', undefined, stub.id, { profileId: 'prof-key' });
    await settle();
    expect(restoreStatus.connectFailure(stub.id)?.message).toBe('Permission denied (publickey)');

    mockCreateSessionManager.mockReturnValue(Promise.resolve({ sessionManagerId: 'sm-prof' }));
    restoreStatus.retryConnect(stub.id);
    await settle();
    expect(mockCreateSessionManager).toHaveBeenLastCalledWith(
      'ssh', 'workspace://deploy@build:22', undefined, stub.id, { profileId: 'prof-key' });
    expect(desktopStore.desktops[0].processes[0].sessionManagerId).toBe('sm-prof');
  });

  it('a process opened on a profile-connected manager records the profile for restore', () => {
    mockGetSessionManager.mockImplementation((smId: string) => smId === 'sm-p'
      ? { id: 'sm-p', connectionKind: 'ssh', connectionUri: 'workspace://deploy@build:22', profileId: 'prof-pw' }
      : undefined);
    desktopStore.createPowerShellProcess('d1', 'sm-p', 'proc-p');
    const proc = desktopStore.desktops[0].processes.find((p) => p.id === 'proc-p');
    expect(proc?.connectionProfileId).toBe('prof-pw');
  });

  it('records nothing for a stub that was killed before the connect failed', async () => {
    let rejectConnect: (e: Error) => void = () => {};
    mockCreateSessionManager.mockReturnValueOnce(new Promise((_, rej) => { rejectConnect = rej; }));
    desktopStore.createAndConnectProcess('d1', 'wsl', 'wsl://Ubuntu', 'Ubuntu');
    const stub = desktopStore.desktops[0].processes[0];
    desktopStore.killProcess('d1', stub.id);

    rejectConnect(new Error('host unreachable'));
    await settle();

    expect(restoreStatus.connectFailure(stub.id)).toBeUndefined();
  });

  it('raises no "Connection failed" toast for a connect the user cancelled by closing its tab', async () => {
    const toast = vi.spyOn((await import('./notifications.svelte')).notificationStore, 'showToast');
    toast.mockClear();
    let rejectConnect: (e: Error) => void = () => {};
    mockCreateSessionManager.mockReturnValueOnce(new Promise((_, rej) => { rejectConnect = rej; }));
    desktopStore.createAndConnectProcess('d1', 'ssh', 'workspace://u@198.51.100.42', '');
    const stub = desktopStore.desktops[0].processes[0];
    desktopStore.killProcess('d1', stub.id);

    rejectConnect(new Error('timed out'));
    await settle();

    expect(toast).not.toHaveBeenCalled();
    toast.mockRestore();
  });
});

/**
 * `?auto-session=<remote uri>` on a page whose restored Desktop 1 already holds tabs. The new tab
 * was added only when its connect resolved, so for those seconds the restored foreground — a tab
 * on ANOTHER host — was in front and ready: a command typed then ran there, and the late add took
 * the foreground and hid the block it produced (sc-deployment "FD binary is chosen"). The auto
 * session is a stub from the first frame now, so nothing else is ever in front while it connects.
 */
describe('an auto-session opened onto a restored desktop', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    mockCreateSessionManager.mockReset();
    restoreStatus.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
    handlers.get('desktop:restored')?.forEach((h) => h({
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        processes: [{
          id: 'restored-wsl', name: 'beagle-e2e', type: 'powershell', command: 'pwsh', state: 'running',
          isForeground: true, sourceKind: 'wsl', sourceUri: 'wsl://beagle-e2e'
        }]
      }]
    }));
  });

  async function settle() {
    await Promise.resolve();
    await Promise.resolve();
    await Promise.resolve();
  }

  it('is the foreground before its connect resolves, so nothing typed can reach the restored tab', async () => {
    let resolveConnect: (v: { sessionManagerId: string }) => void = () => {};
    mockCreateSessionManager.mockImplementation((_kind: string, uri: string | null) =>
      uri === 'workspace://testuser@beagle-test-ssh'
        ? new Promise((res) => { resolveConnect = res; })
        : Promise.resolve({ sessionManagerId: 'sm-restored' }));

    const id = desktopStore.createAndConnectProcess('d1', 'ssh', 'workspace://testuser@beagle-test-ssh', '', {
      removeOnFailure: true, failureTitle: 'Could not open session'
    });

    // In front at once, and not ready: a command has nowhere to go but this tab's own session.
    expect(desktopStore.desktops[0].foregroundProcessId).toBe(id);
    expect(desktopStore.activeSessionId).toBeNull();
    expect(desktopStore.captureExecutionTarget()).toEqual({ desktopId: 'd1', processId: id });

    resolveConnect({ sessionManagerId: 'sm-auto' });
    await settle();
    expect(desktopStore.desktops[0].foregroundProcessId).toBe(id);
    expect(mockSend).toHaveBeenCalledWith('workspace:openTab',
      expect.objectContaining({ host: 'workspace://testuser@beagle-test-ssh', processId: id, sessionManagerId: 'sm-auto' }));
  });

  it('a failed open leaves no tab behind, and says so', async () => {
    mockCreateSessionManager.mockImplementation(() => Promise.reject(new Error('No bridge manager available')));
    const toast = vi.spyOn((await import('./notifications.svelte')).notificationStore, 'showToast');

    const id = desktopStore.createAndConnectProcess('d1', 'docker', 'docker://box', '', {
      removeOnFailure: true, failureTitle: 'Could not open session'
    });
    await settle();

    expect(desktopStore.desktops[0].processes.some((p) => p.id === id)).toBe(false);
    expect(restoreStatus.connectFailure(id)).toBeUndefined();
    expect(toast).toHaveBeenCalledWith('Could not open session', 'docker://box: No bridge manager available',
      'error', expect.anything());
    toast.mockRestore();
  });
});

describe('closing the last desktop', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    desktopStore.cleanup();
    desktopStore.initialize();
    handlers.get('desktop:restored')?.forEach((h) => h({
      desktops: [{ id: 'only', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [] }]
    }));
  });

  it('stands up a replacement tab and names it to the backend, leaving a valid active id', () => {
    desktopStore.closeDesktop('only');

    expect(desktopStore.desktops).toHaveLength(1);
    const replacement = desktopStore.desktops[0];
    expect(replacement.id).not.toBe('only');
    expect(desktopStore.activeDesktopId).toBe(replacement.id);
    expect(desktopStore.detachedDesktops.map((d) => d.id)).toEqual(['only']);

    const close = mockSend.mock.calls.find((c) => c[0] === 'desktop:close')![1];
    expect(close).toEqual(expect.objectContaining({ id: 'only', replacementId: replacement.id, replacementName: replacement.name }));
  });
});

describe('killProcess kills the server-side PTY', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    mockCreateSessionManager.mockReset();
    mockCreateSessionManager.mockReturnValue(Promise.resolve({ sessionManagerId: 'sm-pty' }));
    desktopStore.cleanup();
    desktopStore.initialize();
    // processStore holds the SERVER-assigned process ids; without it listening there is
    // nothing for killProcess to look up.
    processStore.cleanup();
    processStore.initialize();
    handlers.get('desktop:restored')?.forEach((h) => h({
      desktops: [{ id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [] }]
    }));
  });

  /**
   * Three id spaces meet in killProcess and only one can kill anything: the desktop tile's
   * client UUID, the legacy pty:* sessionId (never set for process:spawn PTYs), and the id
   * the SERVER assigned at spawn. Killing used to target the first two, so the tile vanished
   * while the shell kept running — and the orphans accumulated until the daemon degraded.
   */
  it('sends process:kill with the SERVER process id, not the desktop tile id', () => {
    setupSessionManager('sm-pty', 'local', null);
    desktopStore.createPtyProcess('d1', 'bash', [], 'sm-pty');

    const tile = desktopStore.desktops
      .find((d) => d.id === 'd1')!
      .processes.find((p) => p.type === 'pty')!;

    // The tile's terminal block spawns on mount (createPtyProcess itself sends no spawn), so do
    // what its InlinePtyTerminal does: spawn the block's argv through processStore.
    const block = desktopStore.executionsForDesktop('d1').find((e) => e.outputs.some((o) => o.type === 'pty'))!;
    const out = block.outputs[0] as { command?: string; args?: string[] };
    const corr = processStore.spawnProcess('sm-pty', out.command ?? '', 80, 24, out.args);
    desktopStore.registerInlineSpawn(block.id, corr);

    // The server answers the spawn with an id of its own choosing.
    const spawnCall = mockSend.mock.calls.find((c) => c[0] === 'process:spawn');
    expect(spawnCall, 'no process:spawn was sent').toBeDefined();
    handlers.get('process:spawned')?.forEach((h) => h({
      correlationId: spawnCall![1].correlationId,
      processId: 'server-assigned-id',
      pid: 4321,
      sessionManagerId: 'sm-pty'
    }));

    mockSend.mockClear();
    mockDisconnect.mockClear();
    desktopStore.killProcess('d1', tile.id);

    // Ended on the daemon through the facts the backend names from: the SERVER process id the
    // tile holds, and the tile itself (its own session is keyed on its id).
    expect(mockDisconnect, 'nothing ended the shell — it would keep running').toHaveBeenCalledOnce();
    const [smId, ending] = mockDisconnect.mock.calls[0] as [string, Record<string, unknown>];
    expect(smId).toBe('sm-pty');
    expect(ending).toMatchObject({ processId: tile.id, shownDaemonProcessIds: ['server-assigned-id'] });
  });

  it('still removes the tile from the desktop', () => {
    setupSessionManager('sm-pty', 'local', null);
    desktopStore.createPtyProcess('d1', 'bash', [], 'sm-pty');
    const tile = desktopStore.desktops.find((d) => d.id === 'd1')!.processes[0];

    desktopStore.killProcess('d1', tile.id);

    expect(desktopStore.desktops.find((d) => d.id === 'd1')!.processes).toHaveLength(0);
  });
});

describe('renaming a process', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    desktopStore.cleanup();
    desktopStore.initialize();
    handlers.get('desktop:restored')?.forEach((h) => h({
      desktops: [{ id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, processes: [
        { id: 'p1', name: 'PowerShell', type: 'powershell', state: 'running', sortOrder: 0 }
      ] }]
    }));
  });

  // The rename lived in the frontend alone, so the process came back under its old name on reload.
  it('persists the new name to the backend layout', () => {
    desktopStore.renameProcess('d1', 'p1', 'build box');

    const update = mockSend.mock.calls.find((c) => c[0] === 'desktop:updateProcess');
    expect(update, 'the rename was never sent to the backend').toBeDefined();
    expect(update![1]).toEqual(expect.objectContaining({ processId: 'p1', name: 'build box' }));
    expect(desktopStore.desktops[0].processes.find((p) => p.id === 'p1')?.name).toBe('build box');
  });
});
