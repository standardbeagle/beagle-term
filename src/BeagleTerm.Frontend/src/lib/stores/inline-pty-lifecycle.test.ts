import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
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

const mockCreateSessionManager = vi.fn((..._args: unknown[]) => Promise.resolve({ sessionManagerId: 'sm-1' }));
const mockDisconnect = vi.fn((..._args: unknown[]) => Promise.resolve({ retained: false }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    // Scoped connect-progress text (see session-manager.svelte.ts): the desktop facade reads it
    // per session rather than as one global string, so the mock must answer per session too.
    connectingMessageFor: () => null,
    getSessionManager: vi.fn(() => ({ id: 'sm-1', connectionKind: 'local', connectionUri: null, daemonInstanceId: 'daemon-A' })),
    getCwd: vi.fn(() => '/work/proj'),
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    reconnect: vi.fn(),
    disconnect: (...args: unknown[]) => mockDisconnect(...args)
  }
}));

import { desktopStore } from './desktop.svelte';
import { processStore } from './process.svelte';
import { dockStore } from './dock.svelte';
import { getConnectionStatus, onConnectionChange } from '$lib/stores/messages';
import { processConnectionKey } from './connection.svelte';
import { frontKindOf } from '$lib/utils/placeholder';
import { processSuspension } from './process-suspension.svelte';
import { interruptions } from './interruptions.svelte';
import { terminalFiles } from './terminal-files.svelte';
import { noteExitScreen, resetExitResumeHints } from './exit-resume-hints.svelte';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function sent(type: string): Record<string, unknown>[] {
  return mockSend.mock.calls.filter(([t]) => t === type).map(([, p]) => p as Record<string, unknown>);
}

function desktop(id: string, isActive: boolean, attachments: Record<string, unknown>[] = []) {
  return {
    id, name: id, sortOrder: 0, isActive, foregroundProcessId: `${id}-p0`,
    processes: [{ id: `${id}-p0`, name: 'PowerShell', type: 'powershell', state: 'running', isForeground: true }],
    attachments
  };
}

/** Two desktops, each with a connected PowerShell process, d1 active. */
function restoreTwoDesktops() {
  emit('desktop:restored', { desktops: [desktop('d1', true), desktop('d2', false)] });
  for (const id of ['d1', 'd2']) {
    emit('sm:connected', { correlationId: 'x', sessionManagerId: `sm-${id}`, cwd: '/', env: {}, shell: '/bin/sh' });
  }
}

/** Starts an inline PTY on the ACTIVE desktop's foreground process, as `/x htop` + process:spawned would. */
function startInlinePty(sessionId: string, sessionManagerId?: string): string {
  const executionId = desktopStore.createPtyExecution('htop', { args: [], ...(sessionManagerId ? { sessionManagerId } : {}) })!;
  expect(executionId).toBeTruthy();
  processStore.adoptProcess(sessionId, 'sm-1', 'htop');
  desktopStore.recordInlinePtySession(executionId, sessionId);
  return executionId;
}

/** The host's answer to the kills sent for `processId`: the record goes with it, never with the request. */
async function hostEnds(processId: string): Promise<void> {
  expect(sent('desktop:forgetAttachment')).not.toContainEqual({ id: processId });
  emit('process:killed', { processId });
  await new Promise((resolve) => setTimeout(resolve, 0));
}

beforeEach(() => {
  handlers.clear();
  mockSend.mockClear();
  mockCreateSessionManager.mockClear();
  dockStore.cleanup();
  desktopStore.cleanup();
  desktopStore.initialize();
  mockSend.mockClear();
});

/**
 * An inline PTY's process is server-owned and outlives its block's component. It ends when the
 * user ends it (Stop, closing the block). Everything else — a tab switch, a remount, a reload, a
 * clear — must leave it running and re-attachable.
 */
describe('inline PTY lifecycle', () => {
  it('records the desktop linkage and remembers the live session for re-attach', () => {
    restoreTwoDesktops();
    const executionId = startInlinePty('process:htop');

    expect(desktopStore.getLiveInlinePtySession(executionId)).toBe('process:htop');
    expect(sent('desktop:recordAttachment')).toEqual([
      expect.objectContaining({ id: 'process:htop', kind: 'pty', desktopId: 'd1', ownerProcessId: 'd1-p0' })
    ]);
  });

  it('records what the block spawned — an alias expansion — so a restart can run it', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('cdsp -c', {
      command: 'claude', args: ['--dangerously-skip-permissions', '-c']
    })!;
    processStore.adoptProcess('process:claude', 'sm-1', 'claude');
    desktopStore.recordInlinePtySession(executionId, 'process:claude');

    expect(sent('desktop:recordAttachment')).toEqual([
      expect.objectContaining({
        id: 'process:claude', command: 'cdsp -c',
        payload: expect.objectContaining({ argv: ['claude', '--dangerously-skip-permissions', '-c'] })
      })
    ]);
  });

  // A `/task` worker runs in its own worktree. Recording the session's directory instead sent a
  // restarted worker into the main checkout — the one place it must never write.
  it('records the directory the block was started in over the session\'s', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('/task fix-it', {
      command: 'claude', args: [], cwd: '/repo/.worktrees/fix-it'
    })!;
    processStore.adoptProcess('process:worker', 'sm-1', 'claude');
    desktopStore.recordInlinePtySession(executionId, 'process:worker');

    expect(sent('desktop:recordAttachment')).toEqual([
      expect.objectContaining({ payload: expect.objectContaining({ cwd: '/repo/.worktrees/fix-it' }) })
    ]);
  });

  // The daemon's spawn reply is the record: it spawned, so it knows the argv (aliases, `~` and
  // globs expanded on its host) and the directory — the block's own guess is only the fallback.
  it('records what the daemon says it spawned over what the block asked for', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('vim ~/*.md', { command: 'vim', args: ['~/*.md'] })!;
    processStore.adoptProcess('process:vim', 'sm-1', 'vim');
    desktopStore.recordInlinePtySession(executionId, 'process:vim', {
      command: 'vim', args: ['/home/u/a.md', '/home/u/b c.md'], cwd: '/home/u/proj'
    });

    expect(sent('desktop:recordAttachment')).toEqual([
      expect.objectContaining({
        command: 'vim ~/*.md',
        payload: expect.objectContaining({ argv: ['vim', '/home/u/a.md', '/home/u/b c.md'], cwd: '/home/u/proj' })
      })
    ]);
  });

  it('a tab switch keeps the PTY running and re-attachable', () => {
    restoreTwoDesktops();
    const executionId = startInlinePty('process:htop');
    mockSend.mockClear();

    desktopStore.setActiveDesktop('d2');
    desktopStore.setActiveDesktop('d1');

    // Nothing was told to stop, nothing was forgotten, and the block still knows its process.
    expect(sent('process:kill')).toEqual([]);
    expect(sent('desktop:forgetAttachment')).toEqual([]);
    expect(desktopStore.getLiveInlinePtySession(executionId)).toBe('process:htop');
    expect(desktopStore.executionsForDesktop('d1').map((e) => e.id)).toContain(executionId);
  });

  /** The docked tile bound to `daemonId` on `desktopId`, if a clear made one. */
  const dockedTile = (desktopId: string, daemonId: string) =>
    desktopStore.desktops.find((d) => d.id === desktopId)?.processes
      .find((p) => p.daemonProcessId === daemonId && dockStore.isDocked(desktopId, p.id));

  it.each([
    ['Ctrl+L', () => desktopStore.clear()],
    ['`cls` (terminal:clear)', () => emit('terminal:clear', {})]
  ])('%s sends every running terminal to the dock, still running', (_name, clear) => {
    restoreTwoDesktops();
    const first = startInlinePty('process:htop', 'sm-1');
    const second = startInlinePty('process:claude', 'sm-1');
    mockSend.mockClear();

    clear();

    expect(sent('process:kill')).toEqual([]);
    expect(dockedTile('d1', 'process:htop')).toBeDefined();
    expect(dockedTile('d1', 'process:claude')).toBeDefined();
    // Out of the console, which stays in front.
    const left = desktopStore.executionsForDesktop('d1').filter((e) => e.id === first || e.id === second);
    expect(left).toEqual([]);
    expect(desktopStore.desktops.find((d) => d.id === 'd1')!.foregroundProcessId).toBe('d1-p0');
  });

  it('a terminal that has not started yet stays in its block through a clear', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.clear();
    expect(desktopStore.renderableExecutionsForDesktop('d1').map((r) => r.execution.id)).toContain(executionId);
  });

  it('clearing one desktop leaves another desktop\'s terminal in its block', () => {
    restoreTwoDesktops();
    const onD1 = startInlinePty('process:one', 'sm-1');
    desktopStore.setActiveDesktop('d2');
    startInlinePty('process:two', 'sm-1');
    mockSend.mockClear();

    desktopStore.clear(); // d2 is foreground

    expect(sent('process:kill')).toEqual([]);
    expect(desktopStore.getLiveInlinePtySession(onD1)).toBe('process:one');
    expect(dockedTile('d1', 'process:one')).toBeUndefined();
    expect(dockedTile('d2', 'process:two')).toBeDefined();
  });

  it('the dock chord clears finished output, then docks the empty shell', () => {
    restoreTwoDesktops();
    desktopStore.addSystemInfo('one', 'done');
    const chord = () => desktopStore.sendToDock({ cardProcessId: null, executionId: null });

    expect(chord()).toMatchObject({ cleared: true });
    expect(desktopStore.executionsForDesktop('d1')).toEqual([]);
    expect(dockStore.isDocked('d1', 'd1-p0')).toBe(false);

    expect(chord()).toMatchObject({ docked: true });
    expect(dockStore.isDocked('d1', 'd1-p0')).toBe(true);
  });

  it('the dock chord on one finished block clears that block alone', () => {
    restoreTwoDesktops();
    const live = startInlinePty('process:htop');
    desktopStore.addSystemInfo('one', 'done');
    const block = desktopStore.executionsForDesktop('d1').find((e) => e.command === 'one')!;

    expect(desktopStore.sendToDock({ cardProcessId: null, executionId: live, blockId: block.id })).toMatchObject({ cleared: true });

    expect(desktopStore.executionsForDesktop('d1').find((e) => e.id === block.id)).toBeUndefined();
    expect((sent('sm:clear-output') as { executionIds?: string[] }[]).filter((r) => !r.executionIds), 'one block is not the whole output').toEqual([]);
    expect(desktopStore.getLiveInlinePtySession(live)).toBe('process:htop');
  });

  it('a PTY that exits on its own is forgotten without a kill', () => {
    restoreTwoDesktops();
    const executionId = startInlinePty('process:htop');
    mockSend.mockClear();

    desktopStore.completePtyExecution(executionId, 0);
    desktopStore.forgetInlinePtySession('process:htop');

    expect(sent('process:kill')).toEqual([]);
    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'process:htop' }]);
    expect(desktopStore.getLiveInlinePtySession(executionId)).toBeUndefined();

    // And clearing afterwards has nothing left to kill.
    mockSend.mockClear();
    desktopStore.clear();
    expect(sent('process:kill')).toEqual([]);
  });

  /**
   * Only a MOUNTED terminal used to hear `process:exited`. A process that exited while its block
   * was unmounted (another foreground process, a desktop switch) stayed live: the block never
   * ended, the restore record was never forgotten, and the remount attached to a dead process.
   */
  it('a PTY that exits while its block is unmounted ends the block and forgets its record', () => {
    restoreTwoDesktops();
    const executionId = startInlinePty('process:htop');
    mockSend.mockClear();

    emit('process:exited', { processId: 'process:htop', exitCode: 3 });

    const block = desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)!;
    expect(block.endTime).toBeDefined();
    expect(block.exitCode).toBe(3);
    expect(desktopStore.getLiveInlinePtySession(executionId)).toBeUndefined();
    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'process:htop' }]);
    expect(sent('process:kill')).toEqual([]);
  });

  /**
   * A terminal adopted in a live upgrade ends with no status the daemon could collect: its -1 is a
   * placeholder (`exitCodeKnown: false`), and the block ends with no code — "ended", not "✗ -1".
   */
  it('a PTY whose exit status is unknown ends its block with no code, and a real -1 keeps its code', () => {
    restoreTwoDesktops();
    const unknown = startInlinePty('process:adopted');
    emit('process:exited', { processId: 'process:adopted', exitCode: -1, exitCodeKnown: false });
    const ended = desktopStore.executionsForDesktop('d1').find((e) => e.id === unknown)!;
    expect(ended.endTime).toBeDefined();
    expect(ended.exitCode).toBeUndefined();

    const real = startInlinePty('process:child');
    emit('process:exited', { processId: 'process:child', exitCode: -1 });
    expect(desktopStore.executionsForDesktop('d1').find((e) => e.id === real)!.exitCode).toBe(-1);
  });

  it('a reattached block that was never mounted ends too when its process exits', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [], attachSessionId: 'process:old' })!;
    mockSend.mockClear();

    emit('process:exited', { processId: 'process:old', exitCode: 0 });

    const block = desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)!;
    expect(block.endTime).toBeDefined();
    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'process:old' }]);
  });

  /**
   * Closing the PowerShell process a terminal was started from removed the process and its
   * blocks' route, but the PTY ran on unseen — its attachment row still naming the removed
   * process, so no restore could ever claim it either.
   */
  it('closing the owning PowerShell process ends its inline PTYs and forgets their records', async () => {
    restoreTwoDesktops();
    startInlinePty('process:htop');
    mockSend.mockClear();

    desktopStore.killProcess('d1', 'd1-p0');

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'process:htop' })]);
    await hostEnds('process:htop');
    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'process:htop' });
  });

  it('closing the owning process abandons a spawn still in flight, so its late reply is killed', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');

    desktopStore.killProcess('d1', 'd1-p0');
    mockSend.mockClear();
    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:late', pid: 1, sessionManagerId: 'sm-1' });

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'process:late' })]);
    expect(sent('desktop:recordAttachment')).toEqual([]);
  });

  it('an exit for a process no block holds changes nothing', () => {
    restoreTwoDesktops();
    startInlinePty('process:htop');
    mockSend.mockClear();

    emit('process:exited', { processId: 'process:someone-else', exitCode: 0 });

    expect(sent('desktop:forgetAttachment')).toEqual([]);
  });

  it('the end of a terminal whose tile draws none yet ends the tile: it does not stay "running"', () => {
    const tile = (id: string, daemonProcessId: string) => ({
      id, name: 'claude', type: 'pty', state: 'running', command: 'claude', args: [], sessionKey: id, daemonProcessId,
      connectionStatus: 'Not connected', isForeground: false
    });
    const restored = desktop('d1', true);
    emit('desktop:restored', { desktops: [{ ...restored, processes: [...restored.processes, tile('t-well', 'p-well'), tile('t-bad', 'p-bad')] }] });
    const stateOf = (id: string) => desktopStore.desktops[0].processes.find((p) => p.id === id)?.state;
    expect(stateOf('t-well')).toBeDefined();

    emit('process:exited', { processId: 'p-well', exitCode: 0 });
    emit('process:exited', { processId: 'p-bad', exitCode: 3 });

    expect(stateOf('t-well') ?? 'exited').toBe('exited');
    expect(stateOf('t-bad')).toBe('exited');
  });
});

