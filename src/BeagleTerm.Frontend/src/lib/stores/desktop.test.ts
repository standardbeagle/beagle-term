import { describe, it, expect, vi, beforeEach } from 'vitest';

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
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    reconnect: vi.fn(),
  }
}));

function emit(type: string, payload: unknown) {
  const set = handlers.get(type);
  if (set) set.forEach((h) => h(payload));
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
import type { DesktopProcess } from '$lib/types/desktop';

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

  it('session:created clears the pending state (sessionId gets set)', () => {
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

    emit('session:created', {
      sessionId: 'sess-123',
      name: 'PowerShell',
      host: 'wsl://Ubuntu'
    });

    expect(foregroundProcess()!.sessionId).toBe('sess-123');
  });

  it('connectionStatus getter returns null when no foreground process', () => {
    expect(foregroundProcess()).toBeNull();
  });

  it('connectionStatus getter returns null when foreground process has sessionId', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    emit('workspace:progress', {
      host: 'wsl://Ubuntu',
      stage: 'ready',
      message: 'Ready'
    });

    emit('session:created', {
      sessionId: 'sess-456',
      name: 'PowerShell',
      host: 'wsl://Ubuntu'
    });

    const proc = foregroundProcess()!;
    expect(proc.sessionId).toBe('sess-456');

    // Once sessionId is set, subsequent workspace:progress messages
    // won't match this process (handler requires !p.sessionId).
    emit('workspace:progress', {
      host: 'wsl://Ubuntu',
      stage: 'late',
      message: 'This should not apply'
    });

    // connectionStatus stays at the value set before session:created
    expect(proc.connectionStatus).toBe('Ready');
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

describe('session:created host matching', () => {
  beforeEach(() => {
    handlers.clear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
    seedDesktop();
  });

  it('remote session with host matches correct pending process by URI', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-ssh', 'ssh', 'ssh://my-server');
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    emit('session:created', {
      sessionId: 'sess-remote-1',
      name: 'PowerShell',
      host: 'ssh://my-server'
    });

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.sessionId).toBe('sess-remote-1');
  });

  it('local session (no host) matches local pending process by connectionKind', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-local', 'local', null);
    desktopStore.createPowerShellProcess(desktopId, 'sm-local');

    emit('session:created', {
      sessionId: 'sess-local-1',
      name: 'PowerShell'
    });

    const proc = foregroundProcess();
    expect(proc).not.toBeNull();
    expect(proc!.sessionId).toBe('sess-local-1');
  });

  it('does not match process that already has sessionId', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-local', 'local', null);
    desktopStore.createPowerShellProcess(desktopId, 'sm-local');

    // First session:created assigns the sessionId
    emit('session:created', { sessionId: 'sess-first', name: 'PowerShell' });
    expect(foregroundProcess()!.sessionId).toBe('sess-first');

    // Second session:created should not overwrite the already-matched process
    emit('session:created', { sessionId: 'sess-second', name: 'PowerShell' });
    expect(foregroundProcess()!.sessionId).toBe('sess-first');
  });

  it('multiple pending processes -- matches the right one by URI', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManagers([
      { id: 'sm-alpha', connectionKind: 'ssh', connectionUri: 'ssh://host-alpha' },
      { id: 'sm-beta', connectionKind: 'ssh', connectionUri: 'ssh://host-beta' },
    ]);
    desktopStore.createPowerShellProcess(desktopId, 'sm-alpha');
    desktopStore.createPowerShellProcess(desktopId, 'sm-beta');

    // Create session for host-beta specifically
    emit('session:created', {
      sessionId: 'sess-beta',
      name: 'PowerShell',
      host: 'ssh://host-beta'
    });

    const desktop = desktopStore.desktops[0];
    const betaProc = desktop.processes.find((p) => p.sessionManagerId === 'sm-beta');
    const alphaProc = desktop.processes.find((p) => p.sessionManagerId === 'sm-alpha');

    expect(betaProc!.sessionId).toBe('sess-beta');
    expect(alphaProc!.sessionId).toBeUndefined();
  });

  it('no matching process -- no crash, no mutation', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-ssh', 'ssh', 'ssh://existing-host');
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    const processesBefore = desktopStore.desktops[0].processes.map((p) => ({
      id: p.id,
      sessionId: p.sessionId
    }));

    // Emit with a host that does not match any pending process
    expect(() => {
      emit('session:created', {
        sessionId: 'sess-orphan',
        name: 'PowerShell',
        host: 'ssh://unknown-host'
      });
    }).not.toThrow();

    const processesAfter = desktopStore.desktops[0].processes.map((p) => ({
      id: p.id,
      sessionId: p.sessionId
    }));

    expect(processesAfter).toEqual(processesBefore);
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

  it('does NOT match process with sessionId already set', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-ssh', 'ssh', 'ssh://my-server');
    desktopStore.createPowerShellProcess(desktopId, 'sm-ssh');

    // Assign sessionId via session:created
    emit('session:created', {
      sessionId: 'sess-assigned',
      name: 'PowerShell',
      host: 'ssh://my-server'
    });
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
    desktopStore.backgroundProcess(desktopId, proc!.id);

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
});

describe('desktop:restored focus selection', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockGetSessionManager.mockReset();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  /** A restored desktop with optional processes. */
  function rd(id: string, isActive: boolean, processCount: number) {
    const processes = Array.from({ length: processCount }, (_, i) => ({
      id: `${id}-p${i}`, type: 'powershell', name: 'PowerShell', isForeground: i === 0
    }));
    return { id, name: id, sortOrder: 0, isActive, processes };
  }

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
    vi.stubGlobal('alert', vi.fn());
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
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl-b');

    expect(desktopStore.desktops[0].processes).toHaveLength(2);

    emit('workspace:error', { host: 'wsl://Ubuntu', error: 'Timed out' });

    // Only one removed -- the handler uses break after the first match
    expect(desktopStore.desktops[0].processes).toHaveLength(1);
  });

  it('shows an alert containing the error text from the payload', () => {
    const desktopId = desktopStore.desktops[0].id;
    setupSessionManager('sm-wsl', 'wsl', 'wsl://Ubuntu');
    desktopStore.createPowerShellProcess(desktopId, 'sm-wsl');

    emit('workspace:error', { host: 'wsl://Ubuntu', error: 'SSH key rejected' });

    expect(globalThis.alert).toHaveBeenCalledWith(
      'Workspace connection failed: SSH key rejected'
    );
  });
});
