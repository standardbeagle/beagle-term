import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { splitPane, leaves } from '$lib/utils/pane-layout';
import { CLI_TAB, processTabKey } from '$lib/utils/pane-tabs';
const leavesOf = (l: { root: Parameters<typeof leaves>[0] } | null | undefined): string[] => leaves(l?.root);

// Mock the messages module to capture registered handlers so tests can
// simulate backend messages without a real WebSocket connection.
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

// Svelte's server-side flushSync is a no-op that discards its callback.
// Replace it with a pass-through so store mutations inside flushSync work.
vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

// Mock session manager store for sessionManagerId-based lookups
const mockGetSessionManager = vi.fn();
const mockCreateSessionManager = vi.fn((..._args: any[]) => Promise.resolve({ sessionManagerId: 'sm-local-default' }));
const mockSessionManagers = new Map<string, unknown>();
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    get sessionManagers() { return mockSessionManagers; },
    // Scoped connect-progress text (see session-manager.svelte.ts): the desktop facade reads it
    // per session rather than as one global string, so the mock must answer per session too.
    connectingMessageFor: () => null,
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    reconnect: vi.fn(),
    disconnect: vi.fn(() => Promise.resolve({ retained: false }))
  }
}));

function emit(type: string, payload: unknown) {
  const set = handlers.get(type);
  if (set) set.forEach((h) => h(payload));
}

/**
 * Answers the latest session open this page sent (for `processId`, or the latest of any), under
 * that request's correlation id -- the only `session:created` a page binds. Resolves after the
 * request's promise has settled.
 */
async function answerOpen(fields: Record<string, unknown>, processId?: string) {
  const request = [...mockSend.mock.calls].reverse()
    .find(([t, p]) => (t === 'createSession' || t === 'workspace:openTab')
      && (processId === undefined || (p as { processId?: string }).processId === processId))?.[1] as
      { correlationId: string; processId: string } | undefined;
  if (!request) throw new Error(`no session open was sent${processId ? ` for ${processId}` : ''}`);
  emit('session:created', { ...fields, processId: request.processId, correlationId: request.correlationId });
  for (let i = 0; i < 5; i++) await Promise.resolve();
}

/**
 * Thin renderer: the frontend no longer invents a desktop on init — it renders
 * the backend's authoritative layout (delivered via desktop:restored). Seed one
 * default desktop the way the backend would so tests have a desktop to operate
 * on after initialize().
 */
function seedDesktop(id = 'd1', name = 'Desktop 1') {
  emit('desktop:restored', {
    desktops: [{ id, name, sortOrder: 0, isActive: true, processes: [] }]
  });
}

/** Configure session manager mock to return the right model for an ID */
function setupSessionManager(id: string, connectionKind: string, connectionUri: string | null) {
  const prev = mockGetSessionManager.getMockImplementation();
  mockGetSessionManager.mockImplementation((smId: string) => {
    if (smId === id) return { id, connectionKind, connectionUri };
    return prev ? prev(smId) : undefined;
  });
}

function setupSessionManagers(managers: Array<{ id: string; connectionKind: string; connectionUri: string | null }>) {
  const map = new Map(managers.map(m => [m.id, m]));
  mockGetSessionManager.mockImplementation((smId: string) => map.get(smId));
}

import { desktopStore } from './desktop.svelte';
import { paneTabs } from './pane-tabs.svelte';
import { browserPanelStore } from './browser-panels.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { interruptions, QUIET_RETRY_DELAYS_MS } from '$lib/stores/interruptions.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import type { DesktopProcess } from '$lib/types/desktop';

// Ends the requests a test leaves open, which would otherwise run out during a later test or file.
afterEach(() => desktopStore.cleanup());

/** Return the foreground process of the first desktop, or null. */
function foregroundProcess(): DesktopProcess | null {
  const desktop = desktopStore.desktops[0];
  if (!desktop?.foregroundProcessId) return null;
  return desktop.processes.find((p) => p.id === desktop.foregroundProcessId) ?? null;
}

describe('connectionStatus lifecycle', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    seedDesktop();
  });

  it('progress message updates connectionStatus on the correct pending process', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    emit('workspace:progress', {
      host: 'wsl://Ubuntu',
      stage: 'connecting',
      message: 'Connecting to Ubuntu...'
    });

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.connectionStatus).toBe('Connecting to Ubuntu...');
  });

  it('the first shell added to a desktop is its console, and a later one is never a second', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-1', 'local', null);
    desktopStore.createPowerShellProcess(desktopId, 'sm-1');
    desktopStore.createPowerShellProcess(desktopId, 'sm-1');
    expect(desktopStore.desktops[0].processes.map((p) => p.cliRole)).toEqual(['cli']);
  });

  it('a console stays on its desktop', () => {
    setupSessionManager('sm-1', 'local', null);
    const d1 = desktopStore.desktops[0].id;
    const d2 = desktopStore.createDesktop();
    desktopStore.createPowerShellProcess(d1, 'sm-1');
    desktopStore.createPowerShellProcess(d2, 'sm-1');
    const rowsOf = (id: string) => desktopStore.desktops.find((d) => d.id === id)!.processes;
    expect(desktopStore.moveProcess(rowsOf(d1)[0].id, d2)).toBe(false);
    expect(rowsOf(d1).map((p) => p.cliRole)).toEqual(['cli']);
    expect(rowsOf(d2).map((p) => p.cliRole)).toEqual(['cli']);
  });

  it('multiple progress messages update in sequence (latest wins)', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    emit('workspace:progress', {
      host: 'wsl://Ubuntu',
      stage: 'deploying',
      message: 'Deploying session server...'
    });
    expect(foregroundProcess()!.connectionStatus).toBe('Deploying session server...');

    emit('workspace:progress', {
      host: 'wsl://Ubuntu',
      stage: 'starting',
      message: 'Starting PowerShell...'
    });
    expect(foregroundProcess()!.connectionStatus).toBe('Starting PowerShell...');
  });

  it('progress message for unknown host is ignored (no crash)', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    emit('workspace:progress', {
      host: 'ssh://other-host',
      stage: 'connecting',
      message: 'Should be ignored'
    });

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.connectionStatus).toBeUndefined();
  });

  it('session:created clears the pending state (sessionId gets set)', async () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    emit('workspace:progress', {
      host: 'wsl://Ubuntu',
      stage: 'starting',
      message: 'Starting PowerShell...'
    });
    expect(foregroundProcess()!.connectionStatus).toBe('Starting PowerShell...');
    expect(foregroundProcess()!.sessionId).toBeUndefined();

    await answerOpen({ sessionId: 'sess-123', name: 'PowerShell', host: 'wsl://Ubuntu' });

    expect(foregroundProcess()!.sessionId).toBe('sess-123');
  });

  it('connectionStatus getter returns null when no foreground process', () => {
    expect(foregroundProcess()).toBeNull();
  });

  it('connectionStatus getter returns null when foreground process has sessionId', async () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    emit('workspace:progress', {
      host: 'wsl://Ubuntu',
      stage: 'ready',
      message: 'Ready'
    });

    await answerOpen({ sessionId: 'sess-456', name: 'PowerShell', host: 'wsl://Ubuntu' });

    const proc = foregroundProcess()!;
    expect(proc.sessionId).toBe('sess-456');

    // Once sessionId is set, subsequent workspace:progress messages
    // won't match this process (handler requires !p.sessionId).
    emit('workspace:progress', {
      host: 'wsl://Ubuntu',
      stage: 'late',
      message: 'This should not apply'
    });

    // The session ended the status, and the late progress set none.
    expect(foregroundProcess()!.connectionStatus).toBeUndefined();
  });
});

describe('desktop initialization options', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
  });

  it('never invents a desktop — renders the backend authoritative layout', () => {
    desktopStore.initialize({ restore: false });

    // Thin renderer: the frontend owns no desktop state. It starts empty and
    // requests the backend layout (which owns desktop existence and guarantees
    // >= 1 desktop). Nothing renders until the backend responds.
    expect(desktopStore.desktops).toHaveLength(0);
    expect(mockSend).toHaveBeenCalledWith('sm:list-active', {});
  });
});

describe('session:created binds only this page\'s own open', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    seedDesktop();
  });

  // Every backend sender of session:created echoes the request's ids, and every open this page
  // sends is a correlated request. An uncorrelated one is another client's (another window
  // restoring the same layout shares the process ids): binding it gave the tab that client's
  // session -- by process id, or as "the one pending tab on that host".
  it('two pending tabs: an uncorrelated session:created binds neither, by host or by process id', async () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManagers([
      { id: 'sm-local', connectionKind: 'local', connectionUri: null },
      { id: 'sm-ssh', connectionKind: 'ssh', connectionUri: 'ssh://my-server' },
    ]);
    desktopStore.createPowerShellProcess(desktopId, 'sm-local', 'proc-local');
    desktopStore.createPowerShellProcess(desktopStore.createDesktop(), 'sm-ssh', 'proc-ssh');
    const procOf = (id: string) => desktopStore.desktops.flatMap((d) => d.processes).find((p) => p.id === id)!;

    emit('session:created', { sessionId: 'sess-guess-local', name: 'PowerShell' });
    emit('session:created', { sessionId: 'sess-guess-ssh', name: 'PowerShell', host: 'ssh://my-server' });
    emit('session:created', { sessionId: 'sess-by-pid', name: 'PowerShell', processId: 'proc-local' });
    emit('session:created', { sessionId: 'sess-other-window', processId: 'proc-ssh', correlationId: 'other-window' });
    for (let i = 0; i < 5; i++) await Promise.resolve();

    expect(procOf('proc-local').sessionId).toBeUndefined();
    expect(procOf('proc-ssh').sessionId).toBeUndefined();
    expect(mockSend).not.toHaveBeenCalledWith('closeSession', expect.anything());

    // Each tab's own answer binds that tab and no other.
    await answerOpen({ sessionId: 'sess-ssh', host: 'ssh://my-server' }, 'proc-ssh');
    expect(procOf('proc-ssh').sessionId).toBe('sess-ssh');
    expect(procOf('proc-local').sessionId).toBeUndefined();
    await answerOpen({ sessionId: 'sess-local' }, 'proc-local');
    expect(procOf('proc-local').sessionId).toBe('sess-local');
  });
});