/**
 * A block restored after a reload (or reattached by a reconnect) carries its process id
 * (`attachSessionId`) but has no LIVE binding until its terminal mounts — another tab, another
 * desktop, a card not yet on screen. Every end of it used to ask the live binding alone: Stop went
 * straight to Dismiss with nothing sent, Dismiss and Close sent nothing, and the block read
 * "Stopped" while the agent in it ran on in the daemon (a claude left working after its user shut
 * it down). Ending such a block ends its process.
 */
describe('ending an inline terminal the page has not mounted since a reload', () => {
  function restoredAgentBlock(processId = 'process:claude'): string {
    const executionId = desktopStore.createPtyExecution('cdsp -c', {
      command: 'claude', args: ['--dangerously-skip-permissions', '-c'], attachSessionId: processId, sessionManagerId: 'sm-1'
    })!;
    expect(executionId).toBeTruthy();
    expect(desktopStore.getLiveInlinePtySession(executionId)).toBeUndefined();
    return executionId;
  }

  it('Stop kills its process instead of offering Dismiss for nothing', () => {
    restoreTwoDesktops();
    const executionId = restoredAgentBlock();
    mockSend.mockClear();

    desktopStore.stopExecution(executionId);

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'process:claude', sessionManagerId: 'sm-1' })]);
    const block = desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)!;
    expect(block.stopEscalated).toBeFalsy();
  });

  it('with the page link down, Dismiss keeps the restore record of the terminal it could not end', () => {
    restoreTwoDesktops();
    const executionId = restoredAgentBlock();
    mockSend.mockClear();
    vi.mocked(getConnectionStatus).mockReturnValue('disconnected');
    try {
      desktopStore.dismissExecution(executionId);
      expect(sent('desktop:forgetAttachment')).toEqual([]);
    } finally {
      vi.mocked(getConnectionStatus).mockReturnValue('connected');
    }
  });

  it('with the page link down, closing a process does nothing: the row never goes without the kill', () => {
    restoreTwoDesktops();
    mockSend.mockClear();
    vi.mocked(getConnectionStatus).mockReturnValue('disconnected');
    try {
      desktopStore.killProcess('d1', 'd1-p0');
      expect(mockSend).not.toHaveBeenCalled();
      expect(desktopStore.desktops.find((d) => d.id === 'd1')?.processes.some((p) => p.id === 'd1-p0')).toBe(true);
    } finally {
      vi.mocked(getConnectionStatus).mockReturnValue('connected');
    }
  });

  it('closing its shell keeps the record of a terminal its host refused to end, and says so', async () => {
    const { notificationStore } = await import('./notifications.svelte');
    const toast = vi.spyOn(notificationStore, 'showToast').mockImplementation(() => undefined);
    restoreTwoDesktops();
    restoredAgentBlock();
    mockSend.mockClear();

    desktopStore.killProcess('d1', 'd1-p0');
    const [{ correlationId }] = sent('process:kill') as { correlationId: string }[];
    emit('process:error', { correlationId, processId: 'process:claude', error: 'The host is not connected.' });
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(sent('desktop:forgetAttachment')).toEqual([]);
    expect(toast).toHaveBeenCalledWith('Could not close the terminal', expect.stringContaining('may still be running'), 'error');
    toast.mockRestore();
  });

  it('Dismiss keeps the restore record of a terminal its host refused to end', async () => {
    restoreTwoDesktops();
    const executionId = restoredAgentBlock();
    mockSend.mockClear();

    desktopStore.dismissExecution(executionId);
    const [{ correlationId }] = sent('process:kill') as { correlationId: string }[];
    emit('process:error', { correlationId, processId: 'process:claude', error: 'The host is not connected.' });
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(sent('desktop:forgetAttachment')).toEqual([]);
  });

  it('Dismiss kills its process and forgets its restore record', async () => {
    restoreTwoDesktops();
    const executionId = restoredAgentBlock();
    mockSend.mockClear();

    desktopStore.dismissExecution(executionId);

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'process:claude' })]);
    await hostEnds('process:claude');
    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'process:claude' }]);
  });

  it('its × (Close: ends the terminal) kills its process', async () => {
    restoreTwoDesktops();
    const executionId = restoredAgentBlock();
    mockSend.mockClear();

    desktopStore.closeTerminalBlock(executionId);

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'process:claude' })]);
    await hostEnds('process:claude');
    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'process:claude' }]);
  });

  it('closing the shell it runs in kills it', async () => {
    restoreTwoDesktops();
    restoredAgentBlock();
    mockSend.mockClear();

    desktopStore.killProcess('d1', 'd1-p0');

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'process:claude' })]);
    await hostEnds('process:claude');
    expect(sent('desktop:forgetAttachment')).toContainEqual({ id: 'process:claude' });
  });

  it('a block that already ended names nothing: clearing it sends no kill', () => {
    restoreTwoDesktops();
    const executionId = restoredAgentBlock('process:done');
    emit('process:exited', { processId: 'process:done', exitCode: 0 });
    expect(desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)!.endTime).toBeDefined();
    mockSend.mockClear();

    desktopStore.clear();

    expect(sent('process:kill')).toEqual([]);
  });
});

/**
 * A spawn is a component's act, but the component can go away before the reply lands — a
 * foreground switch during spawn latency is enough. Its `process:spawned` listener dies with it,
 * and a replacement mounted for the same block used to spawn AGAIN: the first process then ran
 * unseen with nothing holding its id to kill it. The store outlives the component, so it is the
 * store that carries the pending spawn.
 */
