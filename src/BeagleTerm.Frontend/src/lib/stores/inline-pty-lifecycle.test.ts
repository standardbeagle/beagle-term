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
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    // Scoped connect-progress text (see session-manager.svelte.ts): the desktop facade reads it
    // per session rather than as one global string, so the mock must answer per session too.
    connectingMessageFor: () => null,
    getSessionManager: vi.fn(() => ({ id: 'sm-1', connectionKind: 'local', connectionUri: null, daemonInstanceId: 'daemon-A' })),
    createSessionManager: (...args: unknown[]) => mockCreateSessionManager(...args),
    reconnect: vi.fn()
  }
}));

import { desktopStore } from './desktop.svelte';
import { processStore } from './process.svelte';
import { onConnectionChange } from '$lib/stores/messages';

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
function startInlinePty(sessionId: string): string {
  const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
  expect(executionId).toBeTruthy();
  processStore.adoptProcess(sessionId, 'sm-1', 'htop');
  desktopStore.recordInlinePtySession(executionId, sessionId);
  return executionId;
}

beforeEach(() => {
  handlers.clear();
  mockSend.mockClear();
  mockCreateSessionManager.mockClear();
  desktopStore.cleanup();
  desktopStore.initialize();
  mockSend.mockClear();
});

/**
 * An inline PTY's process is server-owned and outlives its block's component. Exactly one thing
 * ends it: the execution block being REMOVED (the user cleared the transcript). Everything else
 * — a tab switch, a remount, a reload — must leave it running and re-attachable.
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

  it('clearing the transcript kills the PTY and forgets its restore row', () => {
    restoreTwoDesktops();
    const executionId = startInlinePty('process:htop');
    mockSend.mockClear();

    desktopStore.clear();

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'process:htop' })]);
    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'process:htop' }]);
    expect(desktopStore.getLiveInlinePtySession(executionId)).toBeUndefined();
    expect(desktopStore.executionsForDesktop('d1')).toEqual([]);
  });

  it('`cls` (terminal:clear) is the same as Ctrl+L', () => {
    restoreTwoDesktops();
    startInlinePty('process:htop');
    mockSend.mockClear();

    emit('terminal:clear', {});

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'process:htop' })]);
    expect(sent('desktop:forgetAttachment')).toEqual([{ id: 'process:htop' }]);
  });

  it('clearing one desktop leaves another desktop\'s PTY alone', () => {
    restoreTwoDesktops();
    const onD1 = startInlinePty('process:one');
    desktopStore.setActiveDesktop('d2');
    startInlinePty('process:two');
    mockSend.mockClear();

    desktopStore.clear(); // d2 is foreground

    expect(sent('process:kill')).toEqual([expect.objectContaining({ processId: 'process:two' })]);
    expect(desktopStore.getLiveInlinePtySession(onD1)).toBe('process:one');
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

  it('is dropped when the spawn fails, so a remount asks again', () => {
    restoreTwoDesktops();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    desktopStore.registerInlineSpawn(executionId, 'corr-1');

    emit('process:error', { correlationId: 'corr-1', error: 'no such command' });

    expect(desktopStore.getPendingInlineSpawn(executionId)).toBeUndefined();
    expect(desktopStore.getLiveInlinePtySession(executionId)).toBeUndefined();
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
    expect(desktopStore.trackedSubscriptionCount).toBe(baseline + 2);

    emit('sm:processes', { sessionManagerId: 'sm-1', processes: [{ id: 'process:old', kind: 'pty', state: 'running', name: 'htop' }] });
    expect(desktopStore.trackedSubscriptionCount).toBe(baseline + 1);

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
    expect(desktopStore.trackedSubscriptionCount).toBe(baseline + 2);

    emit('sm:processes', { sessionManagerId: 'sm-1', processes: [] });
    emit('sm:history', { sessionManagerId: 'sm-1', entries: [] });
    expect(desktopStore.trackedSubscriptionCount).toBe(baseline);
  });
});