describe('pty:created error handling', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    seedDesktop();
  });

  it('does not bind a dead session when pty:created carries an error', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-pty', 'local', null);
    desktopStore.createPtyProcess(desktopId, 'bash', [], 'sm-pty');
    const before = desktopStore.desktops[0].processes.find((p) => p.type === 'pty');
    expect(before?.sessionId).toBeUndefined();

    // PtyEventCoordinator.cs:143 — no correlationId, no desktopId.
    emit('pty:created', { sessionId: 'sess-dead', error: 'PTY process exited before session was fully created', exitCode: 1 });

    const after = desktopStore.desktops[0].processes.find((p) => p.type === 'pty');
    // The sole pending PTY is removed rather than bound to the dead session.
    expect(after).toBeUndefined();
  });

  it('leaves ambiguous pending PTYs alone when an error names none of them', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManagers([
      { id: 'sm-pty-1', connectionKind: 'local', connectionUri: null },
      { id: 'sm-pty-2', connectionKind: 'local', connectionUri: null },
    ]);
    desktopStore.createPtyProcess(desktopId, 'bash', [], 'sm-pty-1');
    desktopStore.createPtyProcess(desktopId, 'zsh', [], 'sm-pty-2');
    const pendingBefore = desktopStore.desktops[0].processes.filter((p) => p.type === 'pty');
    expect(pendingBefore).toHaveLength(2);

    emit('pty:created', { sessionId: 'sess-dead', error: 'boom' });

    const pendingAfter = desktopStore.desktops[0].processes.filter((p) => p.type === 'pty');
    expect(pendingAfter).toHaveLength(2);
  });
});

describe('pty:created from another window', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    seedDesktop();
  });

  // The reply to a correlated request is a broadcast. Adopting one nothing here asked for added
  // the same terminal as a tile in EVERY window; the window that asked adopts its own reply.
  it('adds no tile for a correlated reply this window did not ask for', () => {
    const desktopId = desktopStore.desktops[0].id;
    const before = desktopStore.desktops[0].processes.length;

    emit('pty:created', {
      correlationId: 'someone-elses-attach', sessionId: 'pty-x', command: 'htop', name: 'htop',
      pid: 1, cols: 80, rows: 24, cwd: '/', desktopId
    });

    expect(desktopStore.desktops[0].processes).toHaveLength(before);
  });

  it('still adds a tile for an uncorrelated pty:created', () => {
    const desktopId = desktopStore.desktops[0].id;
    const before = desktopStore.desktops[0].processes.length;

    emit('pty:created', { sessionId: 'pty-y', command: 'htop', name: 'htop', pid: 1, cols: 80, rows: 24, cwd: '/', desktopId });

    expect(desktopStore.desktops[0].processes).toHaveLength(before + 1);
    expect(desktopStore.desktops[0].processes.some((p) => p.sessionId === 'pty-y')).toBe(true);
  });

  it('adopts a reply handed over by the window that asked', () => {
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.adoptAttachedPty({
      correlationId: 'mine', sessionId: 'pty-z', command: 'top', name: 'top', pid: 2, cols: 80, rows: 24,
      cwd: '/', desktopId
    });
    expect(desktopStore.desktops[0].processes.some((p) => p.sessionId === 'pty-z')).toBe(true);
  });
});

describe('connection:stateChanged detaches processes on the failed connection key', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    seedDesktop();
  });

  it('detaches a LOCAL process on connectionKey "local" (connectionKeyFromUri alone answers undefined for it)', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-local', 'local', null);
    desktopStore.createPowerShellProcess(desktopId, 'sm-local');

    emit('connection:stateChanged', { connectionKey: 'local', state: 'disconnected' });

    expect(foregroundProcess()!.state).toBe('detached');
  });

  it('still detaches a remote process on its own connectionKey', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-ssh', 'ssh', 'ssh://my-server');
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    emit('connection:stateChanged', { connectionKey: 'my-server:22', state: 'failed' });
    // Not the matching key: unaffected.
    expect(foregroundProcess()!.state).toBe('running');

    emit('connection:stateChanged', { connectionKey: 'my-server', state: 'failed' });
    expect(foregroundProcess()!.state).toBe('detached');
  });
});

