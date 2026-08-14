import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * Inline PTY reattach across a reload.
 *
 * A PTY started from the prompt lives inside an execution block, not as a desktop
 * process, so `desktop_processes` never recorded it and a reload dropped the terminal
 * even though the session server still owned the session. These tests pin the
 * contract that closes that gap:
 *
 *   1. creating an inline PTY records desktop → session with the backend
 *   2. restore asks the session manager which recorded sessions are still alive
 *   3. survivors are reattached; casualties are forgotten, not resurrected
 *   4. the reattached process is adopted with ITS OWN session manager, so a remote
 *      terminal's input never routes to the default (usually local) host
 */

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

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

const mockGetSessionManager = vi.fn();
const mockCreateSessionManager = vi.fn((..._args: any[]) =>
  Promise.resolve({ sessionManagerId: 'sm-wsl' })
);
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    get sessionManagers() { return new Map(); },
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    adoptSessionManager: vi.fn(),
    reconnect: vi.fn(),
  }
}));

const mockAdoptProcess = vi.fn();
vi.mock('$lib/stores/process.svelte', () => ({
  processStore: {
    adoptProcess: (...args: unknown[]) => mockAdoptProcess(...args),
    foregroundProcess: vi.fn(),
    onOutput: vi.fn(() => () => {}),
  }
}));

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function sent(type: string) {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

import { desktopStore } from './desktop.svelte';

/** Restores one WSL desktop that had `ptySessions` recorded against it. */
function restoreWslDesktopWithPtys(
  ptySessions: Array<{ sessionId: string; command: string; ownerProcessId?: string | null }>
) {
  emit('desktop:restored', {
    desktops: [{
      id: 'd1',
      name: 'Desktop 1',
      sortOrder: 0,
      isActive: true,
      foregroundProcessId: 'proc-ps',
      processes: [{
        id: 'proc-ps',
        name: 'PowerShell',
        type: 'powershell',
        state: 'running',
        isForeground: true,
        sourceKind: 'wsl',
        sourceUri: 'wsl://Ubuntu-24.04',
      }],
      ptySessions,
    }]
  });
}

describe('inline PTY reattach on restore', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockAdoptProcess.mockClear();
    mockGetSessionManager.mockReset();
    mockCreateSessionManager.mockClear();
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-wsl' });
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  it('asks the restored desktop\'s session manager which recorded PTYs survived', async () => {
    restoreWslDesktopWithPtys([{ sessionId: 'p-top', command: 'top', ownerProcessId: 'proc-ps' }]);
    await Promise.resolve();
    await Promise.resolve();

    const listCalls = sent('sm:list-processes');
    expect(listCalls).toContainEqual({ sessionManagerId: 'sm-wsl' });
  });

  it('reattaches a survivor into the owning desktop process', async () => {
    restoreWslDesktopWithPtys([{ sessionId: 'p-top', command: 'top', ownerProcessId: 'proc-ps' }]);
    await Promise.resolve();
    await Promise.resolve();

    emit('sm:processes', {
      sessionManagerId: 'sm-wsl',
      processes: [{ id: 'p-top', kind: 'pty', state: 'running', name: 'top' }]
    });

    // Adopted against its own session manager, not the default one.
    expect(mockAdoptProcess).toHaveBeenCalledWith('p-top', 'sm-wsl', 'top');

    const executions = desktopStore.executionsForDesktop('d1');
    const ptyOutput = executions.flatMap((e) => e.outputs).find((o: any) => o.type === 'pty');
    expect(ptyOutput).toBeDefined();
    expect((ptyOutput as any).attachSessionId).toBe('p-top');
    expect((ptyOutput as any).sessionManagerId).toBe('sm-wsl');
  });

  it('forgets a recorded PTY whose process died while the GUI was away', async () => {
    restoreWslDesktopWithPtys([{ sessionId: 'p-gone', command: 'top', ownerProcessId: 'proc-ps' }]);
    await Promise.resolve();
    await Promise.resolve();

    emit('sm:processes', { sessionManagerId: 'sm-wsl', processes: [] });

    expect(sent('desktop:forgetPtySession')).toContainEqual({ sessionId: 'p-gone' });
    expect(mockAdoptProcess).not.toHaveBeenCalled();
    const executions = desktopStore.executionsForDesktop('d1');
    expect(executions.flatMap((e) => e.outputs).some((o: any) => o.type === 'pty')).toBe(false);
  });

  it('ignores another session manager\'s process list', async () => {
    restoreWslDesktopWithPtys([{ sessionId: 'p-top', command: 'top', ownerProcessId: 'proc-ps' }]);
    await Promise.resolve();
    await Promise.resolve();

    // A concurrently-restoring SSH desktop's reply must not settle this one —
    // sm.listProcesses itself returns only { processes }, which is why the GUI
    // stamps sessionManagerId onto the event.
    emit('sm:processes', {
      sessionManagerId: 'sm-ssh',
      processes: [{ id: 'p-other', kind: 'pty', state: 'running', name: 'htop' }]
    });

    expect(mockAdoptProcess).not.toHaveBeenCalled();
    expect(sent('desktop:forgetPtySession')).toHaveLength(0);
  });

  it('a desktop with no recorded PTYs never queries the session manager', async () => {
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();

    expect(sent('sm:list-processes')).toHaveLength(0);
  });
});