describe('an inline PTY spawn in flight', () => {
  it('is offered to the remount instead of being spawned twice', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;

    desktopStore.registerInlineSpawn(executionId, 'corr-1');

    expect(desktopStore.getPendingInlineSpawn(executionId)).toBe('corr-1');
  });

  it('binds to its execution when the reply lands with nothing mounted', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');
    mockSend.mockClear();

    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:htop', pid: 1, sessionManagerId: 'sm-1' });

    expect(desktopStore.getLiveInlinePtySession(executionId)).toBe('process:htop');
    expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
    expect(sent('desktop:recordAttachment')).toEqual([
      expect.objectContaining({ id: 'process:htop', kind: 'pty', desktopId: 'd1' })
    ]);
  });

  it('records the binding once when the component reports it too', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');
    mockSend.mockClear();

    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:htop', pid: 1, sessionManagerId: 'sm-1' });
    desktopStore.recordInlinePtySession(executionId, 'process:htop');

    expect(sent('desktop:recordAttachment')).toHaveLength(1);
  });

  /**
   * A refused spawn is an outcome, not a spawn that never happened. Merely forgetting it left the
   * block open with no pending spawn, so the next mount of the block (a tab switch) spawned the
   * same failing command again — and again on every switch.
   */
  it('ends the block with the refusal when the spawn fails, so a remount shows it instead of retrying', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');

    emit('process:error', { correlationId: 'corr-1', error: 'no such command' });

    expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
    expect(desktopStore.getLiveInlinePtySession(executionId)).toBeUndefined();
    const block = desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)!;
    expect(block.endTime).toBeDefined();
    expect(block.exitCode).toBe(-1);
    expect(block.outputs).toContainEqual({ type: 'error', message: 'no such command' });
  });

  it('a spawn whose agent-slot wait the user cancelled ends with a note, not an error, and files nothing to come back to', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('claude', { args: [] })!;
    const failed = vi.fn();
    const unsubscribe = desktopStore.onInlineSpawnFailed(executionId, failed);
    desktopStore.registerInlineSpawn(executionId, 'corr-1', { command: 'C:\\tools\\claude.exe', cols: 80, rows: 24 });

    emit('process:error', { correlationId: 'corr-1', code: 'slot-cancelled', error: 'Cancelled while waiting for an agent slot' });

    expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
    const block = desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)!;
    expect(block.endTime).toBeDefined();
    expect(block.outputs).toContainEqual({ type: 'info', message: 'Cancelled while waiting for an agent slot; claude did not start' });
    expect(block.outputs.some((o) => o.type === 'error')).toBe(false);
    expect(failed).toHaveBeenCalledOnce();
    unsubscribe();
  });

  it('a cancelled slot wait offers Start again, which re-spawns the request the daemon kept, as a fresh block', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('claude --resume', { command: 'claude', args: ['--resume'], cwd: '/work' })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1', { command: 'claude', args: ['--resume'], cols: 80, rows: 24, cwd: '/work' });

    emit('process:error', { correlationId: 'corr-1', code: 'slot-cancelled', error: 'Cancelled while waiting for an agent slot',
      respawnId: 'rs-0123abcd', why: 'cancelled-by-user' });

    const ended = desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)!;
    expect(ended.outputs).toContainEqual({ type: 'info', message: 'Cancelled while waiting for an agent slot; claude did not start',
      startAgain: { respawnId: 'rs-0123abcd' } });

    // The note is on the execution in the store: a remount (desktop switch) finds it, and Start again works from it.
    expect(desktopStore.startAgainAfterSlotWait(executionId)).toEqual({ ok: true });
    const blocks = desktopStore.executionsForDesktop('d1');
    expect(blocks.some((e) => e.id === executionId)).toBe(false);
    const fresh = blocks[blocks.length - 1];
    expect(fresh.command).toBe('claude --resume');
    expect(fresh.endTime).toBeUndefined();
    expect(fresh.outputs).toEqual([expect.objectContaining({ type: 'pty', command: 'claude', args: ['--resume'], cwd: '/work', respawnOf: 'rs-0123abcd' })]);
  });

  it('a question about the other computer ends the block; Allow and start saves the yes before it asks again', async () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('vim a.txt', { command: 'vim', args: ['a.txt'], sessionManagerId: 'sm-1' })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1', { command: 'vim', args: ['a.txt'], cols: 80, rows: 24 });
    emit('process:error', { correlationId: 'corr-1', code: 'remote-compile', error: 'May it compile?' });

    const block = () => desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId);
    expect(block()!.endTime).toBeDefined();
    expect(block()!.outputs).toContainEqual({ type: 'info', message: 'May it compile?', startAgain: { remoteCompile: true } });
    expect(block()!.outputs.some((o) => o.type === 'error')).toBe(false);

    const answer = (type: string, more = {}) => {
      const asked = sent('process:allow-remote-compile').at(-1)!;
      emit(`process:allow-remote-compile:${type}`, { correlationId: asked.correlationId, ...more });
    };
    // Not saved: nothing starts, and the question stays.
    const refused = desktopStore.allowRemoteCompileAndStart(executionId);
    answer('error', { error: 'could not be saved' });
    expect(await refused).toMatchObject({ ok: false });
    expect(block()).toBeDefined();

    const allowed = desktopStore.allowRemoteCompileAndStart(executionId);
    expect(block()).toBeDefined();
    answer('result');
    expect(await allowed).toEqual({ ok: true });
    expect(block()).toBeUndefined();
    const [pty] = desktopStore.executionsForDesktop('d1').at(-1)!.outputs;
    expect(pty).toMatchObject({ type: 'pty', command: 'vim', args: ['a.txt'] });
  });

  it('a program that never ran ends its block as a failed start, and Start again asks for it afresh', () => {
    restoreTwoDesktops();
    const asked = { command: 'htop', args: ['-d', '5'], cwd: '/work', continueOf: 'process:cut' };
    const executionId = desktopStore.createPtyExecution('htop -d 5', asked)!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');
    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:stuck', pid: 7, sessionManagerId: 'sm-1' });
    emit('process:exited', { processId: 'process:stuck', exitCode: -1, exitCodeKnown: false, failedStart: 'htop did not start within 30 seconds.',
      outcome: { outcome: 'infra-failed', cause: 'never-ran', alerts: true } });

    const ended = desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)!;
    expect(ended.endTime).toBeDefined();
    expect(ended.outcome?.cause).toBe('never-ran');
    expect(ended.outputs).toContainEqual({ type: 'error', message: 'htop did not start within 30 seconds.' });
    expect(ended.outputs).toContainEqual({ type: 'info', message: 'Not started.', startAgain: { replaces: 'process:stuck' } });

    expect(desktopStore.startAgainAfterSlotWait(executionId)).toEqual({ ok: true });
    const blocks = desktopStore.executionsForDesktop('d1');
    expect(blocks.some((e) => e.id === executionId)).toBe(false);
    const [pty] = blocks[blocks.length - 1].outputs;
    expect(pty).toMatchObject({ type: 'pty', command: 'htop', args: ['-d', '5'], cwd: '/work' });
    expect(pty).not.toHaveProperty('continueOf');
  });

  it('a restored block starts what the daemon says was to run, not a shell', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('claude --resume', { args: [], attachSessionId: 'process:stuck' })!;
    emit('process:exited', { processId: 'process:stuck', exitCode: -1, exitCodeKnown: false, failedStart: 'claude did not start.',
      launch: { command: 'claude', args: ['--resume'], cwd: '/work' } });

    expect(desktopStore.startAgainAfterSlotWait(executionId)).toEqual({ ok: true });
    const blocks = desktopStore.executionsForDesktop('d1');
    expect(blocks[blocks.length - 1].outputs[0]).toMatchObject({ type: 'pty', command: 'claude', args: ['--resume'], cwd: '/work' });
  });

  it('a slot wait that ran out says so', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('codex', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-2', { command: 'codex', cols: 80, rows: 24 });
    emit('process:error', { correlationId: 'corr-2', code: 'slot-cancelled', error: 'x', why: 'expired' });
    const ended = desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)!;
    expect(ended.outputs).toContainEqual({ type: 'info', message: 'The wait for an agent slot ran out; codex did not start' });
    expect(desktopStore.startAgainAfterSlotWait(executionId).ok).toBe(false);
  });

  it('a Stop pressed while the spawn is out waits for it, and kills the process the moment it is bound', () => {
    // It used to call the block unreachable and offer Dismiss at once; the terminal then came up
    // and ran on, still bound to a block the user had asked to stop.
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');
    mockSend.mockClear();

    desktopStore.stopExecution(executionId);
    const block = desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)!;
    expect(block.stopRequested).toBe(true);
    expect(block.stopEscalated).toBeFalsy();
    expect(sent('process:kill')).toEqual([]);

    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:htop', pid: 1, sessionManagerId: 'sm-1' });

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'process:htop' })]);
  });

  function dropLink() {
    for (const [listener] of vi.mocked(onConnectionChange).mock.calls as unknown as Array<[(c: unknown) => void]>) {
      listener({ status: 'disconnected' });
    }
  }

  function block(executionId: string) {
    return desktopStore.executionsForDesktop('d1').find((e) => e.id === executionId)!;
  }

  it('a command sent and not confirmed when the link drops ends, and a late start shows it below', async () => {
    vi.stubGlobal('requestAnimationFrame', () => 0);
    vi.stubGlobal('cancelAnimationFrame', () => {});
    restoreTwoDesktops();
    // The tab's own connect answers, then the session it opens there: only then can it send a command.
    for (let i = 0; i < 10; i++) await Promise.resolve();
    const open = [...sent('createSession'), ...sent('workspace:openTab')].find((p) => p.processId === 'd1-p0')!;
    emit('session:created', { sessionId: 'sess-1', processId: 'd1-p0', correlationId: open.correlationId });
    for (let i = 0; i < 5; i++) await Promise.resolve();
    mockSend.mockClear();
    desktopStore.execute('make all');
    const [{ executionId }] = sent('sm:exec') as { executionId: string }[];
    const blocks = () => desktopStore.executionsForDesktop('d1');
    expect(blocks()[0].endTime).toBeUndefined();

    dropLink();
    expect(blocks()).toHaveLength(1);
    expect(blocks()[0].endTime).toBeDefined();
    expect(JSON.stringify(blocks()[0].outputs)).toContain('It may have run');

    emit('sm:exec:started', { sessionId: 'sm-1', executionId: 'x-1', clientExecutionId: executionId });
    expect(blocks()).toHaveLength(2);
    expect(blocks()[1]).toMatchObject({ id: 'x-1', command: 'make all' });
    expect(blocks()[1].endTime).toBeUndefined();
  });

  it('ends with an error when the link drops, so a remount neither reuses nor repeats it', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');
    const told = vi.fn();
    const unsubscribe = desktopStore.onInlineSpawnFailed(executionId, told);

    dropLink();

    expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
    expect(told).toHaveBeenCalledOnce();
    const ended = block(executionId);
    expect(ended.endTime).toBeDefined();
    expect(ended.exitCode).toBe(-1);
    expect(ended.outputs).toContainEqual({ type: 'error', message: expect.stringContaining('link to the backend dropped') });
    unsubscribe();
  });

  it('kills a process whose spawn reply lands after the block gave up on it', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');
    dropLink();
    mockSend.mockClear();

    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:late', pid: 1, sessionManagerId: 'sm-1' });

    expect(sent('process:kill')).toEqual([{ processId: 'process:late', sessionManagerId: 'sm-1' }]);
    expect(desktopStore.getLiveInlinePtySession(executionId)).toBeUndefined();
    expect(sent('desktop:recordAttachment')).toEqual([]);
  });

  // Abandoned spawns are remembered by one helper for both ways a block gives up (a failed spawn,
  // a retired block), and the memory is bounded to the most recent 64.
  it('remembers only the most recent 64 abandoned spawns, whichever way they were abandoned', () => {
    restoreTwoDesktops();
    for (let i = 0; i < 65; i++) {
      const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
      desktopStore.registerInlineSpawn(executionId, `corr-${i}`);
    }
    dropLink();
    mockSend.mockClear();

    emit('process:spawned', { correlationId: 'corr-0', processId: 'process:oldest', pid: 1, sessionManagerId: 'sm-1' });
    emit('process:spawned', { correlationId: 'corr-64', processId: 'process:newest', pid: 2, sessionManagerId: 'sm-1' });

    expect(sent('process:kill')).toEqual([{ processId: 'process:newest', sessionManagerId: 'sm-1' }]);
  });

  it('ends after 30s of silence, and a progress heartbeat restarts the deadline', () => {
    vi.useFakeTimers();
    try {
      restoreTwoDesktops();
      const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
      desktopStore.registerInlineSpawn(executionId, 'corr-1');

      vi.advanceTimersByTime(25_000);
      emit('rpc:progress', { correlationId: 'corr-1' });
      vi.advanceTimersByTime(25_000);
      expect(desktopStore.getPendingInlineSpawn(executionId)).toBe('corr-1');
      expect(block(executionId).endTime).toBeUndefined();

      vi.advanceTimersByTime(6_000);
      expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
      expect(block(executionId).outputs).toContainEqual({ type: 'error', message: expect.stringContaining('stopped answering') });
    } finally {
      vi.useRealTimers();
    }
  });

  it('a spawn that is answered has no deadline left to fire', () => {
    vi.useFakeTimers();
    try {
      restoreTwoDesktops();
      const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
      desktopStore.registerInlineSpawn(executionId, 'corr-1');
      emit('process:spawned', { correlationId: 'corr-1', processId: 'process:htop', pid: 1, sessionManagerId: 'sm-1' });

      vi.advanceTimersByTime(60_000);

      expect(block(executionId).endTime).toBeUndefined();
      expect(desktopStore.getLiveInlinePtySession(executionId)).toBe('process:htop');
    } finally {
      vi.useRealTimers();
    }
  });

  it('ignores a reply that belongs to another block', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');

    emit('process:spawned', { correlationId: 'corr-other', processId: 'process:other', pid: 2, sessionManagerId: 'sm-1' });

    expect(desktopStore.getPendingInlineSpawn(executionId)).toBe('corr-1');
    expect(desktopStore.getLiveInlinePtySession(executionId)).toBeUndefined();
  });

  // -- The daemon forgot the session manager (it restarted under this page) ----------------------
  // `/x htop` is answered "Session manager '…' not found", tagged `session-manager-gone` by the GUI.
  // Nothing was started, so the same contract as sm:exec's retry applies: rebind the owning process
  // once and spawn again under the new manager, with a fresh correlation id.

  const GONE = { error: "Session manager 'sm-old' not found", code: 'session-manager-gone' };
  const REQUEST = { command: 'htop', args: [], cols: 80, rows: 24 };

  /** Lets the rebind's promise chain (connect → rebind → resend) run to the end. */
  const settle = async () => {
    if (vi.isFakeTimers()) await vi.advanceTimersByTimeAsync(0);
    else await new Promise<void>((resolve) => setTimeout(resolve, 0));
  };

  /** A block with a spawn in flight, once the boot connects have settled. */
  async function pendingSpawn(): Promise<string> {
    restoreTwoDesktops();
    await settle();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1', REQUEST);
    mockSend.mockClear();
    mockCreateSessionManager.mockClear();
    return executionId;
  }

  it('refused once: rebinds the owning process and resends under the new manager', async () => {
    const executionId = await pendingSpawn();
    mockCreateSessionManager.mockResolvedValueOnce({ sessionManagerId: 'sm-new' });
    const resent = vi.fn();
    const failed = vi.fn();
    const unsubscribe = [
      desktopStore.onInlineSpawnResent(executionId, resent),
      desktopStore.onInlineSpawnFailed(executionId, failed)
    ];

    emit('process:error', { correlationId: 'corr-1', ...GONE });

    // The refusal does not end the block: the rebind is out, and the spawn is still pending.
    expect(block(executionId).endTime).toBeUndefined();
    expect(desktopStore.getPendingInlineSpawn(executionId)).toBe('corr-1');
    await settle();

    // The process was reconnected under its own key...
    expect(mockCreateSessionManager).toHaveBeenCalledOnce();
    expect(mockCreateSessionManager.mock.calls[0][3]).toBe('d1-p0');
    // ...and the spawn went out again, under the new manager and a fresh correlation id.
    const spawns = sent('process:spawn');
    expect(spawns).toEqual([expect.objectContaining({ sessionManagerId: 'sm-new', command: 'htop', cols: 80, rows: 24 })]);
    const correlationId = spawns[0].correlationId as string;
    expect(correlationId).toBeTruthy();
    expect(correlationId).not.toBe('corr-1');
    expect(desktopStore.getPendingInlineSpawn(executionId)).toBe(correlationId);
    expect(resent).toHaveBeenCalledWith(correlationId);
    expect(failed).not.toHaveBeenCalled();
    // The block names the new manager, so its kill, input and restore record address it.
    const pty = block(executionId).outputs.find((o) => o.type === 'pty');
    expect(pty && pty.type === 'pty' ? pty.sessionManagerId : undefined).toBe('sm-new');

    emit('process:spawned', { correlationId, processId: 'process:htop', pid: 1, sessionManagerId: 'sm-new' });

    expect(desktopStore.getLiveInlinePtySession(executionId)).toBe('process:htop');
    expect(block(executionId).endTime).toBeUndefined();
    unsubscribe.forEach((u) => u());
  });

  it('refused twice: ends the block with the refusal, without a third spawn', async () => {
    const executionId = await pendingSpawn();
    mockCreateSessionManager.mockResolvedValueOnce({ sessionManagerId: 'sm-new' });
    const failed = vi.fn();
    const unsubscribe = desktopStore.onInlineSpawnFailed(executionId, failed);

    emit('process:error', { correlationId: 'corr-1', ...GONE });
    await settle();
    const correlationId = sent('process:spawn')[0].correlationId as string;
    emit('process:error', { correlationId, sessionManagerId: 'sm-new', ...GONE });
    await settle();

    expect(sent('process:spawn')).toHaveLength(1);
    expect(mockCreateSessionManager).toHaveBeenCalledOnce();
    expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
    expect(failed).toHaveBeenCalledOnce();
    const ended = block(executionId);
    expect(ended.endTime).toBeDefined();
    expect(ended.exitCode).toBe(-1);
    expect(ended.outputs).toContainEqual({ type: 'error', message: GONE.error });
    unsubscribe();
  });

  it('a failed rebind ends the block with the refusal', async () => {
    const executionId = await pendingSpawn();
    mockCreateSessionManager.mockRejectedValueOnce(new Error('connect refused'));

    emit('process:error', { correlationId: 'corr-1', ...GONE });
    await settle();

    expect(sent('process:spawn')).toEqual([]);
    expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
    expect(block(executionId).outputs).toContainEqual({ type: 'error', message: GONE.error });
  });

  it('a block dismissed while the rebind is out is not spawned again', async () => {
    const executionId = await pendingSpawn();
    let connect!: (value: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((resolve) => { connect = resolve; }));

    emit('process:error', { correlationId: 'corr-1', ...GONE });
    await settle();
    desktopStore.dismissExecution(executionId);
    connect({ sessionManagerId: 'sm-new' });
    await settle();

    expect(sent('process:spawn')).toEqual([]);
    expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
    expect(block(executionId).dismissed).toBe('user');
  });

  it('a block stopped while the rebind is out is ended, not spawned again', async () => {
    const executionId = await pendingSpawn();
    let connect!: (value: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((resolve) => { connect = resolve; }));

    emit('process:error', { correlationId: 'corr-1', ...GONE });
    await settle();
    // Stop waits on a spawn that is still out rather than calling the block unreachable.
    desktopStore.stopExecution(executionId);
    expect(block(executionId).stopRequested).toBe(true);
    connect({ sessionManagerId: 'sm-new' });
    await settle();

    expect(sent('process:spawn')).toEqual([]);
    expect(sent('process:kill')).toEqual([]);
    expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
    expect(block(executionId).endTime).toBeDefined();
  });

  it('a dropped link while the rebind is out ends the spawn, and the rebind does not revive it', async () => {
    const executionId = await pendingSpawn();
    let connect!: (value: { sessionManagerId: string }) => void;
    mockCreateSessionManager.mockReturnValueOnce(new Promise((resolve) => { connect = resolve; }));

    emit('process:error', { correlationId: 'corr-1', ...GONE });
    await settle();
    dropLink();
    connect({ sessionManagerId: 'sm-new' });
    await settle();

    expect(sent('process:spawn')).toEqual([]);
    expect(block(executionId).outputs).toContainEqual({ type: 'error', message: expect.stringContaining('link to the backend dropped') });
  });

  it('the resent spawn has the full silence deadline again', async () => {
    vi.useFakeTimers();
    try {
      const executionId = await pendingSpawn();
      mockCreateSessionManager.mockResolvedValueOnce({ sessionManagerId: 'sm-new' });
      emit('process:error', { correlationId: 'corr-1', ...GONE });
      await settle();
      expect(sent('process:spawn')).toHaveLength(1);

      vi.advanceTimersByTime(29_000);
      expect(block(executionId).endTime).toBeUndefined();
      vi.advanceTimersByTime(2_000);
      expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
      expect(block(executionId).outputs).toContainEqual({ type: 'error', message: expect.stringContaining('stopped answering') });
    } finally {
      vi.useRealTimers();
    }
  });

  it('a spawn registered without its request is not resent', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');
    mockSend.mockClear();

    emit('process:error', { correlationId: 'corr-1', ...GONE });

    expect(sent('process:spawn')).toEqual([]);
    expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
    expect(block(executionId).outputs).toContainEqual({ type: 'error', message: GONE.error });
  });
});