describe('workspace:progress process matching', () => {
  beforeEach(() => {
    handlers.clear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    seedDesktop();
  });

  it('matches process with kind: ssh and matching URI', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-ssh', 'ssh', 'ssh://my-server');
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    emit('workspace:progress', {
      host: 'ssh://my-server',
      stage: 'connecting',
      message: 'Deploying workspace...'
    });

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.connectionStatus).toBe('Deploying workspace...');
  });

  it('matches process with kind: wsl and matching URI', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    emit('workspace:progress', {
      host: 'wsl://Ubuntu',
      stage: 'deploying',
      message: 'Installing session server...'
    });

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.connectionStatus).toBe('Installing session server...');
  });

  it('does NOT match process with sessionId already set', async () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-ssh', 'ssh', 'ssh://my-server');
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    // Assign sessionId via session:created
    await answerOpen({ sessionId: 'sess-assigned', name: 'PowerShell', host: 'ssh://my-server' });
    expect(foregroundProcess()!.sessionId).toBe('sess-assigned');

    // Progress after session assignment should not update connectionStatus
    emit('workspace:progress', {
      host: 'ssh://my-server',
      stage: 'late',
      message: 'Should not apply'
    });

    // connectionStatus remains undefined (never set by workspace:progress
    // because the predicate requires !p.sessionId)
    expect(foregroundProcess()!.connectionStatus).toBeUndefined();
  });

  it('does NOT match process with kind: local', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-local', 'local', null);
    desktopStore.createPowerShellProcess(desktopId, 'sm-local');

    emit('workspace:progress', {
      host: 'local',
      stage: 'connecting',
      message: 'Should not apply to local'
    });

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.connectionStatus).toBeUndefined();
  });

  it('does NOT match process with wrong URI', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-ssh', 'ssh', 'ssh://host-alpha');
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    emit('workspace:progress', {
      host: 'ssh://host-beta',
      stage: 'connecting',
      message: 'Wrong host progress'
    });

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.connectionStatus).toBeUndefined();
  });

  it('does NOT match PTY processes', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-ssh', 'ssh', 'ssh://my-server');
    desktopStore.createPtyProcess(desktopId, 'vim', [], 'sm-ssh');

    emit('workspace:progress', {
      host: 'ssh://my-server',
      stage: 'connecting',
      message: 'Should not apply to PTY'
    });

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.type).toBe('pty');
    expect(proc!.connectionStatus).toBeUndefined();
  });

  it('does NOT match processes in non-running state', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-ssh', 'ssh', 'ssh://my-server');
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();

    // Background the process (changes state from 'running' to 'backgrounded',
    // which also covers the exited case since the predicate requires state === 'running')
    desktopStore.dockProcess(desktopId, proc!.id);

    emit('workspace:progress', {
      host: 'ssh://my-server',
      stage: 'connecting',
      message: 'Should not apply to non-running'
    });

    const desktop = desktopStore.desktops[0];
    const bgProc = desktop.processes.find((p) => p.sessionManagerId === 'sm-ssh');
    expect(bgProc).not.toBeNull();
    expect(bgProc!.state).toBe('backgrounded');
    expect(bgProc!.connectionStatus).toBeUndefined();
  });

  it('docking a process puts it on the dock — the dock is where background work lives', async () => {
    const { dockStore } = await import('./dock.svelte');
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-bg', 'local', 'local://');
    desktopStore.createPowerShellProcess(desktopId, 'sm-bg');
    const proc = foregroundProcess();

    desktopStore.dockProcess(desktopId, proc!.id);

    expect(dockStore.isDocked(desktopId, proc!.id)).toBe(true);
    dockStore.cleanup();
  });

  it('bringing a docked process to the front undocks it: off the dock, in front, and where it was in the desktop\'s process order', async () => {
    const { dockStore } = await import('./dock.svelte');
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManagers([
      { id: 'sm-a', connectionKind: 'local', connectionUri: 'local://' },
      { id: 'sm-b', connectionKind: 'local', connectionUri: 'local://' },
      { id: 'sm-c', connectionKind: 'local', connectionUri: 'local://' }
    ]);
    desktopStore.createPowerShellProcess(desktopId, 'sm-a');
    const docked = foregroundProcess()!.id;
    desktopStore.createPtyProcess(desktopId, 'htop', [], 'sm-b');
    desktopStore.createPtyProcess(desktopId, 'htop', [], 'sm-c');
    desktopStore.dockProcess(desktopId, docked);
    expect(dockStore.isDocked(desktopId, docked)).toBe(true);
    const order = () => desktopStore.desktops.find((d) => d.id === desktopId)!.processes.map((p) => p.id);
    // Docking does not move it: it keeps its slot while on the dock.
    const before = order();
    expect(before[0]).toBe(docked);
    mockSend.mockClear();

    // A dock card's click (DockSidebar → App.handleProcessForeground → foregroundProcess).
    desktopStore.foregroundProcess(desktopId, docked);

    expect(dockStore.isDocked(desktopId, docked)).toBe(false);
    const d = desktopStore.desktops.find((x) => x.id === desktopId)!;
    expect(d.foregroundProcessId).toBe(docked);
    expect(order()).toEqual(before);
    // Persisted through the daemon's placement, which moves no row either.
    expect(mockSend).toHaveBeenCalledWith('desktop:setPlacement', expect.objectContaining({ processId: docked, placement: 'pane' }));
    dockStore.cleanup();
  });

  const chord = () => desktopStore.sendToDock({ cardProcessId: null, executionId: null });

  // Ctrl+Shift+D (App sendFrontToDock): the front process goes to the dock, the next one takes
  // the front, and the caller learns which desktop to hand the keyboard to.
  it('the dock chord docks the front process and hands the front to the next one', async () => {
    const { dockStore } = await import('./dock.svelte');
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManagers([
      { id: 'sm-a', connectionKind: 'local', connectionUri: 'local://' },
      { id: 'sm-b', connectionKind: 'local', connectionUri: 'local://' }
    ]);
    desktopStore.createPowerShellProcess(desktopId, 'sm-a');
    const first = foregroundProcess()!.id;
    desktopStore.createPtyProcess(desktopId, 'htop', [], 'sm-b');
    const front = foregroundProcess()!.id;
    expect(front).not.toBe(first);

    expect(chord()).toEqual({ docked: true, desktopId: desktopId });

    expect(dockStore.isDocked(desktopId, front)).toBe(true);
    expect(dockStore.lastDockedFor(desktopId)).toBe(front);
    expect(desktopStore.desktops.find((d) => d.id === desktopId)!.foregroundProcessId).toBe(first);
    dockStore.cleanup();
  });

  it('the dock chord does nothing to a front process that is already docked (a tab\'s only one)', async () => {
    const { dockStore } = await import('./dock.svelte');
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-only', 'local', 'local://');
    desktopStore.createPowerShellProcess(desktopId, 'sm-only');
    const only = foregroundProcess()!.id;
    expect(chord()).toEqual({ docked: true, desktopId: desktopId });
    expect(dockStore.isDocked(desktopId, only)).toBe(true);
    mockSend.mockClear();

    expect(chord()).toMatchObject({ docked: false, title: 'Already docked' });
    expect(mockSend).not.toHaveBeenCalledWith('desktop:setPlacement', expect.anything());
    dockStore.cleanup();
  });

  it('nothing leaves the dock while a dock chord acts', async () => {
    const { dockStore } = await import('./dock.svelte');
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManagers([
      { id: 'sm-a', connectionKind: 'local', connectionUri: 'local://' },
      { id: 'sm-b', connectionKind: 'local', connectionUri: 'local://' }
    ]);
    desktopStore.createPowerShellProcess(desktopId, 'sm-a');
    const first = foregroundProcess()!.id;
    desktopStore.createPtyProcess(desktopId, 'htop', [], 'sm-b');
    dockStore.dock(desktopId, first);
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});

    dockStore.onlyDocking(() => desktopStore.foregroundProcess(desktopId, first));
    expect(dockStore.isDocked(desktopId, first)).toBe(true);
    expect(warn).toHaveBeenCalledOnce();

    warn.mockRestore();
    desktopStore.foregroundProcess(desktopId, first); // the user's own act still undocks
    expect(dockStore.isDocked(desktopId, first)).toBe(false);
    dockStore.cleanup();
  });

  it('the dock chord acts on the ACTIVE desktop only', async () => {
    const { dockStore } = await import('./dock.svelte');
    const d1 = desktopStore.desktops[0].id;
    setupSessionManagers([
      { id: 'sm-1', connectionKind: 'local', connectionUri: 'local://' },
      { id: 'sm-2', connectionKind: 'local', connectionUri: 'local://' }
    ]);
    desktopStore.createPowerShellProcess(d1, 'sm-1');
    const onD1 = foregroundProcess()!.id;
    desktopStore.createDesktop();
    const d2 = desktopStore.activeDesktopId!;
    expect(d2).not.toBe(d1);
    desktopStore.createPowerShellProcess(d2, 'sm-2');
    const onD2 = desktopStore.desktops.find((d) => d.id === d2)!.foregroundProcessId!;

    expect(chord()).toEqual({ docked: true, desktopId: d2 });

    expect(dockStore.isDocked(d2, onD2)).toBe(true);
    expect(dockStore.isDocked(d1, onD1)).toBe(false);
    dockStore.cleanup();
  });
});

