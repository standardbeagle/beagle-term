import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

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
  discardQueued: vi.fn(),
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
    // Scoped connect-progress text (see session-manager.svelte.ts): the desktop facade reads it
    // per session rather than as one global string, so the mock must answer per session too.
    connectingMessageFor: () => null,
    get sessionManagers() { return new Map(); },
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
    getCwd: () => '/work/proj',
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    managersOn: () => [],
    adoptSessionManager: vi.fn(),
    reconnect: vi.fn(),
  }
}));

// The host's launch of a typed line (`pty:resolveLaunch`): unanswered by default, so a restart
// of an argv-less record runs the typed words, as it does against a daemon that predates it.
const mockResolveLaunch = vi.fn(async (..._a: unknown[]): Promise<string[] | null> => null);
vi.mock('./launch', async () => ({
  ...(await vi.importActual<typeof import('./launch')>('./launch')),
  resolveLaunch: (...a: unknown[]) => mockResolveLaunch(...a)
}));

const mockAdoptProcess = vi.fn();
const mockSpawnProcess = vi.fn((..._args: unknown[]) => `spawn-${mockSpawnProcess.mock.calls.length}`);
vi.mock('$lib/stores/process.svelte', () => ({
  processStore: {
    adoptProcess: (...args: unknown[]) => mockAdoptProcess(...args),
    foregroundProcess: vi.fn(),
    onOutput: vi.fn(() => () => {}),
    // A restart of a cut-off terminal is spawned by the store at once (spawnInlineNow), not by its block on mount.
    spawnProcess: (...args: unknown[]) => mockSpawnProcess(...args),
  }
}));

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function sent(type: string) {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

/**
 * Answers the latest session open this page sent for `processId`, under that request's
 * correlation id -- the only `session:created` a page binds. Resolves once it has settled.
 */
async function answerOpen(processId: string, fields: Record<string, unknown>) {
  const request = [...mockSend.mock.calls].reverse()
    .find(([t, p]) => (t === 'createSession' || t === 'workspace:openTab')
      && (p as { processId?: string }).processId === processId)?.[1] as { correlationId: string } | undefined;
  if (!request) throw new Error(`no session open was sent for ${processId}`);
  emit('session:created', { ...fields, processId, correlationId: request.correlationId });
  for (let i = 0; i < 5; i++) await Promise.resolve();
}

import { desktopStore } from './desktop.svelte';
import { consoleStore } from './console.svelte';
import { taskStore } from './tasks.svelte';
import { widgetPanelStore } from './widget-panels.svelte';
import { RESTART_OWNER_GONE } from './inline-pty-restart';
import { interruptions, QUIET_RETRY_DELAYS_MS } from './interruptions.svelte';
import { onConnectionChange } from '$lib/stores/messages';

// Ends the requests a test leaves open, which would otherwise run out during a later test or file.
afterEach(() => desktopStore.cleanup());

/** Restores one WSL desktop that had inline-PTY attachments recorded against it. */
function restoreWslDesktopWithPtys(
  ptySessions: Array<{
    sessionId: string;
    command: string;
    ownerProcessId?: string | null;
    daemonInstanceId?: string | null;
    payload?: Record<string, unknown> | null;
  }>
) {
  // One list, discriminated by kind — see the partition in restoreDesktops.
  const attachments = ptySessions.map((p) => ({
    id: p.sessionId,
    kind: 'pty',
    command: p.command,
    ownerProcessId: p.ownerProcessId,
    daemonInstanceId: p.daemonInstanceId,
    payload: p.payload,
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
    consoleStore._reset();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  it('asks the restored desktop\'s session manager which recorded PTYs survived', async () => {
    restoreWslDesktopWithPtys([{ sessionId: 'p-top', command: 'top', ownerProcessId: 'proc-ps' }]);
    await Promise.resolve();
    await Promise.resolve();

    const listCalls = sent('sm:list-processes');
    expect(listCalls.map((p) => p.sessionManagerId)).toContain('sm-wsl');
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

  /**
   * `LayoutService.RemoveProcess` keeps a desktop's attachment rows, so a terminal whose owning
   * PowerShell process was closed keeps naming a process that no longer exists. Only live owners
   * claimed their records, so it was never verified, never reattached and never reported. The
   * desktop's foreground process adopts it, as it does an orphaned agent chat.
   */
  it('the foreground process adopts a terminal whose owner is no longer on the desktop', async () => {
    restoreWslDesktopWithPtys([{ sessionId: 'p-orphan', command: 'htop', ownerProcessId: 'proc-closed' }]);
    await Promise.resolve();
    await Promise.resolve();

    emit('sm:processes', {
      sessionManagerId: 'sm-wsl',
      processes: [{ id: 'p-orphan', kind: 'pty', state: 'running', name: 'htop' }]
    });

    expect(mockAdoptProcess).toHaveBeenCalledWith('p-orphan', 'sm-wsl', 'htop');
    const ptyOutput = desktopStore.executionsForDesktop('d1')
      .flatMap((e) => e.outputs).find((o: any) => o.type === 'pty');
    expect((ptyOutput as any)?.attachSessionId).toBe('p-orphan');
  });

  // Rows written before daemons reported an instance id carry no owner, so neither an exit nor a
  // restart can be proven. The backend says `unverified`, and an unverified record is KEPT and
  // reported — it used to be forgotten here, which deleted state on an unproven answer.
  it('keeps and reports as unverified a recorded PTY with no known owning daemon whose process is gone', async () => {
    restoreWslDesktopWithPtys([{ sessionId: 'p-gone', command: 'top', ownerProcessId: 'proc-ps' }]);
    await Promise.resolve();
    await Promise.resolve();

    emit('sm:processes', {
      sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-gone': { verdict: 'unverified', reason: 'the record names no daemon' } }
    });

    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    expect(mockAdoptProcess).not.toHaveBeenCalled();
    const executions = desktopStore.executionsForDesktop('d1');
    expect(executions.flatMap((e) => e.outputs).some((o: any) => o.type === 'pty')).toBe(false);
    // Not a restart casualty: no tombstone, only the report.
    expect(executions.some((e) => e.lostSessionId === 'p-gone')).toBe(false);
    interruptions.endQuietRecovery();
    expect(interruptions.reasonFor('p-gone')).toBe('unverified');
    expect(interruptions.entryFor('p-gone')).toMatchObject({
      sessionManagerId: 'sm-wsl', ownerProcessId: 'proc-ps', what: 'terminal'
    });
  });

  it('sends each recorded PTY, with the daemon it was recorded under, on the list request', async () => {
    restoreWslDesktopWithPtys([
      { sessionId: 'p-a', command: 'top', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A' },
      { sessionId: 'p-old', command: 'htop', ownerProcessId: 'proc-ps' }
    ]);
    await Promise.resolve();
    await Promise.resolve();

    // The backend owns the exited / restarted / unverified rule, so it must be told what to rule
    // on. A record with no recorded daemon goes without one — never with a guessed id.
    const [request] = sent('sm:list-processes');
    expect(request.sessionManagerId).toBe('sm-wsl');
    expect(request.verify).toEqual(expect.arrayContaining([
      { id: 'p-a', daemonInstanceId: 'daemon-A' },
      { id: 'p-old' }
    ]));
    expect(request.verify).toHaveLength(2);
  });

  it('never shows an unverified PTY that the quiet re-verify then finds alive', async () => {
    restoreWslDesktopWithPtys([
      { sessionId: 'p-late', command: 'top', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A' }
    ]);
    await Promise.resolve();
    await Promise.resolve();

    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    try {
      // The host is still coming up: no verdict for the record.
      emit('sm:processes', { sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-A', processes: [] });
      expect(interruptions.reasonFor('p-late')).toBeUndefined();
      expect(interruptions.isRecovering('p-late')).toBe(true);

      // The first quiet retry asks again...
      const listsBefore = sent('sm:list-processes').length;
      await vi.advanceTimersByTimeAsync(QUIET_RETRY_DELAYS_MS[0]);
      expect(sent('sm:list-processes').length).toBe(listsBefore + 1);
    } finally {
      vi.useRealTimers();
    }

    // ...and the answer is that it is alive after all.
    emit('sm:processes', {
      sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-A',
      processes: [{ id: 'p-late', state: 'running', name: 'top' }]
    });
    interruptions.endQuietRecovery();

    expect(interruptions.isRecovering('p-late')).toBe(false);
    expect(interruptions.reasonFor('p-late')).toBeUndefined();
  });

  it('keeps a not-listed PTY the reply gives no verdict for — a missing answer is never an exit', async () => {
    restoreWslDesktopWithPtys([
      { sessionId: 'p-quiet', command: 'top', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A' }
    ]);
    await Promise.resolve();
    await Promise.resolve();

    // A host or backend that predates `verdicts`: even on the recorded daemon, the bare list is
    // not read as an exit any more.
    emit('sm:processes', { sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-A', processes: [] });

    expect(sent('desktop:forgetAttachment')).toHaveLength(0);
    expect(desktopStore.executionsForDesktop('d1').some((e) => e.lostSessionId === 'p-quiet')).toBe(false);
    interruptions.endQuietRecovery();
    expect(interruptions.reasonFor('p-quiet')).toBe('unverified');

    // Not settled: a retry asks about it again.
    const listsBefore = sent('sm:list-processes').length;
    interruptions.entryFor('p-quiet')?.retry?.();
    await Promise.resolve();
    expect(sent('sm:list-processes').length).toBe(listsBefore + 1);
    expect(sent('sm:list-processes').at(-1)?.verify).toEqual([{ id: 'p-quiet', daemonInstanceId: 'daemon-A' }]);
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

    emit('sm:processes', {
      sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-A', processes: [],
      verdicts: { 'p-exited': { verdict: 'exited' } }
    });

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

    emit('sm:processes', {
      sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-lost': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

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
    // Information, not an error: nothing failed. A command says that it was not run again.
    expect(outputs).toEqual([{ type: 'info', message: 'Cut off, not run again: htop' }]);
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

    emit('sm:processes', {
      sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: {
        'p-lost': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' },
        'p-exited': { verdict: 'exited' }
      }
    });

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

  /**
   * After a daemon restart the transcript that most needs its history — the daemon persisted it
   * for exactly this — is the one whose pane already holds a tombstone by the time `sm:history`
   * answers. The fill treats tombstones as restore's own, not the user's: history lands ahead of
   * them, marked recovered, and the loss stays visible after it.
   */
  it('fills the history ahead of a restart tombstone instead of refusing the non-empty transcript', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-B' });
    restoreWslDesktopWithPtys([
      { sessionId: 'p-top', command: 'top', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A' }
    ]);
    await Promise.resolve();
    await Promise.resolve();

    // The list answers first: p-top is gone, and the daemon that answers is a different one.
    emit('sm:processes', {
      sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-top': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });
    const afterList = desktopStore.executionsForDesktop('d1');
    expect(afterList.map((e) => e.lostSessionId)).toEqual(['p-top']);
    expect(interruptions.entryFor('p-top')?.ownerProcessId).toBe('proc-ps');

    emit('sm:history', {
      sessionManagerId: 'sm-wsl',
      entries: [
        { id: 'h1', seq: 1, timestamp: '2026-09-05T00:00:00Z', kind: 'command', data: 'Get-Date', executionId: 'x1' },
        { id: 'h2', seq: 2, timestamp: '2026-09-05T00:00:01Z', kind: 'complete', data: 0, executionId: 'x1' }
      ],
      recovered: { throughSeq: 2, previousDaemonInstanceId: 'daemon-A' }
    });

    const executions = desktopStore.executionsForDesktop('d1');
    expect(executions.map((e) => [e.command, e.recovered ?? false, e.lostSessionId ?? null])).toEqual([
      ['Get-Date', true, null],
      ['top', false, 'p-top']
    ]);
  });

  it('offers a restart that spawns the lost command again in the same pane', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-B' });
    restoreWslDesktopWithPtys([
      { sessionId: 'p-top', command: '/x htop -d 5', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A', payload: { cwd: '/home/u/w' } }
    ]);
    await Promise.resolve();
    await Promise.resolve();
    emit('sm:processes', {
      sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-top': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    await interruptions.entryFor('p-top')?.restart?.('p-top');

    // A fresh block, bound to nothing yet (no attachSessionId — it spawns), carrying the command
    // and its arguments on the pane's own host. The tombstone is still there; the marker's own
    // dismiss removes it.
    const spawned = desktopStore.executionsForDesktop('d1').find((e) => !e.lostSessionId);
    expect(spawned?.command).toBe('/x htop -d 5');
    expect(spawned?.outputs[0]).toMatchObject({
      type: 'pty', command: 'htop', args: ['-d', '5'], sessionManagerId: 'sm-wsl'
    });
    expect((spawned?.outputs[0] as { attachSessionId?: string }).attachSessionId).toBeUndefined();
    // Spawned by the store now, naming the record it continues — not left for the block to spawn when it is first
    // on screen, which held a terminal on a hidden desktop until that desktop was opened.
    const call = mockSpawnProcess.mock.calls.at(-1)!;
    expect(call.slice(0, 2)).toEqual(['sm-wsl', 'htop']);
    expect(call[4]).toEqual(['-d', '5']);
    expect(call[9]).toBe('p-top');
  });

  it('restarts on the pane\'s CURRENT session manager once the tab has reconnected under a new one', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-B' });
    restoreWslDesktopWithPtys([
      { sessionId: 'p-top', command: '/x htop', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A', payload: { cwd: '/home/u/w' } }
    ]);
    await Promise.resolve();
    await Promise.resolve();
    emit('sm:processes', {
      sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-top': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });
    // The host's daemon was replaced and the backend retired sm-wsl: the tab is on a new manager.
    desktopStore.desktops.find((d) => d.id === 'd1')!.processes.find((p) => p.id === 'proc-ps')!.sessionManagerId = 'sm-wsl-2';

    await interruptions.entryFor('p-top')?.restart?.('p-top');

    const spawned = desktopStore.executionsForDesktop('d1').find((e) => !e.lostSessionId);
    expect(spawned?.outputs[0]).toMatchObject({ type: 'pty', sessionManagerId: 'sm-wsl-2' });
  });

  it('refuses to restart a terminal whose start directory was never recorded', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-B' });
    restoreWslDesktopWithPtys([
      { sessionId: 'p-top', command: '/x claude', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A' }
    ]);
    await Promise.resolve();
    await Promise.resolve();
    emit('sm:processes', {
      sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-top': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    // The refusal is the marker's to show (it stays up with the reason); nothing is spawned.
    const result = await interruptions.entryFor('p-top')?.restart?.('p-top');

    const execs = desktopStore.executionsForDesktop('d1');
    expect(execs.some((e) => !e.lostSessionId && e.outputs.some((o: any) => o.type === 'pty'))).toBe(false);
    expect(result).toMatchObject({ ok: false, message: expect.stringContaining('Not restarted') });
  });

  // The report behind these: every Restart of `claude` on an SSH host failed silently. The user had
  // typed `cdsp -c` — a bash alias for `claude --dangerously-skip-permissions` — and the restart
  // replayed the typed text, so the host was asked for a program called `cdsp` and the PTY died.
  it('restarts what was actually spawned, not the alias that was typed', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-B' });
    restoreWslDesktopWithPtys([
      { sessionId: 'p-claude', command: 'cdsp -c', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A',
        payload: { cwd: '/home/u/app', argv: ['claude', '--dangerously-skip-permissions', '-c'] } },
    ]);
    await Promise.resolve();
    await Promise.resolve();
    emit('sm:processes', {
      sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-claude': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    const result = await interruptions.entryFor('p-claude')?.restart?.('p-claude');

    expect(result).toMatchObject({ ok: true });
    const spawned = desktopStore.executionsForDesktop('d1').find((e) => !e.lostSessionId);
    expect(spawned?.outputs[0]).toMatchObject({
      type: 'pty', command: 'claude', args: ['--dangerously-skip-permissions', '-c'],
      cwd: '/home/u/app', sessionManagerId: 'sm-wsl'
    });
  });

  it('says the tab is gone when a restart has none, without asking what the line runs', async () => {
    mockResolveLaunch.mockClear();
    const result = await desktopStore.rerunCheck({ command: 'gs' }, 'proc-closed');
    expect(result).toEqual({ ok: false, message: RESTART_OWNER_GONE });
    expect(mockResolveLaunch).not.toHaveBeenCalled();
  });

  // Asked of the pane's own host (sm-wsl), in the recorded directory: the hook this replaced asked
  // with no session at all, so a remote terminal's alias was looked up on the LOCAL machine.
  it('launches a record kept before its argv was through its own host, in its recorded directory', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-B' });
    mockResolveLaunch.mockResolvedValueOnce(['claude', '--dangerously-skip-permissions']);
    {
      restoreWslDesktopWithPtys([
        { sessionId: 'p-claude', command: 'cdsp', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A',
          payload: { cwd: '/home/u/app' } },
      ]);
      await Promise.resolve();
      await Promise.resolve();
      emit('sm:processes', {
        sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-B', processes: [],
        verdicts: { 'p-claude': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
      });

      const result = await interruptions.entryFor('p-claude')?.restart?.('p-claude');

      expect(mockResolveLaunch).toHaveBeenCalledWith('cdsp', expect.objectContaining({ sessionManagerId: 'sm-wsl', cwd: '/home/u/app' }));
      expect(result).toMatchObject({ ok: true });
      // Expanded first, so the resume rule sees `claude` and continues its conversation.
      const spawned = desktopStore.executionsForDesktop('d1').find((e) => !e.lostSessionId);
      expect(spawned?.outputs[0]).toMatchObject({
        type: 'pty', command: 'claude', args: ['--continue', '--dangerously-skip-permissions'], cwd: '/home/u/app'
      });
    }
  });

  // The report behind this: after a daemon upgrade, Restart brought `claude` back in `~` — the fresh
  // session's directory — instead of the project it was running in, so its conversation was gone.
  it('restarts in the directory the process was recorded in, resuming a program that has a resume rule', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-B' });
    restoreWslDesktopWithPtys([
      { sessionId: 'p-claude', command: '/x claude --model opus', ownerProcessId: 'proc-ps',
        daemonInstanceId: 'daemon-A', payload: { cwd: '/home/u/projects/app' } },
    ]);
    await Promise.resolve();
    await Promise.resolve();
    emit('sm:processes', {
      sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-B', processes: [],
      verdicts: { 'p-claude': { verdict: 'daemon-restarted', daemonInstanceId: 'daemon-B' } }
    });

    await interruptions.entryFor('p-claude')?.restart?.('p-claude');

    const spawned = desktopStore.executionsForDesktop('d1').find((e) => !e.lostSessionId);
    expect(spawned?.outputs[0]).toMatchObject({
      type: 'pty', command: 'claude', args: ['--continue', '--model', 'opus'],
      cwd: '/home/u/projects/app', sessionManagerId: 'sm-wsl'
    });
  });

  /**
   * A desktop still running a terminal is the common case, not an edge: the list answers first,
   * the reattached PTY block lands, and then the history reply arrives. That block is restore's
   * own doing — like a tombstone — so it must not read as "the user has typed here". Counting it
   * refused history to every desktop that had a live terminal.
   */
  it('fills the history ahead of a terminal restore reattached', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    restoreWslDesktopWithPtys([{ sessionId: 'p-top', command: 'top', ownerProcessId: 'proc-ps' }]);
    await Promise.resolve();
    await Promise.resolve();
    emit('sm:processes', {
      sessionManagerId: 'sm-wsl',
      processes: [{ id: 'p-top', kind: 'pty', state: 'running', name: 'top' }]
    });
    const [ptyBlock] = desktopStore.executionsForDesktop('d1').map((e) => e.id);
    expect(ptyBlock).toBeDefined();

    emit('sm:history', {
      sessionManagerId: 'sm-wsl',
      entries: [
        { id: 'h1', seq: 1, timestamp: '2026-09-05T00:00:00Z', kind: 'command', data: 'Get-Date', executionId: 'x1' },
        { id: 'h2', seq: 2, timestamp: '2026-09-05T00:00:01Z', kind: 'complete', data: 0, executionId: 'x1' }
      ]
    });

    const executions = desktopStore.executionsForDesktop('d1');
    expect(executions.map((e) => e.command)).toEqual(['Get-Date', 'top']);
    // The live terminal is the same block, still last — history went in front of it.
    expect(executions.at(-1)!.id).toBe(ptyBlock);
  });

  it('still refuses to overwrite a transcript the user has already written to', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    restoreWslDesktopWithPtys([{ sessionId: 'p-top', command: 'top', ownerProcessId: 'proc-ps' }]);
    await Promise.resolve();
    await Promise.resolve();
    emit('sm:processes', {
      sessionManagerId: 'sm-wsl',
      processes: [{ id: 'p-top', kind: 'pty', state: 'running', name: 'top' }]
    });
    // Something that is NOT restore's own: a block the page added for the user.
    desktopStore.addSystemInfo('/help', 'typed by the user before history arrived');
    const before = desktopStore.executionsForDesktop('d1').map((e) => e.id);
    expect(before).toHaveLength(2);

    emit('sm:history', {
      sessionManagerId: 'sm-wsl',
      entries: [
        { id: 'h1', seq: 1, timestamp: '2026-09-05T00:00:00Z', kind: 'command', data: 'Get-Date', executionId: 'x1' }
      ]
    });

    expect(desktopStore.executionsForDesktop('d1').map((e) => e.id)).toEqual(before);
  });

  /**
   * A command still running when the page reloads is still running: the daemon keeps the manager,
   * its id, and the client its notifications follow. History names it with a Command and no
   * Complete. It used to come back marked cancelled with no route for its executionId, so the
   * rest of its output was dropped and Ctrl+C had no execution to cancel.
   */
  const RUNNING_HISTORY = {
    sessionManagerId: 'sm-wsl',
    entries: [
      { id: 'h1', seq: 1, timestamp: '2026-09-05T00:00:00Z', kind: 'command', data: 'sleep 999', executionId: 'x-run' },
      { id: 'h2', seq: 2, timestamp: '2026-09-05T00:00:01Z', kind: 'output', data: { content: 'before reload' }, executionId: 'x-run' }
    ]
  };

  it('ends a command the server took with it when the page stayed up, instead of showing it running for good', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });
    emit('sm:history', RUNNING_HISTORY);
    expect(desktopStore.executionsForDesktop('d1')[0].endTime).toBeUndefined();

    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'disconnected' });
    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'connected' });
    await vi.waitFor(() => expect(sent('sm:get-history').length).toBeGreaterThan(1));
    emit('sm:history', {
      sessionManagerId: 'sm-wsl',
      entries: [
        ...RUNNING_HISTORY.entries,
        { id: 'h3', seq: 3, timestamp: '2026-09-05T00:01:00Z', kind: 'error', data: 'cut off: the server restarted', executionId: 'x-run' }
      ],
      recovered: { throughSeq: 3 }
    });

    const [cut, ...rest] = desktopStore.executionsForDesktop('d1');
    expect(rest).toEqual([]);
    expect(cut.id).toBe('x-run');
    expect(cut.endTime).toBeDefined();
    expect(cut.cancelled).toBe(true);
    expect(cut.outputs[0]).toEqual({ type: 'text', block: { content: 'before reload' } });
    expect(cut.outputs.at(-1)).toMatchObject({ type: 'info', message: expect.stringMatching(/^Cut off: .*It was not run again\.$/) });
  });

  it('ends a command that finished while the link was down, with the output the page missed', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });
    emit('sm:history', RUNNING_HISTORY);

    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'disconnected' });
    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'connected' });
    await vi.waitFor(() => expect(sent('sm:get-history').length).toBeGreaterThan(1));
    emit('sm:history', {
      sessionManagerId: 'sm-wsl',
      entries: [
        ...RUNNING_HISTORY.entries,
        { id: 'h3', seq: 3, timestamp: '2026-09-05T00:00:30Z', kind: 'output', data: { content: 'while the link was down' }, executionId: 'x-run' },
        { id: 'h4', seq: 4, timestamp: '2026-09-05T00:01:00Z', kind: 'complete', data: 3, executionId: 'x-run' }
      ]
    });

    const [ended, ...rest] = desktopStore.executionsForDesktop('d1');
    expect(rest).toEqual([]);
    expect(ended.endTime).toEqual(new Date('2026-09-05T00:01:00Z'));
    expect(ended.exitCode).toBe(3);
    expect(ended.cancelled).toBeUndefined();
    expect(JSON.stringify(ended.outputs)).toContain('while the link was down');
    mockSend.mockClear();
    desktopStore.cancel();
    expect(sent('sm:cancel')).toEqual([]);
  });

  it('connects a console\'s other machine again when its link is back, and ends what finished there meanwhile', async () => {
    const box = { sourceKind: 'ssh', sourceUri: 'workspace://box' };
    const tasksBound = vi.spyOn(taskStore, 'bindOwner');
    const panelsBound = vi.spyOn(widgetPanelStore, 'bindSession');
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A', connectedAt: 0 });
    mockCreateSessionManager.mockImplementation(async (...args: any[]) => ({ sessionManagerId: args[3] === 'm2' ? 'sm-box' : 'sm-wsl' }));
    emit('desktop:restored', { desktops: [{
      id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, foregroundProcessId: 'proc-ps', attachments: [],
      processes: [
        { id: 'proc-ps', name: 'PowerShell', type: 'powershell', state: 'running', isForeground: true, role: 'cli',
          console: { hosts: [{ hostKey: 'local', number: 1 }, { hostKey: 'me@box:22', number: 2, processId: 'm2' }], target: 'me@box:22', shell: 'pwsh' } },
        { id: 'm2', name: 'box', type: 'powershell', state: 'running', role: 'machine-shell', ...box }
      ]
    }] });
    const connects = () => mockCreateSessionManager.mock.calls.filter((c) => c[3] === 'm2').length;
    await vi.waitFor(() => expect(sent('sm:get-history').some((p) => p.sessionManagerId === 'sm-box')).toBe(true));
    // Its tasks and panels are read through its own session, as a tab's are.
    expect(tasksBound).toHaveBeenCalledWith('d1', 'm2', 'sm-box');
    expect(panelsBound).toHaveBeenCalledWith('d1', 'm2', 'sm-box');
    tasksBound.mockRestore();
    panelsBound.mockRestore();
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });
    const id = desktopStore.executeOn({ desktopId: 'd1', processId: 'proc-ps', shell: { sessionManagerId: 'sm-box', hostKey: 'me@box:22' } }, 'make all', false);
    expect(id).toBe(true);
    const [{ executionId }] = sent('sm:exec') as { executionId: string }[];
    emit('sm:exec:started', { sessionId: 'sm-box', executionId: 'x-box', clientExecutionId: executionId });
    const block = () => desktopStore.executionsForDesktop('d1').find((e) => e.id === 'x-box')!;
    expect(block().endTime).toBeUndefined();
    expect(connects()).toBe(1);

    mockSend.mockClear();
    emit('connection:stateChanged', { connectionKey: 'other:22', state: 'disconnected' });
    emit('connection:stateChanged', { connectionKey: 'other:22', state: 'connected' });
    expect(connects()).toBe(1);
    emit('connection:stateChanged', { connectionKey: 'me@box:22', state: 'disconnected' });
    emit('connection:stateChanged', { connectionKey: 'me@box:22', state: 'connected' });
    await vi.waitFor(() => expect(sent('sm:get-history').some((p) => p.sessionManagerId === 'sm-box')).toBe(true));
    expect(connects()).toBe(2);
    emit('sm:history', { sessionManagerId: 'sm-box', entries: [
      { id: 'h1', seq: 1, timestamp: '2026-09-05T00:00:00Z', kind: 'command', data: 'make all', executionId: 'x-box' },
      { id: 'h2', seq: 2, timestamp: '2026-09-05T00:01:00Z', kind: 'complete', data: 2, executionId: 'x-box' }
    ] });
    expect(block().endTime).toEqual(new Date('2026-09-05T00:01:00Z'));
    expect(block().exitCode).toBe(2);
  });

  /** One console with a second shell on its own machine, as this build's daemon lists it (a spare) or an older one. */
  function restoreWithSecondShell(from: 'this build' | 'an older daemon', attachments: unknown[] = []) {
    const current = from === 'this build';
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A', connectedAt: 0 });
    mockCreateSessionManager.mockImplementation(async (...args: any[]) => ({ sessionManagerId: args[3] === 'second' ? 'sm-second' : 'sm-cli' }));
    emit('desktop:restored', { desktops: [{
      id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true, foregroundProcessId: 'second', attachments,
      processes: [
        { id: 'proc-ps', name: 'PowerShell', type: 'powershell', state: 'running', role: 'cli',
          ...(current ? { console: { hosts: [{ hostKey: 'local', number: 1 }, { hostKey: 'local', number: 2, processId: 'second', closed: true }], target: 'local', shell: 'pwsh' } } : {}) },
        { id: 'second', name: 'PowerShell', type: 'powershell', state: 'running', isForeground: true, role: current ? 'machine-shell' : 'extra-shell' }
      ]
    }] });
  }
  const askedHistoryOf = (sm: string) => sent('sm:get-history').some((p) => p.sessionManagerId === sm);

  it.each(['this build', 'an older daemon'] as const)('shows one command window for a desktop with two shells, and the second one\'s work in it (%s)', async (from) => {
    restoreWithSecondShell(from);
    if (from === 'an older daemon') {
      const [ask] = sent('desktop:foldIntoCli') as { correlationId: string }[];
      emit('desktop:foldIntoCli:error', { correlationId: ask.correlationId, error: 'The CLI already has a shell on that machine', reason: 'machine-taken' });
    }
    await vi.waitFor(() => expect(askedHistoryOf('sm-second')).toBe(true));
    expect(desktopStore.desktops[0].processes.map((p) => [p.id, p.cliRole])).toEqual([['proc-ps', 'cli']]);
    emit('sm:history', { ...RUNNING_HISTORY, sessionManagerId: 'sm-second' });
    const running = () => desktopStore.executionsForDesktop('d1').find((e) => e.id === 'x-run');
    expect(running()?.endTime).toBeUndefined();
    // It is the live command it was: its end lands on its block.
    emit('sm:complete', { sessionId: 'sm-second', executionId: 'x-run', exitCode: 0 });
    expect(running()?.exitCode).toBe(0);
    // The second shell's history came first, and the console's own is still filled in.
    emit('sm:history', { sessionManagerId: 'sm-cli', entries: [
      { id: 'c1', seq: 1, timestamp: '2026-09-05T00:00:00Z', kind: 'command', data: 'mine', executionId: 'x-mine' },
      { id: 'c2', seq: 2, timestamp: '2026-09-05T00:00:01Z', kind: 'complete', data: 0, executionId: 'x-mine' }
    ] });
    expect(desktopStore.executionsForDesktop('d1').map((e) => e.id)).toEqual(expect.arrayContaining(['x-mine', 'x-run']));
  });

  it('asks for a spare to be merged, and forgets it only once its daemon says its session ended', async () => {
    restoreWithSecondShell('this build');
    await vi.waitFor(() => expect(sent('sm:merge-shell').length).toBe(1));
    const [ask] = sent('sm:merge-shell') as { sessionManagerId: string; into: string; correlationId: string }[];
    expect(ask).toMatchObject({ sessionManagerId: 'sm-second', into: 'sm-cli' });
    // Something runs in it: kept, and its row with it.
    emit('sm:merge-shell:result', { correlationId: ask.correlationId, merged: false, busy: true });
    for (let i = 0; i < 5; i++) await Promise.resolve();
    expect(sent('desktop:forgetSpareShell')).toEqual([]);
    // Its command ends: asked again, and forgotten by name.
    emit('sm:complete', { sessionId: 'sm-second', executionId: 'x-any', exitCode: 0 });
    await vi.waitFor(() => expect(sent('sm:merge-shell').length).toBe(2), { timeout: 5_000 });
    emit('sm:merge-shell:result', { correlationId: (sent('sm:merge-shell')[1] as { correlationId: string }).correlationId, merged: true });
    await vi.waitFor(() => expect(sent('desktop:forgetSpareShell')).toEqual([expect.objectContaining({ consoleId: 'proc-ps', processId: 'second' })]));
  });

  it('connects a spare again when its restarted daemon does not know the session, and forgets nothing', async () => {
    restoreWithSecondShell('this build');
    await vi.waitFor(() => expect(sent('sm:merge-shell').length).toBe(1));
    const connects = () => mockCreateSessionManager.mock.calls.filter((c: unknown[]) => c[3] === 'second').length;
    expect(connects()).toBe(1);
    const [ask] = sent('sm:merge-shell') as { correlationId: string }[];
    emit('sm:merge-shell:result', { correlationId: ask.correlationId, merged: false, busy: false, found: false });
    await vi.waitFor(() => expect(connects()).toBe(2));
    expect(sent('desktop:forgetSpareShell')).toEqual([]);
  });

  it('asks the second shell\'s own session for its terminal, never the console\'s, which would call it gone', async () => {
    restoreWithSecondShell('this build', [{ id: 'pty-2', kind: 'pty', command: 'htop', ownerProcessId: 'second', daemonInstanceId: 'daemon-A' }]);
    await vi.waitFor(() => expect(sent('sm:list-processes').some((p) => p.sessionManagerId === 'sm-second')).toBe(true));
    expect(sent('sm:list-processes').filter((p) => p.sessionManagerId === 'sm-cli')).toEqual([]);
    expect(sent('desktop:forgetAttachment')).toEqual([]);
  });

  it.each([false, true])('keeps the output it shows when the history kept less of it (in the background: %s)', async (background) => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });
    emit('sm:history', {
      ...RUNNING_HISTORY,
      entries: [...RUNNING_HISTORY.entries, { id: 'h3', seq: 3, timestamp: '2026-09-05T00:00:02Z', kind: 'output', data: { content: 'row 9,000, long past what is kept' }, executionId: 'x-run' }]
    });
    if (background) desktopStore.markBackgrounded('x-run');

    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'disconnected' });
    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'connected' });
    await vi.waitFor(() => expect(sent('sm:get-history').length).toBeGreaterThan(1));
    emit('sm:history', {
      ...RUNNING_HISTORY,
      entries: [...RUNNING_HISTORY.entries, { id: 'h9', seq: 9, timestamp: '2026-09-05T00:01:00Z', kind: 'complete', data: 0, executionId: 'x-run' }]
    });

    const ended = desktopStore.executionsForDesktop('d1')[0];
    expect(ended.exitCode).toBe(0);
    expect(ended.backgrounded ?? false).toBe(false);
    expect(JSON.stringify(ended.outputs)).toContain('row 9,000');
    expect(JSON.stringify(ended.outputs.at(-1))).toContain('may be missing');
  });

  it.each([false, true])('a backgrounded command holds its shell until the history says it ended (block cleared: %s)', async (cleared) => {
    // An id of its own: a cleared block's id is disowned for the rest of the page, which this file shares.
    const executionId = `x-held-${cleared}`;
    const history = { ...RUNNING_HISTORY, entries: RUNNING_HISTORY.entries.map((e) => ({ ...e, executionId })) };
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });
    emit('sm:history', history);
    // After a reload it is an active command again: the shell is busy, and the bar says "Running...".
    expect(desktopStore.activeExecutionIds).toEqual([executionId]);
    expect(desktopStore.commandHoldingShell('sm-wsl')).toBeNull();

    desktopStore.markBackgrounded(executionId);
    if (cleared) desktopStore.clear();
    expect(desktopStore.commandHoldingShell('sm-wsl')).toBe('sleep 999');

    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'disconnected' });
    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'connected' });
    await vi.waitFor(() => expect(sent('sm:get-history').length).toBeGreaterThan(1));
    emit('sm:history', {
      ...history,
      entries: [...history.entries, { id: 'h9', seq: 9, timestamp: '2026-09-05T00:01:00Z', kind: 'complete', data: 0, executionId }]
    });
    expect(desktopStore.commandHoldingShell('sm-wsl')).toBeNull();
    expect(desktopStore.activeExecutionIds).toEqual([]);
  });

  it('leaves a command running when the link comes back and it still runs', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });
    emit('sm:history', RUNNING_HISTORY);

    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'disconnected' });
    emit('connection:stateChanged', { connectionKey: 'Ubuntu-24.04', state: 'connected' });
    await vi.waitFor(() => expect(sent('sm:get-history').length).toBeGreaterThan(1));
    emit('sm:history', RUNNING_HISTORY);

    expect(desktopStore.executionsForDesktop('d1')[0].endTime).toBeUndefined();
  });

  it('restores a command still running across the reload as running, and keeps streaming into it', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });

    emit('sm:history', RUNNING_HISTORY);

    const [running] = desktopStore.executionsForDesktop('d1');
    expect(running.id).toBe('x-run');
    expect(running.cancelled).toBeUndefined();
    expect(running.endTime).toBeUndefined();

    // Ctrl+C reaches it: the interrupt names the daemon's own execution id.
    mockSend.mockClear();
    desktopStore.cancel();
    expect(sent('sm:cancel')).toEqual([
      expect.objectContaining({ sessionManagerId: 'sm-wsl', executionId: 'x-run' })
    ]);

    // Output after the reload lands on the same block, and so does the completion.
    // Output is frame-buffered and this suite runs without a DOM; the completion flushes it.
    vi.stubGlobal('requestAnimationFrame', () => 0);
    vi.stubGlobal('cancelAnimationFrame', () => {});
    emit('sm:output', { sessionId: 'sm-wsl', executionId: 'x-run', output: { content: 'after reload' } });
    emit('sm:complete', { sessionId: 'sm-wsl', executionId: 'x-run', exitCode: 0 });

    const [finished] = desktopStore.executionsForDesktop('d1');
    expect(finished.outputs).toEqual([
      { type: 'text', block: { content: 'before reload' } },
      { type: 'text', block: { content: 'after reload' } }
    ]);
    expect(finished.exitCode).toBe(0);
    expect(finished.endTime).toBeInstanceOf(Date);

    mockSend.mockClear();
    desktopStore.cancel();
    expect(sent('sm:cancel')).toEqual([]);
  });

  /**
   * Output the running command produced while the history request was in flight reaches a page
   * that has no route for it yet, and is held (early-execution-events). Only `sm:exec:started`
   * released held frames, and a restored command never gets one — so they aged out and were lost.
   */
  it('replays the output a running command produced while its history was in flight', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    vi.stubGlobal('requestAnimationFrame', () => 0);
    vi.stubGlobal('cancelAnimationFrame', () => {});
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });

    emit('sm:output', { sessionId: 'sm-wsl', executionId: 'x-run', output: { content: 'during restore' } });
    emit('sm:history', RUNNING_HISTORY);
    emit('sm:complete', { sessionId: 'sm-wsl', executionId: 'x-run', exitCode: 0 });

    const [finished] = desktopStore.executionsForDesktop('d1');
    expect(finished.outputs).toEqual([
      { type: 'text', block: { content: 'before reload' } },
      { type: 'text', block: { content: 'during restore' } }
    ]);
  });

  it('closes a restored command that finished while its history was still in flight', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();

    // The completion overtakes the history reply: no block exists for it yet.
    emit('sm:complete', { sessionId: 'sm-wsl', executionId: 'x-run', exitCode: 3 });
    emit('sm:history', RUNNING_HISTORY);

    const [exec] = desktopStore.executionsForDesktop('d1');
    expect(exec.exitCode).toBe(3);
    expect(exec.endTime).toBeInstanceOf(Date);
    expect(exec.cancelled).toBeUndefined();
  });

  /**
   * A command whose program runs on a terminal of its own (`sm:terminal`: `./build.sh`, htop typed
   * in bash mode) is recorded twice — as an inline-PTY attachment and, in the history, inside the
   * command that opened it. Each was rebuilt as a block, so a reload showed two `$ ./build.sh`
   * headers with a Stop each for one program. Whichever reply lands first, it shows once, inside
   * the command's block, attached to the same process.
   */
  const TERMINAL_HISTORY = {
    sessionManagerId: 'sm-wsl',
    entries: [
      { id: 'h1', seq: 1, timestamp: '2026-09-05T00:00:00Z', kind: 'command', data: './build.sh', executionId: 'x-build' },
      { id: 'h2', seq: 2, timestamp: '2026-09-05T00:00:01Z', kind: 'terminal', data: { processId: 'p-term' }, executionId: 'x-build' }
    ]
  };
  const TERMINAL_RECORD = { sessionId: 'p-term', command: './build.sh', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A' };
  const TERMINAL_ALIVE = {
    sessionManagerId: 'sm-wsl', daemonInstanceId: 'daemon-A',
    processes: [{ id: 'p-term', kind: 'pty', state: 'running', name: 'build.sh' }]
  };

  function terminalBlocks() {
    return desktopStore.executionsForDesktop('d1').filter((e) =>
      e.outputs.some((o: any) => o.type === 'pty' && o.attachSessionId === 'p-term'));
  }

  for (const order of ['history first', 'terminal first'] as const) {
    it(`shows a running command's terminal once, inside the command, ${order}`, async () => {
      mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
      restoreWslDesktopWithPtys([TERMINAL_RECORD]);
      await Promise.resolve();
      await Promise.resolve();
      await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });

      if (order === 'history first') {
        emit('sm:history', TERMINAL_HISTORY);
        emit('sm:processes', TERMINAL_ALIVE);
      } else {
        emit('sm:processes', TERMINAL_ALIVE);
        emit('sm:history', TERMINAL_HISTORY);
      }

      const executions = desktopStore.executionsForDesktop('d1');
      expect(executions.map((e) => e.command)).toEqual(['./build.sh']);
      const [block] = terminalBlocks();
      expect(block.id).toBe('x-build');
      expect(block.outputs).toEqual([expect.objectContaining({
        type: 'pty', attachSessionId: 'p-term', sessionManagerId: 'sm-wsl'
      })]);
      // Routed to its own host, and the command's completion still lands on the block.
      expect(mockAdoptProcess).toHaveBeenCalledWith('p-term', 'sm-wsl', './build.sh');
      emit('sm:complete', { sessionId: 'sm-wsl', executionId: 'x-build', exitCode: 0 });
      expect(desktopStore.executionsForDesktop('d1')[0].exitCode).toBe(0);
    });
  }

  it('keeps a command the daemon restart cut off finished, not running', async () => {
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-B' });
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });

    emit('sm:history', {
      sessionManagerId: 'sm-wsl',
      entries: [
        { id: 'h1', seq: 1, timestamp: '2026-09-05T00:00:00Z', kind: 'command', data: 'sleep 999', executionId: 'x-old' },
        { id: 'h2', seq: 2, timestamp: '2026-09-05T00:00:01Z', kind: 'error',
          data: 'Interrupted: the session server restarted before this command finished.', executionId: 'x-old' }
      ],
      recovered: { throughSeq: 2, previousDaemonInstanceId: 'daemon-A' }
    });

    const [exec] = desktopStore.executionsForDesktop('d1');
    expect(exec.recovered).toBe(true);
    expect(exec.cancelled).toBe(true);
    expect(exec.cutOff).toBe(true);
    // Only the user runs it again.
    expect(sent('sm:exec')).toEqual([]);

    mockSend.mockClear();
    desktopStore.cancel();
    expect(sent('sm:cancel')).toEqual([]);
  });
});