/**
 * Restore issues several one-shot bus subscriptions per desktop (sm:processes, sm:history ...).
 * They are tracked so cleanup() can drop one whose reply never comes, but a tracked entry that
 * has fired must drop itself — otherwise every reload and reattach leaves a few dead closures
 * behind, for the life of the page.
 */
describe('one-shot restore subscriptions', () => {
  it('release their tracking entry once the reply arrives', async () => {
    const baseline = desktopStore.trackedSubscriptionCount;

    emit('desktop:restored', {
      desktops: [desktop('d1', true, [
        { id: 'process:old', kind: 'pty', command: 'htop', ownerProcessId: 'd1-p0', daemonInstanceId: 'daemon-A' }
      ])]
    });
    // Let createSessionManager resolve so reattachPtySessions and restoreTranscript subscribe.
    await Promise.resolve();
    await Promise.resolve();
    expect(sent('sm:list-processes').map((p) => p.sessionManagerId)).toEqual(['sm-1']);
    // Correlated now (rpc.ts mints the id), so match the routing field rather than the whole body.
    expect(sent('sm:get-history')).toEqual([expect.objectContaining({ sessionManagerId: 'sm-1' })]);
    expect(typeof sent('sm:get-history')[0].correlationId).toBe('string');
    // One per reply, and the history request's listener for commands that end meanwhile.
    expect(desktopStore.trackedSubscriptionCount).toBe(baseline + 3);

    emit('sm:processes', { sessionManagerId: 'sm-1', processes: [{ id: 'process:old', kind: 'pty', state: 'running', name: 'htop' }] });
    expect(desktopStore.trackedSubscriptionCount).toBe(baseline + 2);

    emit('sm:history', { sessionManagerId: 'sm-1', entries: [] });
    expect(desktopStore.trackedSubscriptionCount).toBe(baseline);

    // The reattached PTY is live again and known to the registry-less restore path.
    expect(desktopStore.executionsForDesktop('d1').some((e) => e.command === 'htop')).toBe(true);
  });

  it('a reply for a different session manager does not settle them', async () => {
    const baseline = desktopStore.trackedSubscriptionCount;
    emit('desktop:restored', {
      desktops: [desktop('d1', true, [
        { id: 'process:old', kind: 'pty', command: 'htop', ownerProcessId: 'd1-p0', daemonInstanceId: 'daemon-A' }
      ])]
    });
    await Promise.resolve();
    await Promise.resolve();

    emit('sm:processes', { sessionManagerId: 'sm-other', processes: [] });
    expect(desktopStore.trackedSubscriptionCount).toBe(baseline + 3);

    emit('sm:processes', { sessionManagerId: 'sm-1', processes: [] });
    emit('sm:history', { sessionManagerId: 'sm-1', entries: [] });
    expect(desktopStore.trackedSubscriptionCount).toBe(baseline);
  });
});

/**
 * A spawn is the component's act, but it is answered whenever the daemon answers — and the user
 * can detach the desktop in between. Detaching keeps the desktop's work running by design, so a
 * spawn landing then still belongs to it: it must be recorded against the detached desktop.
 * Resolving the owner among the TABS only skipped the record, and a reload then spawned the
 * terminal a second time (or lost the inline one).
 */
describe('a spawn that lands while its desktop is detached', () => {
  it('is still recorded against that desktop', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');

    desktopStore.closeDesktop('d1');
    mockSend.mockClear();
    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:htop', pid: 1, sessionManagerId: 'sm-1' });

    expect(desktopStore.getLiveInlinePtySession(executionId)).toBe('process:htop');
    expect(sent('desktop:recordAttachment')).toEqual([
      expect.objectContaining({ id: 'process:htop', kind: 'pty', desktopId: 'd1', ownerProcessId: 'd1-p0' })
    ]);
  });

  it('binds a PTY tile\'s daemon process on its record', () => {
    emit('desktop:restored', { desktops: [desktop('d1', true), desktop('d2', false)] });
    const tileId = desktopStore.createPtyProcess('d1', 'htop', [], 'sm-tile', undefined, 'tile-1', 'tile-1');
    const executionId = desktopStore.executionsForDesktop('d1')
      .find((e) => e.outputs.some((o) => o.type === 'pty'))!.id;
    desktopStore.registerInlineSpawn(executionId, 'corr-tile');

    desktopStore.closeDesktop('d1');
    mockSend.mockClear();
    emit('process:spawned', { correlationId: 'corr-tile', processId: 'process:tile', pid: 1, sessionManagerId: 'sm-tile' });

    expect(tileId).toBe('tile-1');
    expect(sent('desktop:updateProcess')).toEqual([
      expect.objectContaining({ processId: 'tile-1', daemonProcessId: 'process:tile', sessionKey: 'tile-1' })
    ]);
  });
});

/**
 * A tile's command is started once, whichever window asks: each names the tile it starts and the process the tile had,
 * and the daemon gives a second one what the first started (`existing`), or how that ended (`ended`).
 */