describe('desktop:restored focus selection', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  /** Loads the window afresh with this layout: only a load's first `desktop:restored` is read, so a second emit does nothing. */
  function boot(layout: { desktops: unknown[] }) {
    handlers.clear();
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', layout);
  }

  /** A restored desktop with optional processes. */
  function rd(id: string, isActive: boolean, processCount: number) {
    const processes = Array.from({ length: processCount }, (_, i) => ({
      id: `${id}-p${i}`, type: 'powershell', name: 'PowerShell', isForeground: i === 0
    }));
    return { id, name: id, sortOrder: 0, isActive, processes };
  }

  /**
   * Reattaches through the real request path and answers it.
   *
   * `desktop:reattached` is deliberately NOT consumed as a broadcast: every window on the shared
   * instance receives it, and rendering it in each of them ran the reattach bootstrap once per
   * window. Only the window whose correlation id it carries renders it, so a test that emits the
   * reply out of the blue is testing nothing.
   */
  async function reattach(id: string, desktops: Array<Record<string, unknown>>) {
    desktopStore.reattachDesktop(id);
    const req = mockSend.mock.calls
      .filter(([type]) => type === 'desktop:reattach')
      .map(([, payload]) => payload as { correlationId?: string })
      .at(-1);
    expect(req?.correlationId).toBeTruthy();
    emit('desktop:reattached', { id, correlationId: req!.correlationId, desktops });
    // The reply settles the request's promise; the render runs in its continuation.
    await Promise.resolve();
    await Promise.resolve();
  }

  it('a page recorded as a pane\'s tab never takes the front: its pane does', () => {
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'd1', sortOrder: 0, isActive: true,
        processes: [
          { id: 'page', type: 'browser', name: 'report', command: 'http://127.0.0.1:1/', isForeground: true },
          { id: 'shell', type: 'powershell', name: 'PowerShell' }
        ],
        attachments: [{
          id: 'pane-tabs:d1', kind: 'pane-tabs',
          payload: { seq: 1, groups: { shell: { active: 'process:page', known: ['process:page'], procs: ['page'] } } }
        }]
      }]
    });

    expect(desktopStore.desktops[0].foregroundProcessId).toBe('shell');
  });

  it('renders a desktop:reattached reply as a new tab without disturbing the others', async () => {
    emit('desktop:restored', {
      desktops: [
        rd('d1', true, 1),
        { ...rd('d2', false, 1), detachedAt: '2026-09-02T00:00:00Z' },
        { ...rd('d3', false, 0), detachedAt: '2026-09-02T00:00:00Z' }
      ]
    });
    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1']);
    expect(desktopStore.detachedDesktops.map((d) => d.id)).toEqual(['d2', 'd3']);

    // The reply names ONE desktop in the restored shape; nothing consumes desktop:layout.
    mockCreateSessionManager.mockClear();
    await reattach('d2', [rd('d2', true, 1)]);

    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1', 'd2']);
    expect(desktopStore.activeDesktopId).toBe('d2');
    // Only d2 leaves the Detached list; d3 is untouched.
    expect(desktopStore.detachedDesktops.map((d) => d.id)).toEqual(['d3']);
    // The reattached desktop's process reconnects under its own stable id, like a reload.
    expect(mockCreateSessionManager).toHaveBeenCalledWith('local', null, undefined, 'd2-p0');
    // Tabs already open are left alone — no second bootstrap for d1's process.
    expect(mockCreateSessionManager).not.toHaveBeenCalledWith('local', null, undefined, 'd1-p0');
  });

  it('a reopened desktop does not take the front from the one the user went to meanwhile', async () => {
    emit('desktop:restored', {
      desktops: [rd('d1', true, 1), rd('d2', false, 1), { ...rd('d3', false, 1), detachedAt: '2026-09-02T00:00:00Z' }]
    });
    desktopStore.reattachDesktop('d3');
    const req = mockSend.mock.calls.filter(([type]) => type === 'desktop:reattach').at(-1)![1] as { correlationId?: string };
    desktopStore.setActiveDesktop('d2');
    emit('desktop:reattached', { id: 'd3', correlationId: req.correlationId, desktops: [rd('d3', true, 1)] });
    await Promise.resolve();
    await Promise.resolve();

    expect(desktopStore.desktops.map((d) => d.id)).toContain('d3');
    expect(desktopStore.activeDesktopId).toBe('d2');
  });

  it('going away and back is a visit too, and of two reopened desktops the last one asked for comes to the front', async () => {
    const away = { detachedAt: '2026-09-02T00:00:00Z' };
    emit('desktop:restored', {
      desktops: [rd('d1', true, 1), rd('d2', false, 1), { ...rd('d3', false, 1), ...away }, { ...rd('d4', false, 1), ...away }]
    });
    const reopen = (id: string) => {
      desktopStore.reattachDesktop(id);
      return (mockSend.mock.calls.filter(([type]) => type === 'desktop:reattach').at(-1)![1] as { correlationId?: string }).correlationId;
    };
    const arrives = async (id: string, correlationId?: string) => {
      emit('desktop:reattached', { id, correlationId, desktops: [rd(id, true, 1)] });
      await Promise.resolve();
      await Promise.resolve();
    };
    const third = reopen('d3');
    desktopStore.setActiveDesktop('d2');
    desktopStore.setActiveDesktop('d1');
    await arrives('d3', third);
    expect(desktopStore.activeDesktopId).toBe('d1');

    boot({ desktops: [rd('d1', true, 1), { ...rd('d3', false, 1), ...away }, { ...rd('d4', false, 1), ...away }] });
    const first = reopen('d3');
    const last = reopen('d4');
    await arrives('d3', first);
    await arrives('d4', last);
    expect(desktopStore.activeDesktopId).toBe('d4');

    // Asked for again while it is still on its way: it is the last one asked for.
    boot({ desktops: [rd('d1', true, 1), { ...rd('d3', false, 1), ...away }, { ...rd('d4', false, 1), ...away }] });
    const again = reopen('d3');
    const between = reopen('d4');
    desktopStore.reattachDesktop('d3');
    await arrives('d4', between);
    expect(desktopStore.activeDesktopId).toBe('d1');
    await arrives('d3', again);
    expect(desktopStore.activeDesktopId).toBe('d3');

    // Going to something on the desktop in front is staying there.
    boot({ desktops: [rd('d1', true, 1), { ...rd('d3', false, 1), ...away }] });
    const late = reopen('d3');
    desktopStore.setActiveDesktop('d1');
    await arrives('d3', late);
    expect(desktopStore.activeDesktopId).toBe('d1');

    // So is bringing another of its processes to the front.
    boot({ desktops: [rd('d1', true, 2), { ...rd('d3', false, 1), ...away }] });
    const later = reopen('d3');
    desktopStore.foregroundProcess('d1', 'd1-p1');
    desktopStore.foregroundProcess('d1', 'd1-p0');
    await arrives('d3', later);
    expect(desktopStore.activeDesktopId).toBe('d1');

    // And so is a terminal opened there, or a click into another pane and back.
    boot({ desktops: [rd('d1', true, 1), { ...rd('d3', false, 1), ...away }] });
    const split = reopen('d3');
    setupSessionManager('sm-new', 'local', null);
    desktopStore.createPtyProcess('d1', undefined, undefined, 'sm-new', { beside: 'd1-p0', split: { dir: 'h' } });
    await arrives('d3', split);
    expect(desktopStore.activeDesktopId).toBe('d1');

    boot({ desktops: [rd('d1', true, 2), { ...rd('d3', false, 1), ...away }] });
    const front = desktopStore.desktops[0].foregroundProcessId!;
    const other = front === 'd1-p0' ? 'd1-p1' : 'd1-p0';
    const clicked = reopen('d3');
    desktopStore.focusSplitPane('d1', other);
    desktopStore.focusSplitPane('d1', front);
    await arrives('d3', clicked);
    expect(desktopStore.activeDesktopId).toBe('d1');

    // And another tab of the pane in front, picked or opened there.
    boot({ desktops: [rd('d1', true, 1), { ...rd('d3', false, 1), ...away }] });
    const viewer = processTabKey('viewer-1');
    paneTabs.see('d1', 'd1-p0', [CLI_TAB, viewer]);
    paneTabs.select('d1', 'd1-p0', CLI_TAB);
    const tabbed = reopen('d3');
    paneTabs.select('d1', 'd1-p0', viewer);
    await arrives('d3', tabbed);
    expect(desktopStore.activeDesktopId).toBe('d1');

    // Also when they are back on the same tab by the time it is open.
    boot({ desktops: [rd('d1', true, 1), { ...rd('d3', false, 1), ...away }] });
    paneTabs.see('d1', 'd1-p0', [CLI_TAB, viewer]);
    paneTabs.select('d1', 'd1-p0', CLI_TAB);
    const tabbedBack = reopen('d3');
    paneTabs.select('d1', 'd1-p0', viewer);
    paneTabs.select('d1', 'd1-p0', CLI_TAB);
    await arrives('d3', tabbedBack);
    expect(desktopStore.activeDesktopId).toBe('d1');

    // A script putting a folded page in front on another desktop is not the user going anywhere.
    const page = processTabKey('page');
    const d2 = rd('d2', false, 1);
    const withPage = {
      ...d2,
      processes: [...d2.processes, { id: 'page', type: 'browser', name: 'report', command: 'http://127.0.0.1:1/' }],
      attachments: [{
        id: 'pane-tabs:d2', kind: 'pane-tabs',
        payload: { seq: 1, groups: { 'd2-p0': { active: CLI_TAB, known: [page], procs: ['page'] } } }
      }]
    };
    boot({ desktops: [rd('d1', true, 1), withPage, { ...rd('d3', false, 1), ...away }] });
    expect(paneTabs.active('d2', 'd2-p0', [CLI_TAB, page])).toBe(CLI_TAB);
    const scripted = reopen('d3');
    browserPanelStore.present('page', 'front');
    expect(paneTabs.active('d2', 'd2-p0', [CLI_TAB, page])).toBe(page);
    await arrives('d3', scripted);
    expect(desktopStore.activeDesktopId).toBe('d3');
    paneTabs.reset();
  });

  it('going to a terminal keeps it in front of the page its desktop was left on', async () => {
    let loaded!: (page: unknown) => void;
    const restore = vi.spyOn(browserPanelStore, 'restore').mockReturnValue(new Promise((r) => { loaded = r; }) as never);
    const desktop = {
      id: 'd1', name: 'd1', sortOrder: 0, isActive: true,
      processes: [
        { id: 'page', type: 'browser', name: 'report', command: 'http://127.0.0.1:1/', isForeground: true },
        { id: 'shell', type: 'powershell', name: 'PowerShell' }
      ]
    };
    const pageUp = async () => { loaded({}); await Promise.resolve(); await Promise.resolve(); };

    // Left alone, the page it was left on comes back to the front.
    boot({ desktops: [desktop] });
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('shell');
    await pageUp();
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('page');

    restore.mockReturnValue(new Promise((r) => { loaded = r; }) as never);
    boot({ desktops: [desktop] });
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('shell');
    desktopStore.goToTerminal('d1', 'shell');
    await pageUp();
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('shell');
    restore.mockRestore();
  });

  it('a reopened desktop stays behind when the one in front was closed meanwhile', async () => {
    emit('desktop:restored', {
      desktops: [rd('d1', true, 1), rd('d2', false, 1), { ...rd('d3', false, 1), detachedAt: '2026-09-02T00:00:00Z' }]
    });
    desktopStore.reattachDesktop('d3');
    const { correlationId } = mockSend.mock.calls.filter(([type]) => type === 'desktop:reattach').at(-1)![1] as { correlationId?: string };
    desktopStore.closeDesktop('d1');
    expect(desktopStore.activeDesktopId).toBe('d2');
    emit('desktop:reattached', { id: 'd3', correlationId, desktops: [rd('d3', true, 1)] });
    await Promise.resolve();
    await Promise.resolve();
    expect(desktopStore.desktops.map((d) => d.id)).toContain('d3');
    expect(desktopStore.activeDesktopId).toBe('d2');
  });

  it('a tab opened from a saved profile reconnects through that profile on restore', async () => {
    // Its persisted URI carries no auth method, identity files or alias; reconnecting the URI
    // alone made a restored key-file or password-only profile an agent connect.
    mockCreateSessionManager.mockClear();
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'd1', sortOrder: 0, isActive: true,
        processes: [
          {
            id: 'p-prof', type: 'powershell', name: 'Build box', isForeground: true,
            sourceKind: 'ssh', sourceUri: 'workspace://deploy@build:22', connectionProfileId: 'prof-1'
          }
        ]
      }, {
        id: 'd2', name: 'd2', sortOrder: 1, isActive: false,
        processes: [{ id: 'p-plain', type: 'powershell', name: 'box', sourceKind: 'ssh', sourceUri: 'workspace://box' }]
      }]
    });
    await Promise.resolve();

    expect(mockCreateSessionManager).toHaveBeenCalledWith(
      'ssh', 'workspace://deploy@build:22', undefined, 'p-prof', { profileId: 'prof-1' });
    // A tab with no profile reconnects by its URI, as before.
    expect(mockCreateSessionManager).toHaveBeenCalledWith('ssh', 'workspace://box', undefined, 'p-plain');
  });

  it('puts a reattached desktop back at its sortOrder, where a reload would render it', async () => {
    emit('desktop:restored', {
      desktops: [
        { ...rd('d1', true, 1), sortOrder: 0 },
        { ...rd('d2', false, 1), sortOrder: 1, detachedAt: '2026-09-02T00:00:00Z' },
        { ...rd('d3', false, 1), sortOrder: 2 }
      ]
    });
    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1', 'd3']);

    await reattach('d2', [{ ...rd('d2', true, 1), sortOrder: 1 }]);

    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1', 'd2', 'd3']);
    expect(desktopStore.activeDesktopId).toBe('d2');
  });

  it('places a reattached desktop before tabs created locally this session', async () => {
    emit('desktop:restored', {
      desktops: [
        { ...rd('d1', true, 1), sortOrder: 0 },
        { ...rd('d2', false, 1), sortOrder: 1, detachedAt: '2026-09-02T00:00:00Z' }
      ]
    });
    // A locally created desktop has no sortOrder yet; the backend numbers it after everything.
    const created = desktopStore.createDesktop('New');
    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1', created]);

    await reattach('d2', [{ ...rd('d2', true, 1), sortOrder: 1 }]);

    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1', 'd2', created]);
  });

  it('does not activate a reattached id that rendered nothing', async () => {
    emit('desktop:restored', {
      desktops: [
        rd('d1', true, 1),
        { ...rd('d2', false, 1), detachedAt: '2026-09-02T00:00:00Z' }
      ]
    });

    // The backend still reports it detached: nothing becomes a tab, so nothing is activated —
    // otherwise the window lands on a desktop that is not visible.
    await reattach('d2', [{ ...rd('d2', true, 1), detachedAt: '2026-09-02T00:00:00Z' }]);

    expect(desktopStore.desktops.map((d) => d.id)).toEqual(['d1']);
    expect(desktopStore.activeDesktopId).toBe('d1');
    expect(desktopStore.detachedDesktops.map((d) => d.id)).toEqual(['d2']);
  });

  it('keeps the persisted active desktop when it has processes', () => {
    emit('desktop:restored', {
      desktops: [rd('d1', false, 1), rd('d2', true, 1)]
    });
    // d2 is active and non-empty — it must win even though d1 is first non-empty.
    expect(desktopStore.activeDesktopId).toBe('d2');
  });

  it('redirects to the first non-empty desktop when the persisted active is empty', () => {
    emit('desktop:restored', {
      desktops: [rd('d1', true, 0), rd('d2', false, 2)]
    });
    // d1 is active but empty (stale blank desktop) — land on the non-empty d2.
    expect(desktopStore.activeDesktopId).toBe('d2');
  });

  it('falls back to the persisted active when no desktop has processes', () => {
    emit('desktop:restored', {
      desktops: [rd('d1', false, 0), rd('d2', true, 0)]
    });
    // Nothing has processes — preserve the persisted active rather than jumping to first.
    expect(desktopStore.activeDesktopId).toBe('d2');
  });
});

