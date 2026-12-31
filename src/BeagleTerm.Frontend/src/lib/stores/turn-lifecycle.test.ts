import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

/**
 * The turn index driven through the real desktop store (SPEC 2.5, phase 1c-i): every path that
 * creates, renames, moves or ends a unit of work, asserting what the index holds afterwards and how
 * many times `onEnded` fired. `turn-index.test.ts` covers the index on its own.
 */

const { handlers, mockSend, flushes } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  flushes: [] as Array<() => void>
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

// Every flush is observable: the dock test checks what the DOM could have seen at each one.
vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return {
    ...actual,
    flushSync: (fn?: () => void) => {
      fn?.();
      for (const probe of flushes) probe();
    }
  };
});

vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    connectingMessageFor: () => null,
    getSessionManager: vi.fn(() => ({ id: 'sm-1', connectionKind: 'local', connectionUri: null, daemonInstanceId: 'daemon-A' })),
    getCwd: vi.fn(() => '/work/proj'),
    createSessionManager: vi.fn(() => Promise.resolve({ sessionManagerId: 'sm-1' })),
    reconnect: vi.fn(),
    disconnect: vi.fn(() => Promise.resolve({ retained: false }))
  }
}));

import { desktopStore } from './desktop.svelte';
import { processStore } from './process.svelte';
import { dockStore } from './dock.svelte';
import { turnIndex, type TurnEnded } from './turn-index.svelte';
import { restoreResults } from './restore-results.svelte';
import type { Execution } from '$lib/types';

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function sent(type: string): Record<string, unknown>[] {
  return mockSend.mock.calls.filter(([t]) => t === type).map(([, p]) => p as Record<string, unknown>);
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

/** One desktop, its PowerShell process connected to sm-1 and in front. */
async function restoreOneDesktop() {
  emit('desktop:restored', {
    desktops: [{
      id: 'd1', name: 'd1', sortOrder: 0, isActive: true, foregroundProcessId: 'd1-p0',
      processes: [{ id: 'd1-p0', name: 'PowerShell', type: 'powershell', state: 'running', isForeground: true }]
    }]
  });
  for (let i = 0; i < 10; i++) await Promise.resolve();
  await answerOpen('d1-p0', { sessionId: 'sess-1' });
  const proc = desktopStore.desktops[0].processes[0];
  expect(proc.sessionManagerId).toBe('sm-1');
  expect(proc.sessionId).toBeTruthy();
}

function blocks(): Execution[] {
  return desktopStore.executionsForDesktop('d1');
}

function block(id: string): Execution | undefined {
  for (const d of desktopStore.desktops) {
    for (const p of d.processes) {
      desktopStore.foregroundProcess(d.id, p.id);
      const found = desktopStore.executionsForDesktop(d.id).find((e) => e.id === id);
      if (found) return found;
    }
  }
  return undefined;
}

/** Submits `command` on the front process; returns its pending id. */
function submit(command: string, onRoute?: (resolved: string | null) => string | null): string {
  mockSend.mockClear();
  const ok = desktopStore.executeOn({ desktopId: 'd1', processId: 'd1-p0' }, command, false, undefined, onRoute);
  expect(ok).toBe(true);
  return sent('sm:exec')[0].executionId as string;
}

let ended: TurnEnded[] = [];
let stopListening: () => void = () => {};

beforeEach(() => {
  handlers.clear();
  mockSend.mockClear();
  flushes.length = 0;
  dockStore.cleanup();
  desktopStore.cleanup();
  desktopStore.initialize();
  mockSend.mockClear();
  ended = [];
  stopListening = turnIndex.onEnded((e) => ended.push(e));
});

afterEach(() => { stopListening(); vi.unstubAllGlobals(); });

describe('a command\'s turn', () => {
  it('pending -> server id -> sm:complete: ends once, under the server id', async () => {
    await restoreOneDesktop();
    const pendingId = submit('Get-Date');
    expect(turnIndex.byExecutionId(pendingId)).toMatchObject({ processId: 'd1-p0', desktopId: 'd1', command: 'Get-Date' });
    expect(turnIndex.byExecutionId(pendingId)?.workKey).toBeUndefined();

    emit('sm:exec:started', { sessionId: 'sm-1', executionId: 'x-1', clientExecutionId: pendingId });
    expect(turnIndex.byWorkKey('cmd:d1-p0:x-1')).toMatchObject({ executionId: 'x-1' });
    expect(turnIndex.byExecutionId(pendingId)).toBeUndefined();

    emit('sm:complete', { sessionId: 'sm-1', executionId: 'x-1', exitCode: 0 });
    expect(turnIndex.all()).toEqual([]);
    expect(ended).toHaveLength(1);
    expect(ended[0]).toMatchObject({ turn: { workKey: 'cmd:d1-p0:x-1' }, end: { exit: 0, reason: 'complete' }, producesReturn: true });
    expect(block('x-1')).toMatchObject({ exitCode: 0 });
  });

  it('a completion that arrives before its start is held, and ends the turn once at the replay', async () => {
    await restoreOneDesktop();
    const pendingId = submit('Get-Date');

    emit('sm:complete', { sessionId: 'sm-1', executionId: 'x-early', exitCode: 2 });
    expect(turnIndex.all()).toHaveLength(1);
    expect(ended).toHaveLength(0);

    emit('sm:exec:started', { sessionId: 'sm-1', executionId: 'x-early', clientExecutionId: pendingId });
    expect(turnIndex.all()).toEqual([]);
    expect(ended).toHaveLength(1);
    expect(ended[0]).toMatchObject({ turn: { workKey: 'cmd:d1-p0:x-early' }, end: { exit: 2, reason: 'complete' } });
    expect(block('x-early')).toMatchObject({ exitCode: 2 });
    expect(block('x-early')?.endTime).toBeInstanceOf(Date);
  });

  const OUTCOMES: Record<number, { outcome: string; cause?: string; alerts: boolean }> = {
    0: { outcome: 'passed', alerts: false },
    1: { outcome: 'failed-verdict', cause: 'exit-1', alerts: false },
    127: { outcome: 'infra-failed', cause: 'tool-missing', alerts: true }
  };
  it.each([0, 1, 127])('running -> backgrounded -> sm:complete (exit %i): the block shows how it ended', async (exit) => {
    await restoreOneDesktop();
    const pendingId = submit('Start-Sleep 8');
    emit('sm:exec:started', { sessionId: 'sm-1', executionId: 'x-bg', clientExecutionId: pendingId });

    desktopStore.markBackgrounded('x-bg');
    const backgroundedAt = block('x-bg')?.endTime;
    expect(block('x-bg')).toMatchObject({ backgrounded: true });
    expect(backgroundedAt).toBeInstanceOf(Date);
    // Not an ending: the work still runs.
    expect(turnIndex.byWorkKey('cmd:d1-p0:x-bg')).toMatchObject({ backgrounded: true });
    expect(ended).toHaveLength(0);

    emit('sm:complete', { sessionId: 'sm-1', executionId: 'x-bg', exitCode: exit, outcome: OUTCOMES[exit] });

    expect(turnIndex.all()).toEqual([]);
    expect(ended).toHaveLength(1);
    expect(ended[0].end).toMatchObject({ exit, reason: 'complete', outcome: { outcome: OUTCOMES[exit].outcome } });
    const done = block('x-bg')!;
    expect(done.backgrounded).toBe(false);
    expect(done.exitCode).toBe(exit);
    // The time it left the foreground is kept.
    expect(done.endTime).toBe(backgroundedAt);
    expect(done.outcome?.outcome).toBe(OUTCOMES[exit].outcome);
    // Only the machinery's fault is held as the shell's last failure; failing tests (exit 1) are a verdict.
    expect(turnIndex.lastOutcome('d1-p0')).toEqual(OUTCOMES[exit].alerts ? { exit, reason: 'complete' } : undefined);
  });

  it('cls -> sm:exec:complete: ends at most once, as complete with exit 0', async () => {
    await restoreOneDesktop();
    const pendingId = submit('cls');
    emit('sm:exec:complete', { sessionId: 'sm-1', executionId: pendingId, exitCode: 0 });
    expect(turnIndex.all()).toEqual([]);
    expect(ended.length).toBeLessThanOrEqual(1);
    expect(ended[0]?.end).toEqual({ exit: 0, reason: 'complete' });
  });

  it('a block created already ended (a system row) is never a turn', async () => {
    await restoreOneDesktop();
    desktopStore.addSystemInfo('/help', 'Some help');
    expect(blocks().at(-1)?.endTime).toBeInstanceOf(Date);
    expect(turnIndex.all()).toEqual([]);
    expect(ended).toHaveLength(0);
  });
});

describe('the shell a command out of the way still holds', () => {
  function start(command: string, id: string) {
    const pendingId = submit(command);
    emit('sm:exec:started', { sessionId: 'sm-1', executionId: id, clientExecutionId: pendingId });
  }
  const holding = () => desktopStore.commandHoldingShell('sm-1');

  it('Background: held until the command ends, whatever is typed meanwhile', async () => {
    await restoreOneDesktop();
    start('sleep 25', 'x-bg');
    expect(holding()).toBeNull();
    desktopStore.markBackgrounded('x-bg');
    expect(desktopStore.activeExecutionIds).toEqual([]);
    expect(holding()).toBe('sleep 25');
    // Another machine's shell is not the one it holds.
    expect(desktopStore.commandHoldingShell('sm-other')).toBeNull();

    start('echo hi', 'x-next');
    expect(holding()).toBe('sleep 25');
    emit('sm:complete', { sessionId: 'sm-1', executionId: 'x-bg', exitCode: 0 });
    expect(holding()).toBeNull();
    expect(desktopStore.activeExecutionIds).toEqual(['x-next']);
  });

  it('Background: what the command prints afterwards still reaches its block', async () => {
    await restoreOneDesktop();
    // Output is drawn on a frame, and this suite has no DOM.
    vi.stubGlobal('requestAnimationFrame', (cb: () => void) => setTimeout(cb, 0));
    vi.stubGlobal('cancelAnimationFrame', (id: ReturnType<typeof setTimeout>) => clearTimeout(id));
    const line = (text: string) => ({ sessionId: 'sm-1', executionId: 'x-bg', output: { stream: 'stdout', text } });
    const shown = () => JSON.stringify(block('x-bg')?.outputs ?? []);
    start('./build.sh', 'x-bg');
    emit('sm:output', line('before'));
    await vi.waitFor(() => expect(shown()).toContain('before'), { timeout: 2_000 });

    desktopStore.markBackgrounded('x-bg');
    emit('sm:output', line('while in the background'));
    await vi.waitFor(() => expect(shown()).toContain('while in the background'), { timeout: 2_000 });
    expect(block('x-bg')).toMatchObject({ backgrounded: true });

    // The last line arrives right before the ending.
    emit('sm:output', line('the last line'));
    emit('sm:complete', { sessionId: 'sm-1', executionId: 'x-bg', exitCode: 0 });
    expect(shown()).toContain('the last line');
    expect(block('x-bg')).toMatchObject({ backgrounded: false, exitCode: 0 });
    // The frame the last line asked for, while the stubs are still there.
    await new Promise((done) => setTimeout(done, 0));
  });

  it('Background, then the block is cleared: still held, and free at the end', async () => {
    await restoreOneDesktop();
    start('sleep 25', 'x-bg');
    desktopStore.markBackgrounded('x-bg');
    desktopStore.clear();
    expect(block('x-bg')).toBeUndefined();
    expect(holding()).toBe('sleep 25');
    emit('sm:complete', { sessionId: 'sm-1', executionId: 'x-bg', exitCode: 0 });
    expect(holding()).toBeNull();
  });

  it('Dock on a terminal a console command borrowed: held until the command ends', async () => {
    await restoreOneDesktop();
    // Output is drawn on a frame, and this suite has no DOM.
    vi.stubGlobal('requestAnimationFrame', (cb: () => void) => setTimeout(cb, 0));
    vi.stubGlobal('cancelAnimationFrame', (id: ReturnType<typeof setTimeout>) => clearTimeout(id));
    start('clear && htop', 'x-htop');
    emit('sm:terminal', { sessionId: 'sm-1', executionId: 'x-htop', processId: 'process:htop' });
    desktopStore.recordInlinePtySession('x-htop', 'process:htop');
    await vi.waitFor(() => expect(block('x-htop')?.outputs.some((o) => o.type === 'pty')).toBe(true));

    expect(desktopStore.dockTerminal('x-htop').ok).toBe(true);
    expect(desktopStore.activeExecutionIds).toEqual([]);
    expect(holding()).toBe('clear && htop');
    emit('process:exited', { processId: 'process:htop', exitCode: 0 });
    emit('sm:complete', { sessionId: 'sm-1', executionId: 'x-htop', exitCode: 0 });
    expect(holding()).toBeNull();
  });

  it('Dock on a program in its own terminal: the shell was never held', async () => {
    await restoreOneDesktop();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    processStore.adoptProcess('process:htop', 'sm-1', 'htop');
    desktopStore.recordInlinePtySession(executionId, 'process:htop');
    expect(desktopStore.dockTerminal(executionId).ok).toBe(true);
    expect(holding()).toBeNull();
  });
});

describe('a terminal\'s turn', () => {
  function routeToPty(command: string) {
    let ptyId: string | null = null;
    const pendingId = submit(command, () => {
      ptyId = desktopStore.createPtyExecutionOn({ desktopId: 'd1', processId: 'd1-p0' }, command, { command, args: [] });
      return ptyId;
    });
    return { pendingId, ptyId: () => ptyId };
  }

  it('pending -> routed to a PTY -> bound -> exit: ends once, under its work key, with the pending row\'s start', async () => {
    await restoreOneDesktop();
    const { pendingId, ptyId } = routeToPty('htop');
    const startedAt = turnIndex.byExecutionId(pendingId)!.startedAt;

    emit('sm:exec:routed', { sessionId: 'sm-1', route: 'pty', resolvedCommand: null, clientExecutionId: pendingId });
    expect(ptyId()).toBeTruthy();
    expect(turnIndex.byExecutionId(ptyId()!)).toMatchObject({ pty: true, startedAt, command: 'htop' });

    processStore.adoptProcess('process:htop', 'sm-1', 'htop');
    desktopStore.recordInlinePtySession(ptyId()!, 'process:htop');
    expect(turnIndex.byWorkKey('pty:process:htop')).toMatchObject({ executionId: ptyId(), startedAt });

    emit('process:exited', { processId: 'process:htop', exitCode: 0 });
    expect(turnIndex.all()).toEqual([]);
    expect(ended).toHaveLength(1);
    expect(ended[0]).toMatchObject({ turn: { workKey: 'pty:process:htop', startedAt }, end: { exit: 0, reason: 'pty-exit' } });
  });

  it('pending -> stopped before it started: ends once, as stopped, with no return', async () => {
    await restoreOneDesktop();
    const { pendingId } = routeToPty('htop');
    desktopStore.dismissExecution(pendingId);
    emit('sm:exec:routed', { sessionId: 'sm-1', route: 'pty', resolvedCommand: null, clientExecutionId: pendingId });
    expect(turnIndex.all()).toEqual([]);
    expect(ended).toHaveLength(1);
    expect(ended[0]).toMatchObject({ end: { reason: 'stopped' }, producesReturn: false });
  });

  it('a stop and the exit it causes both report: one ending', async () => {
    await restoreOneDesktop();
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    processStore.adoptProcess('process:htop', 'sm-1', 'htop');
    desktopStore.recordInlinePtySession(executionId, 'process:htop');

    desktopStore.dismissExecution(executionId);
    emit('process:exited', { processId: 'process:htop', exitCode: 130 });

    expect(turnIndex.all()).toEqual([]);
    expect(ended).toHaveLength(1);
    expect(ended[0].end.reason).toBe('stopped');
  });

  it('a tile spawned directly, bound, exits: ends once', async () => {
    await restoreOneDesktop();
    const tileId = desktopStore.createPtyProcess('d1', 'htop', [], 'sm-1');
    desktopStore.foregroundProcess('d1', tileId);
    const tileBlock = desktopStore.executionsForDesktop('d1').find((e) => e.outputs.some((o) => o.type === 'pty'))!;
    processStore.adoptProcess('process:tile', 'sm-1', 'htop');
    desktopStore.recordInlinePtySession(tileBlock.id, 'process:tile');
    expect(turnIndex.byWorkKey('pty:process:tile')).toMatchObject({ processId: tileId, desktopId: 'd1' });

    emit('process:exited', { processId: 'process:tile', exitCode: 0 });
    expect(turnIndex.all()).toEqual([]);
    expect(ended).toHaveLength(1);
  });

  it('a process retired while its terminal runs: the turn goes, and it never ended', async () => {
    await restoreOneDesktop();
    const tileId = desktopStore.createPtyProcess('d1', 'htop', [], 'sm-1');
    desktopStore.foregroundProcess('d1', tileId);
    const tileBlock = desktopStore.executionsForDesktop('d1').find((e) => e.outputs.some((o) => o.type === 'pty'))!;
    processStore.adoptProcess('process:tile', 'sm-1', 'htop');
    desktopStore.recordInlinePtySession(tileBlock.id, 'process:tile');

    desktopStore.killProcess('d1', tileId);
    emit('process:exited', { processId: 'process:tile', exitCode: 0 });

    expect(turnIndex.all()).toEqual([]);
    expect(ended).toHaveLength(0);
  });
});

describe('docking a running inline terminal', () => {
  function inlineHtop(): string {
    const executionId = desktopStore.createPtyExecution('htop', { args: [] })!;
    processStore.adoptProcess('process:htop', 'sm-1', 'htop');
    desktopStore.recordInlinePtySession(executionId, 'process:htop');
    return executionId;
  }

  /** Every block the desktop would mount (front process, plus parked live terminals) that names daemon process `id`. */
  function holders(id: string): string[] {
    return desktopStore.renderableExecutionsForDesktop('d1')
      .map((r) => r.execution)
      .filter((e) => desktopStore.getLiveInlinePtySession(e.id) === id
        || e.outputs.some((o) => o.type === 'pty' && (o as { attachSessionId?: string }).attachSessionId === id))
      .map((e) => e.id);
  }

  it('keeps one turn throughout, moves it to the tile, and ends it once on exit', async () => {
    await restoreOneDesktop();
    const executionId = inlineHtop();
    const before = turnIndex.byWorkKey('pty:process:htop')!;
    expect(before).toMatchObject({ executionId, processId: 'd1-p0' });

    // A mounted block attaches on the flush that shows it, so no flush may ever see two blocks
    // naming the docked process — that would be two `process:attach`es and a stolen stream.
    const seen: number[] = [];
    flushes.push(() => seen.push(holders('process:htop').length));
    const outcome = desktopStore.dockTerminal(executionId);
    flushes.length = 0;

    expect(outcome.ok).toBe(true);
    const tileId = (outcome as { processId: string }).processId;
    expect(seen.length).toBeGreaterThan(0);
    expect(Math.max(...seen)).toBe(1);
    expect(holders('process:htop')).toHaveLength(1);
    // The store itself never attached: the tile's mounted terminal does, once.
    expect(sent('process:attach')).toEqual([]);

    const after = turnIndex.byWorkKey('pty:process:htop')!;
    expect(turnIndex.all()).toHaveLength(1);
    expect(after).toMatchObject({ processId: tileId, startedAt: before.startedAt });
    expect(after.executionId).toBeUndefined();
    // The old block's retire found no turn pointing at it.
    expect(ended).toHaveLength(0);

    emit('process:exited', { processId: 'process:htop', exitCode: 0 });
    expect(turnIndex.all()).toEqual([]);
    expect(ended).toHaveLength(1);
    expect(ended[0]).toMatchObject({ turn: { workKey: 'pty:process:htop', processId: tileId }, end: { reason: 'pty-exit' } });
  });
});

describe('a dock whose tile cannot be made', () => {
  it('leaves the block, its binding and its turn where they were, and adds no process', async () => {
    const { createInlinePtyDock } = await import('./inline-pty-dock');
    const { createDefaultTabState } = await import('./desktop-shared');
    type Ctx = import('./desktop-shared').DesktopContext;

    const shell = { id: 'shell', type: 'powershell', name: 'PS', sessionManagerId: 'sm-1', state: 'running' };
    const desktop = { id: 'd1', processes: [shell] as Array<{ id: string }>, foregroundProcessId: 'shell' };
    const state = createDefaultTabState();
    state.executions = [{
      id: 'blk', command: 'htop', startTime: new Date(), status: 'running',
      outputs: [{ type: 'pty', command: 'htop', args: [], sessionManagerId: 'sm-1' }]
    } as unknown as Execution];
    const live = new Map([['blk', 'process:htop']]);
    const retired: string[] = [];
    const ctx = {
      getExecutionProcess: (id: string) => (id === 'blk' ? 'shell' : undefined),
      ownerOf: (id: string) => (id === 'shell' ? { desktopId: 'd1', detached: false, process: shell } : undefined),
      getLiveInlinePtySession: (id: string) => live.get(id),
      takeLiveInlinePtySession: (id: string) => { const s = live.get(id); live.delete(id); return s; },
      getProcessState: (id: string) => (id === 'shell' ? state : undefined),
      updateProcessState: (_id: string, fn: (s: typeof state) => void) => fn(state),
      getDesktops: () => [desktop],
      addProcess: (_d: string, p: { id: string }) => { desktop.processes.push(p); desktop.foregroundProcessId = p.id; },
      removeProcess: (_d: string, id: string) => { desktop.processes = desktop.processes.filter((p) => p.id !== id); },
      setForeground: (_d: string, id: string) => { desktop.foregroundProcessId = id; },
      retireExecution: (id: string) => { retired.push(id); turnIndex.retireExecution(id); }
    } as unknown as Ctx;
    const docked: string[] = [];
    const dock = createInlinePtyDock({
      ctx,
      createDesktopPtyTerminal: () => null,
      createPtyExecution: () => null,
      foreground: () => {},
      move: () => false,
      dock: (_d, id) => docked.push(id),
      isDocked: (_d, id) => docked.includes(id),
      retireInlineRecord: (id) => retired.push(id)
    });
    turnIndex.bound('blk', 'process:htop', undefined, { processId: 'shell', desktopId: 'd1', command: 'htop', startedAt: 1 });

    const outcome = dock.dockTerminal('blk');

    expect(outcome.ok).toBe(false);
    expect(desktop.processes.map((p) => p.id)).toEqual(['shell']);
    expect(desktop.foregroundProcessId).toBe('shell');
    expect(state.executions.map((e) => e.id)).toEqual(['blk']);
    expect(live.get('blk')).toBe('process:htop');
    expect(retired).toEqual([]);
    expect(docked).toEqual([]);
    expect(turnIndex.byWorkKey('pty:process:htop')).toMatchObject({ executionId: 'blk', processId: 'shell' });
    expect(ended).toEqual([]);
  });
});

describe('restore enters what it learned, and says what it could not', () => {
  const t = (s: number) => new Date(Date.UTC(2026, 10, 22, 12, 0, s)).toISOString();

  it('history: a command still running is a live turn again, one that ended is not; nothing is emitted', async () => {
    await restoreOneDesktop();
    emit('sm:history', {
      sessionManagerId: 'sm-1',
      entries: [
        { id: 'h1', seq: 1, timestamp: t(1), kind: 'command', data: 'Get-Date', executionId: 'x-done' },
        { id: 'h2', seq: 2, timestamp: t(2), kind: 'complete', data: 4, executionId: 'x-done' },
        { id: 'h3', seq: 3, timestamp: t(3), kind: 'command', data: 'Start-Sleep 60', executionId: 'x-run' }
      ]
    });

    expect(turnIndex.all().map((turn) => turn.workKey)).toEqual(['cmd:d1-p0:x-run']);
    expect(ended).toEqual([]);
    const result = restoreResults.get('d1-p0');
    expect(result?.kind).toBe('history-hydrated');
    if (result?.kind !== 'history-hydrated') return;
    expect(result.running).toEqual(['cmd:d1-p0:x-run']);
    expect([...result.ended]).toEqual([['cmd:d1-p0:x-done', { exit: 4 }]]);

    // The restored command's completion ends it like any other.
    emit('sm:complete', { sessionId: 'sm-1', executionId: 'x-run', exitCode: 0 });
    expect(turnIndex.all()).toEqual([]);
    expect(ended).toHaveLength(1);
  });

  it('history that could not be read is unresolved, and enters nothing', async () => {
    await restoreOneDesktop();
    const [request] = sent('sm:get-history');
    expect(request).toBeTruthy();
    emit('sm:error', { sessionManagerId: 'sm-1', correlationId: request.correlationId, error: 'boom' });
    for (let i = 0; i < 10; i++) await Promise.resolve();

    expect(restoreResults.get('d1-p0')).toEqual({ kind: 'unresolved', reason: 'history-failed' });
    expect(turnIndex.all()).toEqual([]);
    expect(ended).toEqual([]);
  });
});