describe('a terminal tile that another window may start too', () => {
  function tileBlock(): string {
    emit('desktop:restored', { desktops: [desktop('d1', true), desktop('d2', false)] });
    desktopStore.createPtyProcess('d1', 'htop', [], 'sm-tile', undefined, 'tile-1', 'tile-1');
    return desktopStore.executionsForDesktop('d1').find((e) => e.outputs.some((o) => o.type === 'pty'))!.id;
  }

  it('names the tile with its spawn; a program typed in a shell names none', () => {
    const tile = tileBlock();
    expect(desktopStore.tileStartOf(tile)).toEqual({ startOf: 'tile-1' });
    expect(desktopStore.tileStartOf(desktopStore.createPtyExecution('htop', { args: [] })!)).toBeUndefined();

    processStore.spawnProcess('sm-tile', 'htop', 80, 24, [], true, undefined, undefined, undefined, undefined, undefined, undefined, undefined,
      desktopStore.tileStartOf(tile));
    expect(sent('process:spawn')).toEqual([expect.objectContaining({ startOf: 'tile-1' })]);
  });

  // The other window may show it by now, and this one's tile is its tile.
  it('is shown, not killed, when its answer comes after this window gave up', () => {
    const tile = tileBlock();
    desktopStore.registerInlineSpawn(tile, 'corr-1');
    for (const [listener] of vi.mocked(onConnectionChange).mock.calls as unknown as Array<[(c: unknown) => void]>) {
      listener({ status: 'disconnected' });
    }
    mockSend.mockClear();
    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:late', pid: 1, sessionManagerId: 'sm-tile' });

    expect(sent('process:kill')).toEqual([]);
    const blocks = desktopStore.executionsForDesktop('d1');
    expect(blocks.map((e) => e.id)).not.toContain(tile);
    expect(blocks).toEqual([expect.objectContaining({ outputs: [expect.objectContaining({ type: 'pty', attachSessionId: 'process:late' })] })]);
    expect(sent('desktop:updateProcess')).toContainEqual(expect.objectContaining({ processId: 'tile-1', daemonProcessId: 'process:late' }));
  });

  it('that did not start offers Start again, which names the tile again', () => {
    const tile = tileBlock();
    desktopStore.registerInlineSpawn(tile, 'corr-1');
    emit('process:error', { correlationId: 'corr-1', error: 'Not started: this host could not save a record of it.' });
    const ended = desktopStore.executionsForDesktop('d1').find((e) => e.id === tile)!;
    expect(ended.outputs).toContainEqual({ type: 'error', message: 'Not started: this host could not save a record of it.' });
    expect(ended.outputs).toContainEqual(expect.objectContaining({ type: 'info', startAgain: {} }));

    expect(desktopStore.startAgainAfterSlotWait(tile)).toEqual({ ok: true });
    const [again] = desktopStore.executionsForDesktop('d1');
    expect(again.id).not.toBe(tile);
    expect(again.outputs[0]).toMatchObject({ type: 'pty', command: 'htop', tileStart: { startOf: 'tile-1' } });
  });

  // The daemon has a start on record for the tile, so the new one has to name the process it takes the place of.
  it('whose program never ran is started again in the place of that process', () => {
    const tile = tileBlock();
    desktopStore.registerInlineSpawn(tile, 'corr-1');
    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:stuck', pid: 7, sessionManagerId: 'sm-tile' });
    emit('process:exited', { processId: 'process:stuck', exitCode: -1, exitCodeKnown: false, failedStart: 'htop did not start.' });
    const process = () => desktopStore.desktops.find((d) => d.id === 'd1')!.processes.find((p) => p.id === 'tile-1');
    expect(process()?.state).toBe('exited');

    expect(desktopStore.startAgainAfterSlotWait(tile)).toEqual({ ok: true });
    expect(process()?.state).toBe('running');
    const [again] = desktopStore.executionsForDesktop('d1');
    expect(again.outputs[0]).toMatchObject({ type: 'pty', command: 'htop', tileStart: { startOf: 'tile-1', replaces: 'process:stuck' } });
  });

  // The daemon restarted before any window had recorded the tile's process: it ran, so it is not started by itself.
  it('that went with a stopped server is brought back as a restart casualty, not started and not called finished', async () => {
    const tile = tileBlock();
    desktopStore.registerInlineSpawn(tile, 'corr-1');
    mockSend.mockClear();
    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:cut', pid: 0, sessionManagerId: 'sm-tile', existing: true,
      ended: { exitCode: null, lostWith: 'daemon-old' } });
    expect(sent('desktop:updateProcess')).toContainEqual(expect.objectContaining({ processId: 'tile-1', daemonProcessId: 'process:cut', daemonInstanceId: 'daemon-old' }));
    await vi.waitFor(() => expect(sent('sm:list-processes')).toContainEqual(
      expect.objectContaining({ verify: [{ id: 'process:cut', daemonInstanceId: 'daemon-old' }] })));
    expect(sent('process:spawn')).toEqual([]);
    expect(desktopStore.executionsForDesktop('d1').map((e) => e.id)).not.toContain(tile);
  });

  it('that has ended already ends this block too, and says that another window started it', () => {
    const tile = tileBlock();
    desktopStore.registerInlineSpawn(tile, 'corr-1');
    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:theirs', pid: 0, sessionManagerId: 'sm-tile', existing: true, ended: { exitCode: 3 } });
    // The tile hands the front to the shell, as on any exit.
    desktopStore.foregroundProcess('d1', 'tile-1');
    const block = desktopStore.executionsForDesktop('d1').find((e) => e.id === tile)!;
    expect(block.endTime).toBeTruthy();
    expect(block.exitCode).toBe(3);
    expect(block.outputs).toContainEqual({ type: 'info', message: 'Another window started this, and it has ended.' });
  });
});

/**
 * "Couldn't dock htop": a PTY typed at a PowerShell prompt is a block, not a desktop process,
 * and docking was only offered for desktop processes (the taskbar menu — which does not even
 * render on a tab with one process). Docking such a terminal promotes it to a docked tile bound
 * to the SAME running process, on the same host.
 */
describe('docking an inline terminal', () => {
  function restoreWslTab() {
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'd1', sortOrder: 0, isActive: true, foregroundProcessId: 'd1-p0',
        processes: [{
          id: 'd1-p0', name: 'Ubuntu', type: 'powershell', state: 'running', isForeground: true,
          sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu-24.04'
        }]
      }]
    });
  }

  it('moves a running inline htop on a WSL tab to a docked tile on the same process', async () => {
    restoreWslTab();
    await Promise.resolve();
    await Promise.resolve();
    const executionId = startInlinePty('process:htop');
    mockSend.mockClear();

    const outcome = desktopStore.dockTerminal(executionId);

    expect(outcome.ok).toBe(true);
    const tileId = (outcome as { processId: string }).processId;
    const desktop = desktopStore.desktops[0];
    const tile = desktop.processes.find((p) => p.id === tileId)!;
    expect(tile).toMatchObject({
      type: 'pty', daemonProcessId: 'process:htop', sessionManagerId: 'sm-1', sessionKey: 'd1-p0',
      source: { kind: 'wsl', uri: 'wsl://Ubuntu-24.04' }
    });
    expect(dockStore.dockedFor('d1')).toEqual([tileId]);
    // The prompt the user typed into stays in front; the terminal is on the rail.
    expect(desktop.foregroundProcessId).toBe('d1-p0');
    // Nothing was killed or respawned: the tile attaches to the running process.
    expect(sent('process:kill')).toEqual([]);
    expect(sent('process:spawn')).toEqual([]);
    expect(sent('desktop:addProcess')).toEqual([
      expect.objectContaining({ desktopId: 'd1', process: expect.objectContaining({ id: tileId, daemonProcessId: 'process:htop' }) })
    ]);
    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'process:htop' }]);
    // The block left the transcript; the tile's terminal attaches to the same process.
    expect(desktopStore.executionsForDesktop('d1').some((e) => e.id === executionId)).toBe(false);
    desktopStore.foregroundProcess('d1', tileId);
    const attach = desktopStore.executionsForDesktop('d1')
      .flatMap((e) => e.outputs).find((o) => o.type === 'pty');
    expect(attach).toMatchObject({ attachSessionId: 'process:htop', sessionManagerId: 'sm-1' });
  });

  // Docking flushes (dock.svelte `setDocked`). Flushed with the new tile in front, the tab's
  // transcript was painted out and back in, and every block in it remounted: a completed terminal
  // came back empty, and one whose exit the daemon had not yet reported re-attached to a dead
  // process ("Cannot attach process in state 'Exited'"). The owner is back in front before then.
  it('never shows the new tile in front, so the tab\'s other blocks are not remounted', async () => {
    restoreWslTab();
    await Promise.resolve();
    await Promise.resolve();
    startInlinePty('process:git');
    const executionId = startInlinePty('process:htop');
    const foregroundWhenDocked: (string | null)[] = [];
    const dockSpy = vi.spyOn(dockStore, 'dock').mockImplementation(() => {
      foregroundWhenDocked.push(desktopStore.desktops[0].foregroundProcessId);
    });

    try {
      const outcome = desktopStore.dockTerminal(executionId);
      expect(outcome.ok).toBe(true);
      expect(foregroundWhenDocked).toEqual(['d1-p0']);
    } finally {
      dockSpy.mockRestore();
    }
  });

  it('closing the docked tile kills only its own process, not its tab\'s other terminals', async () => {
    restoreWslTab();
    await Promise.resolve();
    await Promise.resolve();
    const docked = startInlinePty('process:htop');
    startInlinePty('process:other');
    processStore.adoptProcess('process:other', 'sm-1', 'top');
    const outcome = desktopStore.dockTerminal(docked) as { ok: true; processId: string };
    mockSend.mockClear();
    mockDisconnect.mockClear();

    desktopStore.killProcess('d1', outcome.processId);

    // Ended in the tab's manager as the docked tile: its own terminal, riding the TAB's session
    // key — so the backend's naming (DesktopStopNames) names that terminal and never the tab's
    // shell or its other one.
    expect(mockDisconnect).toHaveBeenCalledOnce();
    const [, ending] = mockDisconnect.mock.calls[0] as [string, Record<string, unknown>];
    expect(ending).toMatchObject({ processId: outcome.processId, type: 'pty', daemonProcessId: 'process:htop', sessionKey: 'd1-p0' });
  });

  // Docking moves the terminal from the tab's transcript to the tile. The tab's reconnect re-verify
  // still listed it under the tab, found no block there, and made a NEW one — which attached and
  // took the stream from the docked tile, whose terminal then froze while its card kept updating.
  it('a reconnect after docking keeps the terminal in its tile: no new block in the tab', async () => {
    restoreWslTab();
    await Promise.resolve();
    await Promise.resolve();
    const executionId = startInlinePty('process:htop');
    const outcome = desktopStore.dockTerminal(executionId) as { ok: true; processId: string };
    expect(outcome.ok).toBe(true);
    mockSend.mockClear();

    const key = processConnectionKey(desktopStore.desktops[0].processes.find((p) => p.id === 'd1-p0')!);
    emit('connection:stateChanged', { connectionKey: key, state: 'disconnected' });
    emit('connection:stateChanged', { connectionKey: key, state: 'connected' });
    for (let i = 0; i < 20; i++) await Promise.resolve();
    expect(sent('sm:list-processes').length).toBeGreaterThan(0);
    for (const req of sent('sm:list-processes')) {
      emit('sm:processes', {
        correlationId: req.correlationId, sessionManagerId: req.sessionManagerId, daemonInstanceId: 'daemon-A',
        processes: [{ id: 'process:htop', kind: 'pty', state: 'running' }]
      });
    }
    for (let i = 0; i < 20; i++) await Promise.resolve();

    const tabBlocks = desktopStore.executionsForDesktop('d1')
      .filter((e) => e.outputs.some((o) => o.type === 'pty' && (o as { attachSessionId?: string }).attachSessionId === 'process:htop'));
    expect(tabBlocks).toEqual([]);
  });

  // A docked terminal had no way back into the transcript it came from: undocking showed the tile
  // as a tab of its own (or a pane), and nothing turned a tile back into a block. Putting it back
  // is the dock's inverse — same process, nothing killed or respawned, the tile gone.
  it('a docked terminal goes back into the main panel: a block in its shell, on the same process', async () => {
    restoreWslTab();
    await Promise.resolve();
    await Promise.resolve();
    const executionId = startInlinePty('process:htop');
    const { processId: tileId } = desktopStore.dockTerminal(executionId) as { ok: true; processId: string };
    expect(desktopStore.canMergeTerminal('d1', tileId)).toBe(true);
    mockSend.mockClear();

    const outcome = desktopStore.mergeTerminal('d1', tileId);

    expect(outcome).toEqual({ ok: true, processId: 'd1-p0', daemonProcessId: 'process:htop' });
    const desktop = desktopStore.desktops[0];
    expect(desktop.processes.map((p) => p.id)).toEqual(['d1-p0']);
    expect(desktop.foregroundProcessId).toBe('d1-p0');
    expect(sent('process:kill')).toEqual([]);
    expect(sent('process:spawn')).toEqual([]);
    expect(sent('desktop:removeProcess')).toEqual([expect.objectContaining({ processId: tileId })]);
    const blocks = desktopStore.executionsForDesktop('d1')
      .filter((e) => e.outputs.some((o) => o.type === 'pty' && (o as { attachSessionId?: string }).attachSessionId === 'process:htop'));
    expect(blocks).toHaveLength(1);
    expect(blocks[0].command).toBe('htop');
    expect(blocks[0].outputs.find((o) => o.type === 'pty')).toMatchObject({ sessionManagerId: 'sm-1' });
  });

  it('a tile with no shell on its session cannot go into the main panel, and stays', async () => {
    restoreWslTab();
    await Promise.resolve();
    await Promise.resolve();
    const executionId = startInlinePty('process:htop');
    const { processId: tileId } = desktopStore.dockTerminal(executionId) as { ok: true; processId: string };
    // Moved to a desktop whose shell runs in another session: no block there could be verified.
    mockCreateSessionManager.mockResolvedValueOnce({ sessionManagerId: 'sm-2' });
    desktopStore.createDesktop('Two', undefined, { id: 'd2', activate: false });
    for (let i = 0; i < 10; i++) await Promise.resolve();
    expect(desktopStore.moveProcess(tileId, 'd2')).toBe(true);

    expect(desktopStore.canMergeTerminal('d2', tileId)).toBe(false);
    expect(desktopStore.mergeTerminal('d2', tileId).ok).toBe(false);
    expect(desktopStore.desktops.find((d) => d.id === 'd2')!.processes.some((p) => p.id === tileId)).toBe(true);
  });

  it('a terminal shown in a main panel is not given a second, tile, terminal by an adopt', async () => {
    restoreWslTab();
    await Promise.resolve();
    await Promise.resolve();
    startInlinePty('process:htop');
    const before = desktopStore.desktops[0].processes.length;

    expect(desktopStore.adoptTerminal('d1', { processId: 'process:htop', sessionManagerId: 'sm-1', command: 'htop' })).toBe(true);
    expect(desktopStore.desktops[0].processes).toHaveLength(before);
  });

  it('an unplaced terminal is shown in the main panel of a shell on its session', async () => {
    restoreWslTab();
    await Promise.resolve();
    await Promise.resolve();
    mockSend.mockClear();

    expect(desktopStore.showTerminalInline('d1', { processId: 'process:agy', sessionManagerId: 'sm-1', command: 'agy', args: [] })).toBe(true);
    expect(desktopStore.desktops[0].processes.map((p) => p.id)).toEqual(['d1-p0']);
    expect(sent('process:spawn')).toEqual([]);
    expect(desktopStore.showTerminalInline('d1', { processId: 'process:x', sessionManagerId: 'sm-elsewhere', command: 'x', args: [] })).toBe(false);
  });

  it('moves an inline terminal to another desktop without ending it', async () => {
    restoreWslTab();
    await Promise.resolve();
    await Promise.resolve();
    desktopStore.createDesktop('Two', undefined, { id: 'd2', activate: false });
    const executionId = startInlinePty('process:htop');

    const outcome = desktopStore.moveTerminal(executionId, 'd2');

    expect(outcome.ok).toBe(true);
    expect(sent('process:kill')).toEqual([]);
    const moved = desktopStore.desktops.find((d) => d.id === 'd2')!.processes
      .find((p) => p.id === (outcome as { processId: string }).processId);
    expect(moved).toMatchObject({ type: 'pty', daemonProcessId: 'process:htop' });
    expect(desktopStore.executionsForDesktop('d1').some((e) => e.id === executionId)).toBe(false);
  });

  it('a terminal whose spawn has not answered yet says so instead of docking nothing', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    const outcome = desktopStore.dockTerminal(executionId);
    expect(outcome.ok).toBe(false);
    expect(dockStore.dockedFor('d1')).toEqual([]);
  });
});