describe('workspace:error handler', () => {
  beforeEach(() => {
    handlers.clear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    seedDesktop();
    notificationStore.dismissAll();
  });

  it('removes a matching pending remote process from the desktop', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    const desktop = desktopStore.desktops[0];
    expect(desktop.processes).toHaveLength(1);

    emit('workspace:error', { host: 'wsl://Ubuntu', error: 'Connection refused' });

    expect(desktopStore.desktops[0].processes).toHaveLength(0);
  });

  it('does not crash when no pending process exists', () => {
    // Desktop has no processes at all
    expect(desktopStore.desktops[0].processes).toHaveLength(0);

    expect(() => {
      emit('workspace:error', { host: 'wsl://Ubuntu', error: 'Connection refused' });
    }).not.toThrow();
  });

  it('removes only one pending wsl process, not all of them', () => {
    const desktopId = desktopStore.desktops[0].id;

    setupSessionManagers([
      { id: 'sm-wsl-a', connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu' },
      { id: 'sm-wsl-b', connectionKind: 'wsl', connectionUri: 'wsl://Debian' },
    ]);
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl-a');
    desktopStore.createPowerShellProcess(desktopStore.createDesktop(), 'sm-wsl-b');
    const pending = () => desktopStore.desktops.flatMap((d) => d.processes);
    expect(pending()).toHaveLength(2);

    emit('workspace:error', { host: 'wsl://Ubuntu', error: 'Timed out' });

    // Only the one on that host is removed.
    expect(pending().map((p) => p.sessionManagerId)).toEqual(['sm-wsl-b']);
  });

  /**
   * A toast, never `alert()`: the handler runs inside the bus's synchronous fan-out, and a modal
   * alert stalls every later frame — PTY echo included — until someone dismisses it.
   */
  it('raises a toast containing the error text from the payload', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    emit('workspace:error', { host: 'wsl://Ubuntu', error: 'SSH key rejected' });

    const toast = notificationStore.notifications.find((n) => n.title === 'Workspace connection failed');
    expect(toast).toBeDefined();
    expect(toast!.message).toContain('SSH key rejected');
    expect(toast!.severity).toBe('error');
  });
});

/**
 * "Never make a failed reattach delete state." `workspace:error` carries the process id of the
 * tab whose `workspace:openTab` failed — and a restore, or a reconnect rebind, sends that same
 * message for a tab that already has a transcript. Only a stub this page just created, that
 * never connected and holds nothing, may be removed.
 */