/**
 * Detaching keeps everything the page holds for a desktop — its process state, its session
 * managers, its inline PTY blocks — because closing a tab is a detach, not a shutdown. The
 * reattach reply then arrives in a page that still has all of it, and re-running the cold restore
 * bootstrap on top connected a SECOND session manager under the same key and appended a second
 * block for every recorded terminal, which promptly took the first one over: detach a desktop
 * running `top`, click Reattach, get two blocks and one dead terminal.
 */
describe('detaching and reattaching in the same page', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockAdoptProcess.mockClear();
    mockGetSessionManager.mockReset();
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    mockCreateSessionManager.mockClear();
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-wsl' });
    interruptions.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  /** Restores d1 with one live inline PTY block, then detaches it. Returns the reattach reply. */
  async function detachWithLivePty() {
    restoreWslDesktopWithPtys([
      { sessionId: 'p-top', command: 'top', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A' }
    ]);
    await Promise.resolve();
    await Promise.resolve();
    // The tab's session is up: a binding without one is not warm (see "a reattach that must not
    // be warm" below).
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });
    emit('sm:processes', {
      sessionManagerId: 'sm-wsl',
      processes: [{ id: 'p-top', kind: 'pty', state: 'running', name: 'top' }]
    });
    emit('sm:history', { sessionManagerId: 'sm-wsl', entries: [] });

    // The blocks as they stood while d1 was still a tab: executionsForDesktop reads the tab set,
    // so once detached there is nothing to ask — which is the point. The state is kept, not shown.
    const blocks = desktopStore.executionsForDesktop('d1')
      .filter((e) => e.command === 'top')
      .map((e) => e.id);

    // A second desktop, so detaching d1 is allowed to leave a tab behind.
    desktopStore.createDesktop('Other');
    desktopStore.closeDesktop('d1');
    mockSend.mockClear();
    mockCreateSessionManager.mockClear();
    return blocks;
  }

  /** The backend's answer to `desktop:reattach` — the same desktop, still with its attachment. */
  function reattachedPayload(correlationId: unknown) {
    return {
      id: 'd1',
      correlationId,
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        foregroundProcessId: 'proc-ps',
        processes: [{
          id: 'proc-ps', name: 'PowerShell', type: 'powershell', state: 'running',
          isForeground: true, sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu-24.04'
        }],
        attachments: [{
          id: 'p-top', kind: 'pty', command: 'top',
          ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A'
        }]
      }]
    };
  }

  it('rebinds to the sessions it kept instead of connecting a second manager', async () => {
    await detachWithLivePty();

    desktopStore.reattachDesktop('d1');
    const [req] = sent('desktop:reattach');
    emit('desktop:reattached', reattachedPayload(req.correlationId));
    await Promise.resolve();
    await Promise.resolve();

    expect(desktopStore.desktops.map((d) => d.id)).toContain('d1');
    // The manager for proc-ps is still connected; connecting again would give the tab a second
    // runspace and orphan the first.
    expect(mockCreateSessionManager).not.toHaveBeenCalled();
    // And nothing was re-verified: the terminal never went away, so there is nothing to prove.
    expect(sent('sm:list-processes')).toHaveLength(0);
    expect(sent('createSession')).toHaveLength(0);
    expect(sent('workspace:openTab')).toHaveLength(0);
  });

  it('reads the whole record of a desktop another window closed: it may hold what this page never saw', async () => {
    await detachWithLivePty();
    desktopStore.reattachDesktop('d1');
    emit('desktop:reattached', reattachedPayload(sent('desktop:reattach')[0].correlationId));
    await Promise.resolve();
    expect(mockCreateSessionManager).not.toHaveBeenCalled();

    // Closed there, reopened here.
    desktopStore.remote.dropTab('d1', { name: 'Desktop 1', detachedAt: '2026-10-14T00:00:00Z', processCount: 1 });
    desktopStore.reattachDesktop('d1');
    emit('desktop:reattached', reattachedPayload(sent('desktop:reattach').at(-1)!.correlationId));
    await Promise.resolve();
    await Promise.resolve();
    expect(mockCreateSessionManager).toHaveBeenCalled();
  });

  it('and of one this page closed and another window reopened', async () => {
    await detachWithLivePty();
    desktopStore.remote.open('d1', reattachedPayload(null).desktops);
    await Promise.resolve();
    await Promise.resolve();
    expect(mockCreateSessionManager).toHaveBeenCalled();
  });

  it('a terminal moved to another desktop keeps its blocks when the one it left is shut down elsewhere', async () => {
    const blocks = await detachWithLivePty();
    desktopStore.remote.open('d2', [{ ...reattachedPayload(null).desktops[0], id: 'd2' }]);
    desktopStore.remote.dropTab('d1', null);
    const kept = desktopStore.executionsForDesktop('d2').filter((e) => e.command === 'top').map((e) => e.id);
    expect(kept).toEqual(blocks);
    expect(kept).toHaveLength(1);
  });

  it('brings the desktop back with exactly one block per terminal', async () => {
    const before = await detachWithLivePty();
    expect(before).toHaveLength(1);

    desktopStore.reattachDesktop('d1');
    const [req] = sent('desktop:reattach');
    emit('desktop:reattached', reattachedPayload(req.correlationId));
    await Promise.resolve();
    await Promise.resolve();

    const after = desktopStore.executionsForDesktop('d1').filter((e) => e.command === 'top');
    expect(after.map((e) => e.id)).toEqual(before);
  });

  /**
   * A detached desktop's chat components are unmounted, so anything its agent did meanwhile went
   * to nobody. The warm path must re-verify the recorded chats and republish them so the overlay
   * reopens them with a journal replay — not assume the still-bound session is current.
   */
  it('re-verifies and republishes agent chats recorded on the reattached desktop', async () => {
    await detachWithLivePty();

    desktopStore.reattachDesktop('d1');
    const [req] = sent('desktop:reattach');
    const payload = reattachedPayload(req.correlationId);
    payload.desktops[0].attachments.push({
      id: 'acp-1', kind: 'acp', command: 'opencode', ownerProcessId: 'proc-ps', daemonInstanceId: 'daemon-A'
    } as any);
    emit('desktop:reattached', payload);
    await Promise.resolve();
    await Promise.resolve();

    // Still warm: no second session manager...
    expect(mockCreateSessionManager).not.toHaveBeenCalled();
    // ...but the chat is verified against the daemon's journal.
    const [list] = sent('acp:list');
    expect(list).toMatchObject({ sessionManagerId: 'sm-wsl' });

    emit('acp:sessions', {
      sessionManagerId: 'sm-wsl', correlationId: list.correlationId,
      sessions: [{ sessionId: 'acp-1', exited: false }], daemonInstanceId: 'daemon-A'
    });
    await Promise.resolve();

    expect(desktopStore.takePendingAgentRestores('d1')).toMatchObject([
      { sessionId: 'acp-1', kind: 'acp', sessionManagerId: 'sm-wsl', ownerProcessId: 'proc-ps' }
    ]);
  });

  it('re-points the process at the session it never let go of', async () => {
    await detachWithLivePty();

    desktopStore.reattachDesktop('d1');
    const [req] = sent('desktop:reattach');
    emit('desktop:reattached', reattachedPayload(req.correlationId));
    await Promise.resolve();
    await Promise.resolve();

    const proc = desktopStore.desktops.find((d) => d.id === 'd1')?.processes[0];
    expect(proc).toMatchObject({ id: 'proc-ps', state: 'running', sessionManagerId: 'sm-wsl' });
  });

  it('makes the reattached desktop active on the backend too', async () => {
    await detachWithLivePty();

    desktopStore.reattachDesktop('d1');
    const [req] = sent('desktop:reattach');
    emit('desktop:reattached', reattachedPayload(req.correlationId));
    await Promise.resolve();
    await Promise.resolve();

    // Without this the backend's active flag still names the other tab, so the next reload
    // lands somewhere the user did not leave off.
    expect(sent('desktop:setActive')).toContainEqual({ id: 'd1' });
  });

  /**
   * The warm path only applies to a page that still holds the desktop. A window that never had
   * it — a second window, or this one after a reload — must run the full cold bootstrap.
   */
  it('cold-starts a desktop this page never detached', async () => {
    // d-elsewhere arrives already detached — another window left it that way — so this page
    // holds nothing for it.
    emit('desktop:restored', {
      desktops: [
        {
          id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
          foregroundProcessId: null, processes: [], attachments: []
        },
        {
          id: 'd-elsewhere', name: 'Elsewhere', sortOrder: 1, isActive: false,
          detachedAt: new Date().toISOString(), foregroundProcessId: null, processes: [], attachments: []
        }
      ]
    });
    await Promise.resolve();
    await Promise.resolve();
    mockSend.mockClear();
    mockCreateSessionManager.mockClear();

    desktopStore.reattachDesktop('d-elsewhere');
    const [req] = sent('desktop:reattach');
    emit('desktop:reattached', {
      id: 'd-elsewhere',
      correlationId: req.correlationId,
      desktops: [{
        id: 'd-elsewhere', name: 'Elsewhere', sortOrder: 1, isActive: true,
        foregroundProcessId: 'proc-far',
        processes: [{
          id: 'proc-far', name: 'PowerShell', type: 'powershell', state: 'running',
          isForeground: true, sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu-24.04'
        }],
        attachments: []
      }]
    });
    await Promise.resolve();
    await Promise.resolve();

    expect(mockCreateSessionManager).toHaveBeenCalledTimes(1);
  });
});