/**
 * Every act that removes blocks retires everything the page holds for them through one path
 * (process-runtime.ts). Each used to clear its own subset: a cleared block's spawn still bound
 * its late process to nothing, and a shut-down desktop kept every route and terminal binding.
 */
describe('retiring what the page holds for removed blocks', () => {
  it('a block closed while its spawn is out abandons the spawn: the late process is killed', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');

    desktopStore.closeTerminalBlock(executionId);
    mockSend.mockClear();
    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:late', pid: 1, sessionManagerId: 'sm-1' });

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'process:late' })]);
    expect(sent('desktop:recordAttachment')).toEqual([]);
    expect(desktopStore.getLiveInlinePtySession(executionId)).toBeUndefined();
  });

  it('a clear while the spawn is out keeps the block: the late process binds to it', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');

    desktopStore.clear();
    mockSend.mockClear();
    emit('process:spawned', { correlationId: 'corr-1', processId: 'process:late', pid: 1, sessionManagerId: 'sm-1' });

    expect(sent('process:kill')).toEqual([]);
    expect(desktopStore.getLiveInlinePtySession(executionId)).toBe('process:late');
  });

  it('shutting a desktop down retires its processes\' terminal bindings and transcripts', async () => {
    restoreTwoDesktops();
    const executionId = startInlinePty('process:htop');

    const done = desktopStore.shutdownDesktop('d1');
    const [request] = sent('desktop:shutdown');
    emit('desktop:shutdown:result', { correlationId: request.correlationId });
    expect(await done).toEqual({ ok: true });

    expect(desktopStore.getLiveInlinePtySession(executionId)).toBeUndefined();
    expect(desktopStore.executionsForDesktop('d1')).toEqual([]);
  });
});

/**
 * "I hit Ctrl+C and exited out of claude in WSL and the command line was stuck in Connecting":
 * a tile has no PowerShell session, so while it stays in front the input is disabled, and it
 * used to say "Connecting..." with no connect running to ever end it. The front now goes back to
 * a live process when the tile's program exits or the front process is backgrounded, and the
 * input says "Connecting..." only for a session that is actually waiting on one.
 */
describe('the front after a tile ends', () => {
  // Store getters are $derived, which the server build vitest resolves does not recompute, so
  // these read the store's state; frontKindOf (CommandInput.test.ts) covers the derivation.
  const frontProcess = () => {
    const d = desktopStore.desktops.find((x) => x.id === 'd1')!;
    return d.processes.find((p) => p.id === d.foregroundProcessId);
  };

  function spawnTile(tileId: string) {
    const before = new Set(desktopStore.executionsForDesktop('d1').map((e) => e.id));
    desktopStore.createPtyProcess('d1', 'claude', [], 'sm-tile', undefined, tileId, tileId);
    const executionId = desktopStore.executionsForDesktop('d1')
      .find((e) => !before.has(e.id) && e.outputs.some((o) => o.type === 'pty'))!.id;
    desktopStore.registerInlineSpawn(executionId, `corr-${tileId}`);
    emit('process:spawned', { correlationId: `corr-${tileId}`, processId: `process:${tileId}`, pid: 1, sessionManagerId: 'sm-tile' });
    return executionId;
  }

  const front = () => desktopStore.desktops.find((d) => d.id === 'd1')!.foregroundProcessId;

  it('hands the front back to the PowerShell process when the tile\'s program exits', () => {
    restoreTwoDesktops();
    spawnTile('tile-1');
    expect(front()).toBe('tile-1');
    expect(frontKindOf(frontProcess())).toBe('terminal');

    emit('process:exited', { processId: 'process:tile-1', exitCode: 130 });

    expect(front()).toBe('d1-p0');
    expect(frontKindOf(frontProcess())).toBe('session');
    const tile = desktopStore.desktops.find((d) => d.id === 'd1')!.processes.find((p) => p.id === 'tile-1');
    expect(tile?.state).toBe('exited');
    // How it ended goes with it: the lists keep a failed one until it has been seen (ended-leave.ts).
    expect(tile?.exitCode).toBe(130);
    expect(sent('desktop:setForeground')).toContainEqual(expect.objectContaining({ processId: 'd1-p0' }));
  });

  it('keeps a tile running when the process it replaced exits after its restart', () => {
    // A server replace at startup: the tile was reattached to its process on the old daemon, the
    // replace killed it, the tile restarted its program — and the old exit arrived last. All five
    // restarted tiles were marked exited, so the Inbox (which skips exited processes) listed none.
    restoreTwoDesktops();
    spawnTile('tile-1');
    const restart = desktopStore.createPtyExecutionOn({ desktopId: 'd1', processId: 'tile-1' }, 'claude',
      { command: 'claude', args: [], sessionManagerId: 'sm-tile' })!;
    desktopStore.registerInlineSpawn(restart, 'corr-restart');
    emit('process:spawned', { correlationId: 'corr-restart', processId: 'process:tile-1-new', pid: 2, sessionManagerId: 'sm-tile' });

    emit('process:exited', { processId: 'process:tile-1', exitCode: 143 });

    const tile = () => desktopStore.desktops.find((d) => d.id === 'd1')!.processes.find((p) => p.id === 'tile-1');
    expect(tile()?.state).toBe('running');
    expect(front()).toBe('tile-1');

    // Its own program ending still retires it.
    emit('process:exited', { processId: 'process:tile-1-new', exitCode: 0 });
    expect(tile()?.state).toBe('exited');
    expect(front()).toBe('d1-p0');
  });

  it('never hands the front to another tile that has already exited', () => {
    restoreTwoDesktops();
    spawnTile('tile-1');
    spawnTile('tile-2');
    emit('process:exited', { processId: 'process:tile-1', exitCode: 0 });
    desktopStore.foregroundProcess('d1', 'tile-2');

    emit('process:exited', { processId: 'process:tile-2', exitCode: 0 });

    expect(front()).toBe('d1-p0');
  });

  it('backgrounding the only process leaves it in front rather than leaving nothing there', () => {
    emit('desktop:restored', { desktops: [desktop('d1', true)] });
    emit('sm:connected', { correlationId: 'x', sessionManagerId: 'sm-d1', cwd: '/', env: {}, shell: '/bin/sh' });

    desktopStore.dockProcess('d1', 'd1-p0');

    expect(front()).toBe('d1-p0');
    expect(frontKindOf(frontProcess())).toBe('session');
  });

  it('backgrounding the front tile brings the PowerShell process forward', () => {
    restoreTwoDesktops();
    spawnTile('tile-1');

    desktopStore.dockProcess('d1', 'tile-1');

    expect(front()).toBe('d1-p0');
  });
});

/**
 * Clearing a process off a desktop by hand is cleanup of what is already gone — never a stop. The
 * only removal there was (killProcess) ends running work, so ended processes and "session lost"
 * cards piled up with nothing safe to click.
 */
/**
 * Close asks before it ends running work (process-close.ts); this is the store's answer to "would
 * closing it end something still running".
 */