describe('a failed connect removes only a fresh stub', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    notificationStore.dismissAll();
    interruptions.reset();
  });

  function processIds() {
    return desktopStore.desktops[0].processes.map((p) => p.id);
  }

  it('removes a stub this page created that never connected', () => {
    seedDesktop();
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopStore.desktops[0].id, 'sm-wsl', 'p-new');

    emit('workspace:error', { host: 'wsl://Ubuntu', processId: 'p-new', error: 'Connection refused' });

    expect(processIds()).toEqual([]);
    expect(interruptions.forOwner('p-new')).toBeUndefined();
  });

  it('keeps a restored tab, marks it failed and reports it with a retry', async () => {
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        processes: [{
          id: 'p-restored', type: 'powershell', name: 'Ubuntu', isForeground: true,
          sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu'
        }]
      }]
    });
    // Let the restore's own connect settle so its bookkeeping does not race the assertion.
    await Promise.resolve();
    await Promise.resolve();
    expect(processIds()).toEqual(['p-restored']);
    mockSend.mockClear();

    emit('workspace:error', { host: 'wsl://Ubuntu', processId: 'p-restored', error: 'Timed out' });
    interruptions.endQuietRecovery();

    expect(processIds()).toEqual(['p-restored']);
    expect(mockSend).not.toHaveBeenCalledWith('desktop:removeProcess', expect.anything());
    expect(desktopStore.desktops[0].processes[0].connectionStatus).toBe('Connection failed: Timed out');
    expect(restoreStatus.connectFailure('p-restored')?.message).toBe('Timed out');
    expect(interruptions.forOwner('p-restored')).toBe('unverified');
  });

  it('says nothing about a failed reconnect that a quiet retry recovers', async () => {
    seedDesktop();
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopStore.desktops[0].id, 'sm-wsl', 'p-live');
    await answerOpen({ sessionId: 'sess-live', name: 'Ubuntu' }, 'p-live');
    notificationStore.dismissAll();

    vi.useFakeTimers();
    try {
      emit('workspace:error', { host: 'wsl://Ubuntu', processId: 'p-live', error: 'Bridge lost' });

      // Inside the quiet window the tab is kept and not yet marked failed.
      expect(processIds()).toEqual(['p-live']);
      expect(desktopStore.desktops[0].processes[0].connectionStatus).not.toBe('Connection failed: Bridge lost');
      expect(restoreStatus.connectFailure('p-live')).toBeUndefined();
      expect(interruptions.forOwner('p-live')).toBeUndefined();

      // The quiet retry rebinds the tab: a NEW open, under its own correlation id...
      mockSend.mockClear();
      await vi.advanceTimersByTimeAsync(QUIET_RETRY_DELAYS_MS[0]);
      expect(mockSend).toHaveBeenCalledWith('workspace:openTab', expect.objectContaining({ processId: 'p-live' }));
      // ...and its answer lands under the same session.
      await answerOpen({ sessionId: 'sess-live', name: 'Ubuntu' }, 'p-live');
      interruptions.endQuietRecovery();

      expect(interruptions.forOwner('p-live')).toBeUndefined();
      expect(restoreStatus.connectFailure('p-live')).toBeUndefined();
      expect(notificationStore.notifications).toHaveLength(0);
    } finally {
      vi.useRealTimers();
    }
  });

  it('keeps a tab created on this page once it has connected', async () => {
    seedDesktop();
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopStore.desktops[0].id, 'sm-wsl', 'p-live');
    await answerOpen({ sessionId: 'sess-live', name: 'Ubuntu' }, 'p-live');

    // A reconnect rebind re-sent workspace:openTab for it, and that failed.
    emit('workspace:error', { host: 'wsl://Ubuntu', processId: 'p-live', error: 'Bridge lost' });
    interruptions.endQuietRecovery();

    expect(processIds()).toEqual(['p-live']);
    expect(interruptions.forOwner('p-live')).toBe('unverified');
    expect(interruptions.reasonFor('sess-live')).toBe('unverified');
  });

  /**
   * One event, one entry. The kept tab's interruption carries the retry and the pane marker; the
   * handler's own "connection failed" toast beside it said the same thing a second time. The
   * interruption itself is the pane marker and the Inbox, so nothing is toasted at all.
   */
  it('records only the interruption for a kept tab, and toasts nothing', async () => {
    seedDesktop();
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopStore.desktops[0].id, 'sm-wsl', 'p-live');
    await answerOpen({ sessionId: 'sess-live', name: 'Ubuntu' }, 'p-live');
    notificationStore.dismissAll();

    emit('workspace:error', { host: 'wsl://Ubuntu', processId: 'p-live', error: 'Bridge lost' });
    interruptions.endQuietRecovery();

    expect(notificationStore.notifications.map((n) => n.title)).toEqual(['Sessions interrupted']);
    expect(notificationStore.toasts).toHaveLength(0);
  });

  it('records only the interruption for a kept local tab on session:error', async () => {
    seedDesktop();
    desktopStore.createPowerShellProcess(desktopStore.desktops[0].id, 'sm-local-x', 'p-live');
    await answerOpen({ sessionId: 'sess-live', name: 'PowerShell' }, 'p-live');
    notificationStore.dismissAll();

    emit('session:error', { error: 'runspace failed', processId: 'p-live' });
    interruptions.endQuietRecovery();

    expect(notificationStore.notifications.map((n) => n.title)).toEqual(['Sessions interrupted']);
  });

  it('still raises the connection-failed toast when the fresh stub is removed', () => {
    seedDesktop();
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopStore.desktops[0].id, 'sm-wsl', 'p-new');
    notificationStore.dismissAll();

    emit('workspace:error', { host: 'wsl://Ubuntu', processId: 'p-new', error: 'Connection refused' });

    expect(processIds()).toEqual([]);
    expect(notificationStore.notifications.map((n) => n.title)).toEqual(['Workspace connection failed']);
  });

  it('keeps a restored local tab on session:error too', async () => {
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        processes: [{ id: 'p-local', type: 'powershell', name: 'PowerShell', isForeground: true }]
      }]
    });
    await Promise.resolve();
    await Promise.resolve();

    emit('session:error', { error: 'runspace failed', processId: 'p-local' });
    interruptions.endQuietRecovery();

    expect(processIds()).toEqual(['p-local']);
    expect(restoreStatus.connectFailure('p-local')).toBeDefined();
  });

  it('clears the failure once the tab session comes up', async () => {
    seedDesktop();
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopStore.desktops[0].id, 'sm-wsl', 'p-live');
    await answerOpen({ sessionId: 'sess-live', name: 'Ubuntu' }, 'p-live');
    emit('workspace:error', { host: 'wsl://Ubuntu', processId: 'p-live', error: 'Bridge lost' });
    interruptions.endQuietRecovery();
    expect(restoreStatus.connectFailure('p-live')).toBeDefined();

    // The retry opens the tab again (its own request) and is answered under the same session
    // id: a "duplicate" reply that still proves life.
    mockSend.mockClear();
    restoreStatus.connectFailure('p-live')!.retry();
    for (let i = 0; i < 10; i++) await Promise.resolve();
    expect(mockSend).toHaveBeenCalledWith('workspace:openTab', expect.objectContaining({ processId: 'p-live' }));
    await answerOpen({ sessionId: 'sess-live', name: 'Ubuntu' }, 'p-live');

    expect(restoreStatus.connectFailure('p-live')).toBeUndefined();
    expect(interruptions.reasonFor('sess-live')).toBeUndefined();
    expect(interruptions.forOwner('p-live')).toBeUndefined();
  });
});

describe('session:error handler', () => {
  beforeEach(() => {
    handlers.clear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    seedDesktop();
    notificationStore.dismissAll();
  });

  it('removes the one pending local tab when the error names none', () => {
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-local-x');
    expect(desktopStore.desktops[0].processes).toHaveLength(1);

    emit('session:error', { error: 'runspace failed' });

    expect(desktopStore.desktops[0].processes).toHaveLength(0);
    const toast = notificationStore.notifications.find((n) => n.title === 'Session failed to start');
    expect(toast?.message).toBe('runspace failed');
  });

  /**
   * Deleting the user's tab is not something to do on a guess. With two local tabs mid-connect
   * the first-match scan was wrong as often as it was right, so an ambiguous error removes
   * nothing — same rule as workspace:error.
   */
  it('refuses to guess between two pending local tabs', () => {
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-local-x');
    desktopStore.createPowerShellProcess(desktopStore.createDesktop(), 'sm-local-x');
    const pending = () => desktopStore.desktops.flatMap((d) => d.processes);
    expect(pending()).toHaveLength(2);

    emit('session:error', { error: 'runspace failed' });

    expect(pending()).toHaveLength(2);
  });

  it('removes exactly the named tab when a processId is given', () => {
    const desktopId = desktopStore.desktops[0].id;
    desktopStore.createPowerShellProcess(desktopId, 'sm-local-x');
    desktopStore.createPowerShellProcess(desktopStore.createDesktop(), 'sm-local-x');
    const pending = () => desktopStore.desktops.flatMap((d) => d.processes);
    const [first, second] = pending();

    emit('session:error', { error: 'runspace failed', processId: second.id });

    expect(pending().map((p) => p.id)).toEqual([first.id]);
  });
});

/**
 * `connection:attach` answers `session:created { desktopId, host }` where `host` is the backend's
 * CONNECTION KEY, not a URI. The tab it creates used to persist `user@host:22` as its source URI
 * and carry no session manager, so the first command typed into it threw inside submit and left
 * a pending block nothing would settle.
 */
describe('a session attached from another connection', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    mockSessionManagers.clear();
    mockCreateSessionManager.mockClear();
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-attached' });
    desktopStore.cleanup();
    desktopStore.initialize();
    seedDesktop();
  });

  it('takes its source from the session manager the backend keys that connection under, and connects its own', async () => {
    const sm = {
      id: 'sm-ssh', connectionKind: 'ssh', connectionUri: 'workspace://box',
      connectionKey: 'andy@box:22', state: 'connected'
    };
    mockSessionManagers.set('sm-ssh', sm);
    mockGetSessionManager.mockImplementation((id: string) => (id === 'sm-ssh' ? sm : undefined));

    desktopStore.adoptAttachedSession({
      sessionId: 'ps-remote-1', sessionKey: 'original-tab-key', name: 'WS: andy@box', host: 'andy@box:22',
      desktopId: 'd1', cwd: '~'
    });
    const proc = foregroundProcess()!;
    expect(proc.source).toEqual({ kind: 'ssh', uri: 'workspace://box', cwd: '~' });
    expect(proc.sessionKey).toBe('original-tab-key');

    // Connected on that host under the ADOPTED session's key — not its own new id, which would
    // build a fresh runspace — so it runs commands in the shell the user attached.
    await Promise.resolve();
    await Promise.resolve();
    expect(mockCreateSessionManager).toHaveBeenCalledWith('ssh', 'workspace://box', undefined, 'original-tab-key');
    expect(foregroundProcess()!.sessionManagerId).toBe('sm-attached');
  });

  it('a key no connected manager answers to opens no tab, rather than one that cannot run anything', async () => {
    const before = desktopStore.desktops[0].processes.length;
    expect(await desktopStore.adoptAttachedSession({
      sessionId: 'ps-remote-2', sessionKey: 'k', name: 'WS: ghost', host: 'ghost@nowhere:22', desktopId: 'd1'
    })).toHaveProperty('refused');
    expect(desktopStore.desktops[0].processes).toHaveLength(before);
    expect(mockCreateSessionManager).not.toHaveBeenCalled();
  });
});

/**
 * A process update copies only what it changes. It used to deep-clone the whole tab — every
 * execution with every output — on every exec event, and hand every block a new object.
 */
describe('updating one execution leaves the others as they were', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        processes: [{ id: 'p1', type: 'powershell', name: 'PowerShell', isForeground: true }]
      }]
    });
  });

  // A block's id keys the console's list and is how every update finds it.
  it('two app messages in the same millisecond have ids of their own', () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    try {
      desktopStore.addSystemInfo('one', 'first');
      desktopStore.addSystemError('two', 'second');
    } finally {
      vi.useRealTimers();
    }
    const [first, second] = desktopStore.executionsForDesktop('d1');
    expect(second.startTime.getTime()).toBe(first.startTime.getTime());
    expect(second.id).not.toBe(first.id);

    desktopStore.updateExecutionRenderState(second.id, { shrunkHeight: '40px' });

    const [firstAfter, secondAfter] = desktopStore.executionsForDesktop('d1');
    expect(firstAfter.renderState).toBeUndefined();
    expect(secondAfter.renderState).toEqual({ shrunkHeight: '40px' });
  });

  it('keeps the identity of every execution the update did not touch', () => {
    desktopStore.addSystemInfo('one', 'first');
    desktopStore.addSystemInfo('two', 'second');
    const [first, second] = desktopStore.executionsForDesktop('d1');
    expect(first.id).not.toBe(second.id);

    desktopStore.updateExecutionRenderState(second.id, { shrunkHeight: '40px' });

    const [firstAfter, secondAfter] = desktopStore.executionsForDesktop('d1');
    expect(firstAfter).toBe(first);
    expect(firstAfter.outputs).toBe(first.outputs);
    expect(secondAfter).not.toBe(second);
    expect(secondAfter.renderState).toEqual({ shrunkHeight: '40px' });
    expect(second.renderState).toBeUndefined();
  });
});