/**
 * A warm reattach rebinds to what the page kept. Two things make what it kept worthless, and both
 * used to be rebound anyway: a tab closed before its `session:created` arrived (the reply had no
 * tab to land on, so the kept binding has no session and the tab came back with input disabled
 * for good), and a GUI WebSocket reconnect (every kept manager id names something the new backend
 * never saw). Both must reattach cold.
 */
describe('a reattach that must not be warm', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    mockAdoptProcess.mockClear();
    mockGetSessionManager.mockReset();
    mockGetSessionManager.mockReturnValue({ state: 'connected', daemonInstanceId: 'daemon-A' });
    mockCreateSessionManager.mockClear();
    mockCreateSessionManager.mockResolvedValue({ sessionManagerId: 'sm-wsl' });
    interruptions.reset();
    desktopStore.cleanup();
    desktopStore.initialize();
  });

  function reattachD1() {
    desktopStore.reattachDesktop('d1');
    const [req] = sent('desktop:reattach');
    emit('desktop:reattached', {
      id: 'd1',
      correlationId: req.correlationId,
      desktops: [{
        id: 'd1', name: 'Desktop 1', sortOrder: 0, isActive: true,
        foregroundProcessId: 'proc-ps',
        processes: [{
          id: 'proc-ps', name: 'PowerShell', type: 'powershell', state: 'running',
          isForeground: true, sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu-24.04'
        }],
        attachments: []
      }]
    });
  }

  it('a tab closed between its connect and session:created comes back connected, not input-dead', async () => {
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();
    // Connected, but its session:created has not arrived yet when the tab is closed.
    desktopStore.createDesktop('Other');
    desktopStore.closeDesktop('d1');
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });
    mockSend.mockClear();
    mockCreateSessionManager.mockClear();

    reattachD1();
    await Promise.resolve();
    await Promise.resolve();

    // Cold: the process is connected again under its own key and its tab opened, so the
    // session:created that answers it has a tab to land on this time.
    expect(mockCreateSessionManager).toHaveBeenCalledTimes(1);
    expect(sent('workspace:openTab')).toEqual([
      expect.objectContaining({ processId: 'proc-ps', sessionManagerId: 'sm-wsl' })
    ]);
    await answerOpen('proc-ps', { sessionId: 'sess-ps-2', name: 'PowerShell' });
    const proc = desktopStore.desktops.find((d) => d.id === 'd1')?.processes[0];
    expect(proc?.sessionId).toBe('sess-ps-2');
  });

  it('a GUI WebSocket reconnect drops the bindings kept for closed tabs, so their reattach is cold', async () => {
    restoreWslDesktopWithPtys([]);
    await Promise.resolve();
    await Promise.resolve();
    await answerOpen('proc-ps', { sessionId: 'sess-ps', name: 'PowerShell' });
    desktopStore.createDesktop('Other');
    desktopStore.closeDesktop('d1');

    // The backend restarted under the page: every manager id the page holds is unknown to it.
    for (const [listener] of vi.mocked(onConnectionChange).mock.calls as unknown as Array<[(c: unknown) => void]>) {
      listener({ status: 'connected', reconnected: true });
    }
    mockSend.mockClear();
    mockCreateSessionManager.mockClear();

    reattachD1();
    await Promise.resolve();
    await Promise.resolve();

    expect(mockCreateSessionManager).toHaveBeenCalledTimes(1);
    expect(sent('workspace:openTab')).toHaveLength(1);
  });
});