describe('processHoldsRunningWork', () => {
  function spawnTile(tileId: string) {
    desktopStore.createPtyProcess('d1', 'claude', [], 'sm-tile', undefined, tileId, tileId);
    const executionId = desktopStore.executionsForDesktop('d1')
      .find((e) => e.outputs.some((o) => o.type === 'pty'))!.id;
    desktopStore.registerInlineSpawn(executionId, `corr-${tileId}`);
    emit('process:spawned', { correlationId: `corr-${tileId}`, processId: `process:${tileId}`, pid: 1, sessionManagerId: 'sm-tile' });
  }

  beforeEach(() => interruptions.reset());

  it('a live terminal tile holds running work; once it exits it does not', () => {
    restoreTwoDesktops();
    spawnTile('tile-1');
    expect(desktopStore.processHoldsRunningWork('d1', 'tile-1')).toBe(true);
    emit('process:exited', { processId: 'process:tile-1', exitCode: 0 });
    expect(desktopStore.processHoldsRunningWork('d1', 'tile-1')).toBe(false);
  });

  it('an idle shell does not; a shell with a live inline terminal does', () => {
    restoreTwoDesktops();
    expect(desktopStore.processHoldsRunningWork('d1', 'd1-p0')).toBe(false);
    startInlinePty('process:htop');
    expect(desktopStore.processHoldsRunningWork('d1', 'd1-p0')).toBe(true);
  });

  it('a process that is not there holds nothing', () => {
    restoreTwoDesktops();
    expect(desktopStore.processHoldsRunningWork('d1', 'nope')).toBe(false);
  });
});

describe('clearing a gone process off the desktop', () => {
  const tileOf = (id: string) => desktopStore.desktops.find((d) => d.id === 'd1')!.processes.find((p) => p.id === id);

  function spawnTile(tileId: string) {
    desktopStore.createPtyProcess('d1', 'claude', [], 'sm-tile', undefined, tileId, tileId);
    const executionId = desktopStore.executionsForDesktop('d1')
      .find((e) => e.outputs.some((o) => o.type === 'pty'))!.id;
    desktopStore.registerInlineSpawn(executionId, `corr-${tileId}`);
    emit('process:spawned', { correlationId: `corr-${tileId}`, processId: `process:${tileId}`, pid: 1, sessionManagerId: 'sm-tile' });
  }

  beforeEach(() => interruptions.reset());

  it('refuses a running process: nothing is removed and nothing is stopped', () => {
    restoreTwoDesktops();
    spawnTile('tile-1');
    mockSend.mockClear();

    expect(desktopStore.canDismissProcess('d1', 'tile-1')).toBe(false);
    expect(desktopStore.canDismissProcess('d1', 'd1-p0')).toBe(false);
    expect(desktopStore.dismissProcess('d1', 'tile-1')).toBe(false);

    expect(tileOf('tile-1')).toBeDefined();
    expect(sent('process:kill')).toEqual([]);
    expect(sent('desktop:removeProcess')).toEqual([]);
  });

  it('removes an exited tile without sending a kill', () => {
    restoreTwoDesktops();
    spawnTile('tile-1');
    emit('process:exited', { processId: 'process:tile-1', exitCode: 0 });
    mockSend.mockClear();

    expect(desktopStore.dismissProcess('d1', 'tile-1')).toBe(true);

    expect(tileOf('tile-1')).toBeUndefined();
    expect(sent('process:kill')).toEqual([]);
    expect(sent('desktop:removeProcess')).toEqual([expect.objectContaining({ processId: 'tile-1' })]);
  });

  it('clearing an exited tile warns of nothing, even when its host does not answer', async () => {
    const { notificationStore } = await import('./notifications.svelte');
    const toast = vi.spyOn(notificationStore, 'showToast').mockImplementation(() => undefined);
    restoreTwoDesktops();
    spawnTile('tile-1');
    emit('process:exited', { processId: 'process:tile-1', exitCode: 0 });
    mockDisconnect.mockClear();
    mockDisconnect.mockImplementationOnce(() => Promise.resolve({ retained: true, terminalKept: 'No route to host' }));

    expect(desktopStore.dismissProcess('d1', 'tile-1')).toBe(true);
    await Promise.resolve();
    await Promise.resolve();

    expect(mockDisconnect).toHaveBeenCalledOnce();
    expect(toast).not.toHaveBeenCalled();
    toast.mockRestore();
  });

  it('removes a tile whose session a daemon restart took, retiring its record through the reporter', () => {
    restoreTwoDesktops();
    spawnTile('tile-1');
    expect(tileOf('tile-1')?.daemonProcessId).toBe('process:tile-1');
    const retire = vi.fn();
    interruptions.report({
      sessionManagerId: 'sm-tile', sessionIds: ['process:tile-1'], reason: 'daemon-restarted',
      ownerProcessId: 'tile-1', retire
    });
    mockSend.mockClear();

    expect(desktopStore.canDismissProcess('d1', 'tile-1')).toBe(true);
    expect(desktopStore.dismissProcess('d1', 'tile-1')).toBe(true);

    expect(retire).toHaveBeenCalledWith('process:tile-1');
    expect(interruptions.forOwner('tile-1')).toBeUndefined();
    expect(tileOf('tile-1')).toBeUndefined();
    expect(sent('process:kill')).toEqual([]);
  });

  it('refuses an ended process that still holds a running inline terminal', () => {
    restoreTwoDesktops();
    startInlinePty('process:htop');
    const d1p0 = desktopStore.desktops.find((d) => d.id === 'd1')!.processes.find((p) => p.id === 'd1-p0')!;
    // However the PowerShell process came to be marked ended, a live terminal in it keeps it.
    d1p0.state = 'exited';

    expect(desktopStore.canDismissProcess('d1', 'd1-p0')).toBe(false);
    expect(desktopStore.dismissProcess('d1', 'd1-p0')).toBe(false);
  });
});

/**
 * "Ctrl+Z isn't working with claude in WSL": the daemon now gives a Linux PTY program a job-control
 * parent, so Ctrl+Z really stops it and the daemon says `process:suspended`. A stopped program holds
 * its terminal and does nothing, so it goes to the dock and the prompt is the user's again;
 * bringing it back to the front is `fg`.
 */
describe('a terminal Ctrl+Z suspended', () => {
  beforeEach(() => {
    // The suspension store subscribed at import; the file's beforeEach cleared every handler.
    processSuspension.stop();
    processSuspension.reset();
    processSuspension.start();
  });

  const front = () => desktopStore.desktops.find((d) => d.id === 'd1')!.foregroundProcessId;

  function restoreWslTab() {
    emit('desktop:restored', {
      desktops: [{
        id: 'd1', name: 'd1', sortOrder: 0, isActive: true, foregroundProcessId: 'd1-p0',
        processes: [{
          id: 'd1-p0', name: 'Ubuntu', type: 'powershell', state: 'running', isForeground: true,
          sourceKind: 'wsl', sourceUri: 'wsl://Ubuntu-24.04'
        }]
      }]
    });
  }

  it('moves a suspended inline claude to the dock and leaves the prompt in front', async () => {
    restoreWslTab();
    await Promise.resolve();
    await Promise.resolve();
    const executionId = startInlinePty('process:claude');

    emit('process:suspended', { processId: 'process:claude', sessionManagerId: 'sm-1' });

    const desktop = desktopStore.desktops[0];
    const tile = desktop.processes.find((p) => p.type === 'pty' && p.daemonProcessId === 'process:claude')!;
    expect(tile).toBeTruthy();
    expect(dockStore.dockedFor('d1')).toEqual([tile.id]);
    expect(front()).toBe('d1-p0');
    expect(desktopStore.executionsForDesktop('d1').some((e) => e.id === executionId)).toBe(false);
    expect(processSuspension.isSuspended('process:claude')).toBe(true);
    // Suspending is not ending: nothing was killed.
    expect(sent('process:kill')).toEqual([]);
  });

  it('docks a suspended tile that was in front and gives the front to the prompt', () => {
    restoreTwoDesktops();
    const before = new Set(desktopStore.executionsForDesktop('d1').map((e) => e.id));
    desktopStore.createPtyProcess('d1', 'claude', [], 'sm-tile', undefined, 'tile-1', 'tile-1');
    const executionId = desktopStore.executionsForDesktop('d1')
      .find((e) => !before.has(e.id) && e.outputs.some((o) => o.type === 'pty'))!.id;
    desktopStore.registerInlineSpawn(executionId, 'corr-tile-1');
    emit('process:spawned', { correlationId: 'corr-tile-1', processId: 'process:tile-1', pid: 1, sessionManagerId: 'sm-tile' });
    expect(front()).toBe('tile-1');

    emit('process:suspended', { processId: 'process:tile-1', sessionManagerId: 'sm-tile' });

    expect(dockStore.dockedFor('d1')).toEqual(['tile-1']);
    expect(front()).toBe('d1-p0');
  });

  it('bringing the suspended tile back to the front resumes it (fg)', async () => {
    restoreWslTab();
    await Promise.resolve();
    await Promise.resolve();
    startInlinePty('process:claude');
    emit('process:suspended', { processId: 'process:claude', sessionManagerId: 'sm-1' });
    const tileId = dockStore.dockedFor('d1')[0];
    mockSend.mockClear();

    desktopStore.foregroundProcess('d1', tileId);

    const [resume] = sent('process:resume');
    expect(resume).toMatchObject({ processId: 'process:claude', sessionManagerId: 'sm-1' });
    expect(resume.correlationId).toBeTruthy();

    emit('process:resume:result', { correlationId: resume.correlationId, processId: 'process:claude', resumed: true, suspended: false });
    emit('process:resumed', { processId: 'process:claude', sessionManagerId: 'sm-1' });
    await Promise.resolve();
    expect(processSuspension.isSuspended('process:claude')).toBe(false);
  });

  it('foregrounding a terminal that is not suspended sends no resume', async () => {
    restoreTwoDesktops();
    desktopStore.createPtyProcess('d1', 'htop', [], 'sm-tile', undefined, 'tile-1', 'tile-1');
    desktopStore.foregroundProcess('d1', 'd1-p0');
    mockSend.mockClear();

    desktopStore.foregroundProcess('d1', 'tile-1');

    expect(sent('process:resume')).toEqual([]);
  });

  it('a suspension for a process no block holds docks nothing', () => {
    restoreTwoDesktops();
    emit('process:suspended', { processId: 'process:elsewhere', sessionManagerId: 'sm-9' });
    expect(dockStore.dockedFor('d1')).toEqual([]);
    expect(front()).toBe('d1-p0');
  });

  it('an exit clears the suspension', () => {
    restoreTwoDesktops();
    emit('process:suspended', { processId: 'process:x', sessionManagerId: 'sm-1' });
    emit('process:exited', { processId: 'process:x', exitCode: 143 });
    expect(processSuspension.isSuspended('process:x')).toBe(false);
  });
});

/**
 * Drain → Replace → Continue: a spawn held for a server update continues on the new server. The backend starts it
 * itself and tells every page (`process:drainContinued`), so a page that reloaded while it was held — and so no longer
 * has the block — gets it back in place, and the block says it continued.
 */