/** Process `i` of desktop d1: its console first, then terminals. */
const paneRow = (i: number, front: number) => ({
  id: `d1-p${i}`, name: `p${i}`, isForeground: i === front,
  ...(i === 0 ? { type: 'powershell', sessionId: 's0' }
    : { type: 'pty', command: 'htop', args: [], daemonProcessId: `dp-${i}`, daemonInstanceId: 'daemon-A' })
});

describe('foregrounding the split partner', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    try { localStorage.clear(); } catch { /* best effort */ }
  });

  it('hands the pane over instead of collapsing the split, whichever route foregrounds it', () => {
    const emit = (type: string, payload: unknown) => handlers.get(type)?.forEach((h) => h(payload));
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'd1', sortOrder: 0, isActive: true,
        processes: [0, 1, 2].map((i) => paneRow(i, 0))
      }]
    });
    desktopStore.splitWith('d1', 'd1-p1');
    expect(desktopStore.splitPairFor('d1')).not.toBeNull();

    // A toast click goes through setForeground (as do tabs and shortcuts), not focusSplitPane.
    desktopStore.foregroundProcess('d1', 'd1-p1');
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('d1-p1');

    const pair = desktopStore.splitPairFor('d1');
    expect(pair).not.toBeNull();
    expect([pair!.main, pair!.split].sort()).toEqual(['d1-p0', 'd1-p1']);
  });
});

describe('splitting beside a partner from a split that is not on screen', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    try { localStorage.clear(); } catch { /* best effort */ }
  });

  it('shows the foreground beside it instead of doing nothing', () => {
    const emit = (type: string, payload: unknown) => handlers.get(type)?.forEach((h) => h(payload));
    // An earlier split of p0 and p1, stored; the foreground is a later terminal, p2.
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'd1', sortOrder: 0, isActive: true,
        processes: [0, 1, 2].map((i) => paneRow(i, 2)),
        attachments: [{ id: 'panes:d1', kind: 'panes', payload: { layout: splitPane(null, 'd1-p0', 'd1-p1', { dir: 'h' }) } }]
      }]
    });
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('d1-p2');
    expect(desktopStore.splitPairFor('d1')).toBeNull();

    // Ctrl+Alt+S: the partner after p2 is p0, a pane of the stored split.
    desktopStore.toggleSplit('d1');
    const pair = desktopStore.splitPairFor('d1');
    expect(pair).not.toBeNull();
    expect([pair!.main, pair!.split].sort()).toEqual(['d1-p0', 'd1-p2']);
  });

  it('Ctrl+Alt+S passes over a docked process, and does nothing when all the others are docked', async () => {
    const { dockStore } = await import('./dock.svelte');
    const emit = (type: string, payload: unknown) => handlers.get(type)?.forEach((h) => h(payload));
    emit('desktop:restored', {
      desktops: [{ id: 'd1', name: 'd1', sortOrder: 0, isActive: true, processes: [0, 1, 2].map((i) => paneRow(i, 0)) }]
    });
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('d1-p0');
    desktopStore.dockProcess('d1', 'd1-p1');

    desktopStore.toggleSplit('d1');
    expect(desktopStore.splitPairFor('d1')).toEqual({ main: 'd1-p0', split: 'd1-p2' });

    desktopStore.toggleSplit('d1');
    desktopStore.dockProcess('d1', 'd1-p2');
    desktopStore.toggleSplit('d1');
    expect(desktopStore.splitPairFor('d1')).toBeNull();
    expect(desktopStore.desktops[0].paneLayout ?? null).toBeNull();
    dockStore.cleanup();
  });
});

describe("a pane header's Split right / Split down", () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    try { localStorage.clear(); } catch { /* best effort */ }
  });

  function restoreTwoShells() {
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'd1', sortOrder: 0, isActive: true,
        processes: [0, 1].map((i) => paneRow(i, 1)),
        attachments: [{ id: 'panes:d1', kind: 'panes', payload: { layout: splitPane(null, 'd1-p0', 'd1-p1', { dir: 'h' }) } }]
      }]
    });
  }

  it('going to a pane hidden by another one\'s zoom shows every pane again', () => {
    restoreTwoShells();
    desktopStore.togglePaneZoom('d1', 'd1-p1');
    desktopStore.foregroundProcess('d1', 'd1-p1');
    expect(desktopStore.visiblePaneLayout('d1')!.zoomed).toBe('d1-p1');
    desktopStore.foregroundProcess('d1', 'd1-p0');
    expect(desktopStore.visiblePaneLayout('d1')!.zoomed).toBeNull();
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('d1-p0');
  });

  it('a zoom from before another process took the front does not hide the pane gone to', () => {
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'd1', sortOrder: 0, isActive: true,
        processes: [0, 1, 2].map((i) => paneRow(i, 1)),
        attachments: [{ id: 'panes:d1', kind: 'panes', payload: { layout: splitPane(null, 'd1-p0', 'd1-p1', { dir: 'h' }) } }]
      }]
    });
    desktopStore.togglePaneZoom('d1', 'd1-p1');
    desktopStore.foregroundProcess('d1', 'd1-p2');
    expect(desktopStore.visiblePaneLayout('d1')).toBeNull();
    desktopStore.foregroundProcess('d1', 'd1-p0');
    expect(desktopStore.visiblePaneLayout('d1')!.zoomed).toBeNull();
  });

  it('going to a terminal shows its own tab, whatever tab its pane was on; bringing its process forward leaves the tab', () => {
    restoreTwoShells();
    const viewer = processTabKey('d1-viewer');
    const shown = () => paneTabs.active('d1', 'd1-p0', [CLI_TAB, viewer]);
    paneTabs.select('d1', 'd1-p0', viewer);
    desktopStore.foregroundProcess('d1', 'd1-p0');
    expect(shown()).toBe(viewer);
    desktopStore.goToTerminal('d1', 'd1-p0');
    expect(shown()).toBe(CLI_TAB);
    expect(desktopStore.desktops[0].foregroundProcessId).toBe('d1-p0');
  });

  it('halves the pane it was pressed on — not the focused one — and focuses the new terminal, as split-window does', () => {
    restoreTwoShells();
    setupSessionManager('sm-new', 'local', null);
    const id = desktopStore.createPtyProcess('d1', undefined, undefined, 'sm-new', { beside: 'd1-p0', split: { dir: 'v' } });

    const layout = desktopStore.visiblePaneLayout('d1')!;
    expect(layout).not.toBeNull();
    // p0's half is split top/bottom; p1 keeps its own half.
    expect(layout.root).toMatchObject({
      kind: 'split', dir: 'h',
      children: [
        { kind: 'split', dir: 'v', children: [{ kind: 'leaf', id: 'd1-p0' }, { kind: 'leaf', id }] },
        { kind: 'leaf', id: 'd1-p1' }
      ]
    });
    expect(desktopStore.desktops[0].foregroundProcessId).toBe(id);
    // The layout is the desktop's `panes` attachment on the daemon, the record tmux's splits write.
    expect(mockSend).toHaveBeenCalledWith('desktop:recordAttachment', expect.objectContaining({
      desktopId: 'd1', kind: 'panes', payload: { layout }
    }));
  });

  it('leaves the front where it is when another command was submitted before the pane came up', async () => {
    const { centerFocus } = await import('./center-focus.svelte');
    restoreTwoShells();
    setupSessionManager('sm-new', 'local', null);
    try {
      centerFocus.noteSubmit('d1');
      const place = { beside: 'd1-p1', split: { dir: 'h' as const } };
      const late = desktopStore.createPtyProcess('d1', undefined, undefined, 'sm-new', { ...place, submittedAt: Date.now() - 5_000 });
      expect(desktopStore.visiblePaneLayout('d1')!.root).toMatchObject({
        children: [{ id: 'd1-p0' }, { id: 'd1-p1' }, { id: late }]
      });
      expect(desktopStore.desktops[0].foregroundProcessId).toBe('d1-p1');
      // Also when the later command was typed in another shell than the pane opens beside.
      desktopStore.createPtyProcess('d1', undefined, undefined, 'sm-new', { ...place, beside: 'd1-p0', submittedAt: Date.now() - 5_000 });
      expect(desktopStore.desktops[0].foregroundProcessId).toBe('d1-p1');
      // The last command's own pane comes up in front.
      const last = desktopStore.createPtyProcess('d1', undefined, undefined, 'sm-new', { ...place, submittedAt: Date.now() });
      expect(desktopStore.desktops[0].foregroundProcessId).toBe(last);
    } finally {
      centerFocus.reset();
    }
  });

  it('splits a process shown alone into a layout of two, the new terminal on the right', () => {
    emit('desktop:restored', {
      desktops: [{ id: 'd1', name: 'd1', sortOrder: 0, isActive: true,
        processes: [{ id: 'd1-p0', sessionId: 's0', type: 'powershell', name: 'PowerShell', isForeground: true }] }]
    });
    setupSessionManager('sm-new', 'local', null);
    const id = desktopStore.createPtyProcess('d1', undefined, undefined, 'sm-new', { beside: 'd1-p0', split: { dir: 'h' } });
    expect(desktopStore.visiblePaneLayout('d1')!.root).toMatchObject({
      kind: 'split', dir: 'h', children: [{ kind: 'leaf', id: 'd1-p0' }, { kind: 'leaf', id }]
    });
    expect(desktopStore.desktops[0].foregroundProcessId).toBe(id);
  });
});

