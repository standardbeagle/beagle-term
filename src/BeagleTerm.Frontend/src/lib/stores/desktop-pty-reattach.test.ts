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
 *   3. survivors are reattached; a session that genuinely EXITED is forgotten, while one lost
 *      to a daemon restart is kept and reported as an interruption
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
import { interruptions } from './interruptions.svelte';

/** Restores one WSL desktop that had inline-PTY attachments recorded against it. */
function restoreWslDesktopWithPtys(
  ptySessions: Array<{
    sessionId: string;
    command: string;
    ownerProcessId?: string | null;
    daemonInstanceId?: string | null;
  }>
) {
  // One list, discriminated by kind — see the partition in restoreDesktops.
  const attachments = ptySessions.map((p) => ({
    id: p.sessionId,
    kind: 'pty',
    command: p.command,
    ownerProcessId: p.ownerProcessId,
    daemonInstanceId: p.daemonInstanceId,
  }));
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
      attachments,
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
    interruptions.reset();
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

  // Back-compat: rows written before daemons reported an instance id carry no owner, so a
  // restart cannot be proven and the original forget-on-missing behaviour stands.
  it('forgets a recorded PTY with no known owning daemon whose process is gone', async () => {
    restoreWslDesktopWithPtys([{ sessionId: 'p-gone', command: 'top', ownerProcessId: 'proc-ps' }]);
    await Promise.resolve();
    await Promise.resolve();

    emit('sm:processes', { sessionManagerId: 'sm-wsl', processes: [] });

    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'p-gone' });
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
    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
  });

  it('forgets a session that exited under the SAME daemon', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-wsl', daemonInstanceId: 'daemon-A' });
    restoreWslDesktopWithPtys([
      { sessionId: 'p-exited', command: 'top', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A' }
    ]);
    await Promise.resolve();
    await Promise.resolve();

    emit('sm:processes', { sessionManagerId: 'sm-wsl', processes: [] });

    // Same daemon, session absent => it really exited. Forgetting is correct; otherwise dead
    // tiles accumulate on every restore.
    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'p-exited' });
    expect(interruptions.interruptions).toHaveLength(0);
  });

  it('KEEPS a session lost to a daemon restart, and reports the interruption', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-wsl', daemonInstanceId: 'daemon-B' });
    restoreWslDesktopWithPtys([
      { sessionId: 'p-lost', command: 'htop', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A' }
    ]);
    await Promise.resolve();
    await Promise.resolve();

    emit('sm:processes', { sessionManagerId: 'sm-wsl', processes: [] });

    // Different daemon => every session died with the old one. Deleting the linkage here is what
    // silently eroded a desktop's contents to nothing across restarts.
    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    expect(interruptions.reasonFor('p-lost')).toBe('daemon-restarted');

    const reported = interruptions.interruptions;
    expect(reported).toHaveLength(1);
    expect(reported[0].sessionIds).toEqual(['p-lost']);
    expect(reported[0].sessionManagerId).toBe('sm-wsl');

    // A tombstone renders where the terminal was. Keeping the record but showing nothing would
    // leave the pane silently missing, which is the behaviour this change exists to remove.
    const outputs = desktopStore.executionsForDesktop('d1').flatMap((e) => e.outputs);
    const marker = outputs.find((o: any) => o.type === 'error');
    expect(marker).toBeDefined();
    expect((marker as any).message).toContain('session lost');
    expect((marker as any).message).toContain('htop');
    // ...and it is NOT a live terminal.
    expect(outputs.some((o: any) => o.type === 'pty')).toBe(false);
  });

  it('separates exits from casualties in the same restore', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-wsl', daemonInstanceId: 'daemon-B' });
    restoreWslDesktopWithPtys([
      { sessionId: 'p-lost', command: 'htop', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A' },
      { sessionId: 'p-exited', command: 'top', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-B' }
    ]);
    await Promise.resolve();
    await Promise.resolve();

    emit('sm:processes', { sessionManagerId: 'sm-wsl', processes: [] });

    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'p-exited' }]);
    expect(interruptions.reasonFor('p-lost')).toBe('daemon-restarted');
    expect(interruptions.reasonFor('p-exited')).toBeUndefined();
  });

  // The record side of the same contract: without stamping the owning daemon here, restore has
  // nothing to compare against and every casualty looks like an ordinary exit again.
  //
  // Driven through a real reattach so the execution is genuinely bound to its process — an
  // earlier version of this test called a store method that does not exist, hit its own guard,
  // and asserted nothing while reporting green.
  it('stamps the owning daemon when a session is recorded', async () => {
    mockGetSessionManager.mockReturnValue({ id: 'sm-wsl', daemonInstanceId: 'daemon-A' });
    restoreWslDesktopWithPtys([
      { sessionId: 'p-top', command: 'top', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A' }
    ]);
    await Promise.resolve();
    await Promise.resolve();

    emit('sm:processes', {
      sessionManagerId: 'sm-wsl',
      processes: [{ id: 'p-top', kind: 'pty', state: 'running', name: 'top' }]
    });

    const executions = desktopStore.executionsForDesktop('d1');
    expect(executions.length).toBeGreaterThan(0);
    const executionId = executions[0].id;

    mockSend.mockClear();
    desktopStore.recordInlinePtySession(executionId, 'p-top');

    const recorded = sent('desktop:recordAttachment');
    expect(recorded).toHaveLength(1);
    expect(recorded[0]).toMatchObject({
      id: 'p-top',
      kind: 'pty',
      daemonInstanceId: 'daemon-A'
    });
  });

  it('a desktop with no recorded PTYs never queries the session manager', async () => {
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();

    expect(sent('sm:list-processes')).toHaveLength(0);
  });
});