describe('a held spawn that continued after the server update', () => {
  const continuedPayload = (over: Record<string, unknown> = {}) => ({
    correlationId: 'c-gone', processId: 'process:held', sessionManagerId: 'sm-d1', connectionKey: 'u@hub:22',
    desktopId: 'd1', ownerProcessId: 'd1-p0', executionId: 'exec-from-before-the-reload',
    command: 'htop', args: ['-d', '5'], cwd: '/srv', ...over
  });

  const blocksOf = (_processId: string) => desktopStore.executionsForDesktop('d1');

  it('a page without the block renders it in place, attached to the new process, with the note that it started', () => {
    restoreTwoDesktops();
    emit('process:drainContinued', continuedPayload());

    const block = blocksOf('d1-p0').find((e) => e.outputs.some((o) => o.type === 'pty'));
    expect(block).toBeTruthy();
    const pty = block!.outputs.find((o) => o.type === 'pty') as { attachSessionId?: string; sessionManagerId?: string; cwd?: string };
    expect(pty.attachSessionId).toBe('process:held');
    expect(pty.sessionManagerId).toBe('sm-d1');
    expect(pty.cwd).toBe('/srv');
    expect(block!.outputs).toContainEqual({ type: 'info', message: 'Started after the server update' });
    expect(processStore.getProcess('process:held')?.sessionManagerId).toBe('sm-d1');
    // It was never spawned again by this page.
    expect(sent('process:spawn')).toEqual([]);
  });

  it('the page that still has the block only notes it: no second block', () => {
    restoreTwoDesktops();
    const executionId = startInlinePty('process:held');
    const before = blocksOf('d1-p0').length;
    emit('process:drainContinued', continuedPayload({ executionId }));

    expect(blocksOf('d1-p0').length).toBe(before);
    expect(blocksOf('d1-p0').find((e) => e.id === executionId)!.outputs)
      .toContainEqual({ type: 'info', message: 'Started after the server update' });
  });

  it('a page that does not show the owning process leaves it alone', () => {
    restoreTwoDesktops();
    // Its own process id: the process store is shared across this file's tests.
    emit('process:drainContinued', continuedPayload({ ownerProcessId: 'not-here', processId: 'process:elsewhere' }));
    expect(processStore.getProcess('process:elsewhere')).toBeUndefined();
  });

  it('an inline spawn carries where its block lives, so a held one can be brought back after a reload', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    expect(desktopStore.inlineSpawnPlacement(executionId)).toEqual({ desktopId: 'd1', ownerProcessId: 'd1-p0', executionId });
  });
});

/**
 * Replace → Continue with a working claude terminal: the daemon's own shutdown takes it down (never a process.kill,
 * which would end it as the user and delete its record), the replacement daemon answers its resume record
 * (`claude --resume <id>`, synthesised or reported), and Continue resumes it from that record in place, through
 * the one resume path — with the note on the new block.
 */
describe('a replace with a working claude terminal', () => {
  it('ends with that terminal resumed from its record, in its directory, marked continued', async () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('claude', { command: 'claude', args: [] })!;
    processStore.adoptProcess('process:claude-1', 'sm-1', 'claude');
    desktopStore.recordInlinePtySession(executionId, 'process:claude-1');
    mockSend.mockClear();

    // The user chose the replace: its casualties are expected, and continued.
    interruptions.expectReplacement(['u@hub:22']);
    emit('process:interrupted', {
      reason: 'daemon-restarted', sessionManagerId: 'sm-1', connectionKey: 'u@hub:22', processIds: ['process:claude-1'],
      resumable: { 'process:claude-1': { argv: ['claude', '--resume', 'sess-42'], cwd: '/home/u/work' } },
      continuable: { 'process:claude-1': { restart: true, continue: true, why: 'agent-was-working', back: 'conversation' } }
    });
    await new Promise((r) => setTimeout(r, 10));

    // Nothing was killed one by one: the daemon's shutdown ended it.
    expect(sent('process:kill')).toEqual([]);
    // Resumed from its record, in place: one new block running claude --resume, in the recorded directory.
    const blocks = desktopStore.executionsForDesktop('d1');
    const resumed = blocks.filter((e) => e.id !== executionId)
      .find((e) => e.outputs.some((o) => o.type === 'pty' && (o as { command?: string }).command === 'claude'));
    expect(resumed).toBeTruthy();
    const pty = resumed!.outputs.find((o) => o.type === 'pty') as { command?: string; args?: string[]; cwd?: string };
    expect(pty.args).toEqual(['--resume', 'sess-42']);
    expect(pty.cwd).toBe('/home/u/work');
    expect(resumed!.outputs).toContainEqual({ type: 'info', message: 'Conversation continued after the server restarted' });
    // The lost block is gone and nothing is left to answer.
    expect(blocks.some((e) => e.id === executionId)).toBe(false);
    expect(interruptions.reasonFor('process:claude-1')).toBeUndefined();
  });

  it('starts nothing for a command, though its program left a resume record: the pane offers it', async () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('deploy --all', { command: 'deploy', args: ['--all'] })!;
    processStore.adoptProcess('process:deploy-1', 'sm-1', 'deploy');
    desktopStore.recordInlinePtySession(executionId, 'process:deploy-1');
    mockSend.mockClear();

    interruptions.expectReplacement(['u@hub:22']);
    emit('process:interrupted', {
      reason: 'daemon-restarted', sessionManagerId: 'sm-1', connectionKey: 'u@hub:22', processIds: ['process:deploy-1'],
      resumable: { 'process:deploy-1': { argv: ['deploy', '--resume', '7'], cwd: '/srv' } },
      continuable: { 'process:deploy-1': { restart: false, continue: false, why: 'not-run-again', back: 'none' } }
    });
    await new Promise((r) => setTimeout(r, 10));

    expect(sent('process:spawn')).toEqual([]);
    expect(desktopStore.executionsForDesktop('d1').map((e) => e.id)).toEqual([executionId]);
    expect(interruptions.reasonFor('process:deploy-1')).toBe('daemon-restarted');
    expect(interruptions.entryFor('process:deploy-1')?.runsAgain?.('process:deploy-1')).toBe(true);
  });
});

/**
 * After a crash the new daemon serves before it holds every terminal again. One drawn as lost meanwhile ran all the time:
 * once the daemon has it, its terminal is back by itself, and nothing was started, ended or forgotten.
 */
describe('a terminal drawn as lost that the new daemon then takes over', () => {
  it('is attached again under its tab, without its mark', () => {
    restoreTwoDesktops();
    const executionId = startInlinePty('process:htop');
    emit('sm:retired', { sessionManagerId: 'sm-1', reason: 'daemon-restarted' });
    expect(interruptions.reasonFor('process:htop')).toBe('daemon-restarted');
    expect(processStore.getProcess('process:htop')?.state).toBe('exited');
    mockSend.mockClear();

    emit('process:recovered', { processIds: ['process:htop'] });
    emit('process:recovered', { processIds: ['process:htop'] });

    expect(interruptions.entryFor('process:htop')).toBeUndefined();
    const blocks = desktopStore.executionsForDesktop('d1').filter((e) => e.outputs.some((o) => o.type === 'pty'));
    expect(blocks).toHaveLength(1);
    expect(blocks[0].id).not.toBe(executionId);
    expect(blocks[0].endTime).toBeUndefined();
    expect(blocks[0].outputs[0]).toMatchObject({ type: 'pty', attachSessionId: 'process:htop', sessionManagerId: 'sm-1' });
    expect(processStore.getProcess('process:htop')).toMatchObject({ state: 'running', sessionManagerId: 'sm-1' });
    for (const type of ['process:kill', 'process:spawn', 'desktop:forgetAttachment']) expect(sent(type)).toEqual([]);

    // Lost for real later, it is reported again.
    emit('process:interrupted', { reason: 'daemon-restarted', sessionManagerId: 'sm-1', processIds: ['process:htop'] });
    expect(interruptions.reasonFor('process:htop')).toBe('daemon-restarted');
  });
});

/**
 * "This shut down process is just hanging out": an exited claude tile said how to resume it as it
 * quit, and nothing offered to. Its Resume runs exactly that line, in the tile, in its directory,
 * on its session manager; without one the tile offers none rather than guessing a conversation.
 */
describe('resuming an exited tile', () => {
  const RESUME_ID = '19498993-bda9-47f9-9b6b-f9fba940e230';
  const tileOf = (id: string) => desktopStore.desktops.find((d) => d.id === 'd1')!.processes.find((p) => p.id === id);
  const ptyBlocks = () => desktopStore.executionsForDesktop('d1').filter((e) => e.outputs.some((o) => o.type === 'pty'));

  function spawnExitedTile(tileId: string, args: string[] = ['--dangerously-skip-permissions']): string {
    desktopStore.createPtyProcess('d1', 'claude', args, 'sm-tile', { cwd: '/work/theme-child' }, tileId, tileId);
    const executionId = ptyBlocks()[0].id;
    desktopStore.registerInlineSpawn(executionId, `corr-${tileId}`);
    emit('process:spawned', { correlationId: `corr-${tileId}`, processId: `process:${tileId}`, pid: 1, sessionManagerId: 'sm-tile' });
    emit('process:exited', { processId: `process:${tileId}`, exitCode: -1 });
    return executionId;
  }

  beforeEach(() => {
    interruptions.reset();
    resetExitResumeHints();
  });

  it('resumes the conversation its screen named, in the tile, its directory and on its host', () => {
    restoreTwoDesktops();
    const executionId = spawnExitedTile('tile-1');
    expect(tileOf('tile-1')?.state).toBe('exited');
    noteExitScreen(executionId, [
      'Bye!',
      '',
      `Resume this session with: claude --dangerously-skip-permissions --resume ${RESUME_ID}`
    ].join('\n'));

    expect(desktopStore.endedTileResume('d1', 'tile-1')).toEqual({
      argv: ['claude', '--dangerously-skip-permissions', '--resume', RESUME_ID], cwd: '/work/theme-child'
    });
    expect(desktopStore.resumeEndedTile('d1', 'tile-1')).toBe(true);

    expect(tileOf('tile-1')?.state).toBe('running');
    expect(desktopStore.desktops.find((d) => d.id === 'd1')!.foregroundProcessId).toBe('tile-1');
    const blocks = ptyBlocks();
    expect(blocks).toHaveLength(2);
    const pty = blocks[1].outputs.find((o) => o.type === 'pty');
    expect(pty).toEqual(expect.objectContaining({
      command: 'claude', args: ['--dangerously-skip-permissions', '--resume', RESUME_ID],
      cwd: '/work/theme-child', sessionManagerId: 'sm-tile'
    }));
    // Running again: nothing left to resume or dismiss.
    expect(desktopStore.endedTileResume('d1', 'tile-1')).toBeNull();
    expect(desktopStore.canDismissProcess('d1', 'tile-1')).toBe(false);
  });

  it('resumes from its own argv when that names the conversation', () => {
    restoreTwoDesktops();
    spawnExitedTile('tile-1', ['--resume', RESUME_ID]);

    expect(desktopStore.endedTileResume('d1', 'tile-1')?.argv).toEqual(['claude', '--resume', RESUME_ID]);
  });

  it('offers no resume when nothing names the conversation, and the tile can still be dismissed', () => {
    restoreTwoDesktops();
    const executionId = spawnExitedTile('tile-1');
    noteExitScreen(executionId, 'Goodbye\n$ claude --continue');

    expect(desktopStore.endedTileResume('d1', 'tile-1')).toBeNull();
    expect(desktopStore.resumeEndedTile('d1', 'tile-1')).toBe(false);
    expect(tileOf('tile-1')?.state).toBe('exited');
    expect(desktopStore.dismissProcess('d1', 'tile-1')).toBe(true);
    expect(tileOf('tile-1')).toBeUndefined();
  });
});

describe('files on their way', () => {
  const onTheWay = (id: string) => {
    terminalFiles.attach(id, () => 'sm-1', [new File(['ab'], 'a')]);
    const list = terminalFiles.of(id);
    expect(list.items).toHaveLength(1);
    return list;
  };

  it('to a console are given up when it is closed, and only its own', () => {
    restoreTwoDesktops();
    const [closed, other] = [onTheWay('d1-p0'), onTheWay('d2-p0')];
    desktopStore.killProcess('d1', 'd1-p0');
    expect(closed.items).toEqual([]);
    expect(other.items).toHaveLength(1);
  });

  it('to a console are given up when it is folded into the CLI', () => {
    restoreTwoDesktops();
    const list = onTheWay('d1-p0');
    desktopStore.foldShellIntoCli('d1', 'd1-p0', 'd2-p0', 'u@hub:22');
    expect(list.items).toEqual([]);
  });

  it('to a terminal are given up when its daemon was replaced', () => {
    restoreTwoDesktops();
    const list = onTheWay('process:lost');
    desktopStore.reportProcessesLostWithDaemon(['process:lost']);
    expect(list.items).toEqual([]);
  });
});