/**
 * A process of its own folded into a pane's tab group (model `pane-tabs`): drawn as that pane's tab, never as a
 * pane, never the front — asking for it in front shows its pane with its tab selected — and let go when it leaves.
 */
describe('a browser, viewer or agent folded into a pane as a tab', () => {
  beforeEach(async () => {
    handlers.clear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    seedDesktop();
    (await import('./pane-tabs.svelte')).paneTabs.reset();
  });

  async function setup() {
    const { paneTabs } = await import('./pane-tabs.svelte');
    const peel = await import('./pane-tab-peel');
    const { processTabKey } = await import('$lib/utils/pane-tabs');
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManagers([{ id: 'sm-a', connectionKind: 'local', connectionUri: 'local://' }]);
    desktopStore.createPowerShellProcess(desktopId, 'sm-a');
    const host = foregroundProcess()!.id;
    const page = desktopStore.addViewerProcess(desktopId, { id: 'viewer-1', path: '/srv/report.md', name: 'report.md' }, { beside: host })!;
    const d = () => desktopStore.desktops.find((x) => x.id === desktopId)!;
    return { paneTabs, peel, processTabKey, desktopId, host, page, d };
  }

  it('folding takes the page out of the layout and shows its host with the page\'s tab in front', async () => {
    const { paneTabs, peel, processTabKey, desktopId, host, page, d } = await setup();
    expect(peel.foldRefusal(desktopId, page, host)).toBeNull();
    expect(peel.foldIntoTabs(desktopId, page, host)).toBe(true);
    expect(paneTabs.foldedHostOf(desktopId, page)).toBe(host);
    expect(d().foregroundProcessId).toBe(host);
    expect(leavesOf(desktopStore.visiblePaneLayout(desktopId))).not.toContain(page);
    expect(paneTabs.active(desktopId, host, ['cli', processTabKey(page)])).toBe(processTabKey(page));
  });

  it('asking for a folded page in front (a sidebar click) shows its pane with its tab selected', async () => {
    const { paneTabs, peel, processTabKey, desktopId, host, page, d } = await setup();
    peel.foldIntoTabs(desktopId, page, host);
    paneTabs.select(desktopId, host, 'cli');
    desktopStore.foregroundProcess(desktopId, page);
    expect(d().foregroundProcessId).toBe(host);
    expect(paneTabs.active(desktopId, host, ['cli', processTabKey(page)])).toBe(processTabKey(page));
  });

  it('peeling a folded page makes it a pane beside its host again; removing it lets the group go', async () => {
    const { paneTabs, peel, processTabKey, desktopId, host, page } = await setup();
    peel.foldIntoTabs(desktopId, page, host);
    expect(peel.peelTab(desktopId, host, processTabKey(page), 'pane-right')).toBe(page);
    expect(paneTabs.isFolded(desktopId, page)).toBe(false);
    expect(leavesOf(desktopStore.visiblePaneLayout(desktopId))).toEqual(expect.arrayContaining([host, page]));
    peel.foldIntoTabs(desktopId, page, host);
    desktopStore.removeProcess(desktopId, page);
    expect(paneTabs.foldedOf(desktopId, host)).toEqual([]);
  });

  it('a peeled-out panel can be moved straight to the dock or another desktop', async () => {
    const { peel, desktopId, host } = await setup();
    const panel = desktopStore.addPanelProcess(desktopId, { key: 'widget:w', name: 'Usage', host }, { beside: host })!;
    desktopStore.createDesktop();
    const other = desktopStore.activeDesktopId!;
    desktopStore.setActiveDesktop(desktopId);
    expect(peel.moveTargets(panel).map((t) => t.id)).toEqual(['dock', `desktop:${other}`, 'new-desktop']);
    peel.moveTo(panel, `desktop:${other}`);
    expect(desktopStore.desktops.find((d) => d.id === other)!.processes.map((p) => p.id)).toContain(panel);
  });

  it('offers a console the dock only: it stays on its desktop, and no empty desktop is made for it', async () => {
    const { peel, desktopId } = await setup();
    desktopStore.createPowerShellProcess(desktopId, 'sm-1');
    const cli = desktopStore.desktops.find((d) => d.id === desktopId)!.processes.find((p) => p.type === 'powershell')!.id;
    const before = desktopStore.desktops.length;
    expect(peel.moveTargets(cli).map((t) => t.id)).toEqual(['dock']);
    peel.moveTo(cli, 'new-desktop');
    expect(desktopStore.desktops).toHaveLength(before);
    expect(desktopStore.desktops.find((d) => d.id === desktopId)!.processes.map((p) => p.id)).toContain(cli);
  });

  it('two windows that peel the same panel make one tile: its id is the panel\'s, not the window\'s', async () => {
    const { desktopId, host } = await setup();
    const peelIt = () => desktopStore.addPanelProcess(desktopId, { key: 'widget:w', name: 'Usage', host }, { beside: host })!;
    const first = peelIt();
    // The second window has not heard of the first's tile when it makes its own.
    desktopStore.removeProcess(desktopId, first);
    const second = peelIt();
    expect(second).toBe(first);
    desktopStore.remote.addPanel(desktopId, { id: first, name: 'Usage', command: 'widget:w', sessionKey: host });
    const tiles = desktopStore.desktops.flatMap((d) => d.processes).filter((p) => p.type === 'panel');
    expect(tiles).toHaveLength(1);
    expect(desktopStore.addPanelProcess(desktopId, { key: 'widget:other', name: 'Other', host }, { beside: host })).not.toBe(first);
  });

  it('refuses what cannot be a tab: a terminal, itself, a page into another page', async () => {
    const { peel, desktopId, host, page } = await setup();
    expect(peel.foldRefusal(desktopId, host, page)).not.toBeNull();
    expect(peel.foldRefusal(desktopId, page, page)).not.toBeNull();
    const other = desktopStore.addViewerProcess(desktopId, { id: 'viewer-2', path: '/srv/b.md', name: 'b.md' }, { beside: host })!;
    expect(peel.foldRefusal(desktopId, page, other)).not.toBeNull();
  });

  it('a page opened beside a pane that already has tabs joins them, in front; beside a plain pane it is a pane', async () => {
    const { paneTabs, desktopId, host, page, d } = await setup();
    expect(paneTabs.isFolded(desktopId, page), 'beside a pane with no tabs: a pane of its own, as before').toBe(false);
    paneTabs.see(desktopId, host, ['cli', 'surface:proc-1:usage']);
    const next = desktopStore.addViewerProcess(desktopId, { id: 'viewer-3', path: '/srv/c.md', name: 'c.md' }, { beside: host })!;
    expect(paneTabs.foldedHostOf(desktopId, next)).toBe(host);
    expect(d().foregroundProcessId).toBe(host);
  });

  it('docking a folded page takes it out of the tabs: it is on the dock, in one place', async () => {
    const { paneTabs, peel, desktopId, host, page } = await setup();
    peel.foldIntoTabs(desktopId, page, host);
    desktopStore.dockProcess(desktopId, page);
    expect(paneTabs.isFolded(desktopId, page)).toBe(false);
  });

  it('closing the pane that holds a folded page hands the page the front, never hides it', async () => {
    const { paneTabs, peel, desktopId, host, page, d } = await setup();
    peel.foldIntoTabs(desktopId, page, host);
    desktopStore.removeProcess(desktopId, host);
    expect(paneTabs.isFolded(desktopId, page)).toBe(false);
    expect(d().foregroundProcessId).toBe(page);
  });

  it('a fold whose pane is gone (another window moved it) hides nothing', async () => {
    const { paneTabs, desktopId, host, page, d } = await setup();
    paneTabs.fold(desktopId, 'gone-host', page, { select: true });
    desktopStore.foregroundProcess(desktopId, page);
    expect(d().foregroundProcessId).toBe(page);
    expect(leavesOf(desktopStore.visiblePaneLayout(desktopId)).length).toBeGreaterThan(0);
    void host;
  });

  it('tiling or dropping a folded page as a pane takes it out of the tabs', async () => {
    const { paneTabs, peel, desktopId, host, page } = await setup();
    peel.foldIntoTabs(desktopId, page, host);
    desktopStore.tileProcess(desktopId, page);
    expect(paneTabs.isFolded(desktopId, page)).toBe(false);
    peel.foldIntoTabs(desktopId, page, host);
    desktopStore.dropProcessOnPane(desktopId, page, desktopId, host, { dir: 'h' } as never);
    expect(paneTabs.isFolded(desktopId, page)).toBe(false);
  });
});

