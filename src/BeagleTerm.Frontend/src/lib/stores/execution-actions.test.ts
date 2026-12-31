import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const handlers = new Map<string, Set<(payload: unknown) => void>>();

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  getConnectionStatus: vi.fn(() => 'connected'),
  onConnectionChange: vi.fn(() => () => {})
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

let nextAnimationFrameId = 1;
const animationFrameQueue = new Map<number, FrameRequestCallback>();

vi.stubGlobal('requestAnimationFrame', vi.fn((cb: FrameRequestCallback) => {
  const id = nextAnimationFrameId++;
  animationFrameQueue.set(id, cb);
  return id;
}));
vi.stubGlobal('cancelAnimationFrame', vi.fn((id: number) => {
  animationFrameQueue.delete(id);
}));

/**
 * Every subscription a test opened, ended after it. A store left subscribed keeps its 250 ms output-flush fallback
 * armed; it fired during the NEXT file in the worker and called a cancelAnimationFrame that file never stubbed
 * ("ReferenceError: cancelAnimationFrame is not defined", reported against inline-pty-lifecycle.test.ts). The
 * unsubscribers are idempotent, so a test that ends its own subscriptions first is unaffected.
 */
const openSubscriptions: Array<() => void> = [];
function subscribed(unsubs: Array<() => void>): Array<() => void> {
  openSubscriptions.push(...unsubs);
  return unsubs;
}
afterEach(() => { openSubscriptions.splice(0).forEach((unsubscribe) => unsubscribe()); });

function pumpAnimationFrame(timestamp = 0): void {
  const callbacks = [...animationFrameQueue.values()];
  animationFrameQueue.clear();
  callbacks.forEach((callback) => callback(timestamp));
}

function emit(type: string, payload: unknown) {
  const set = handlers.get(type);
  if (set) set.forEach((h) => h(payload));
}

import { paneTabs } from './pane-tabs.svelte';
import { CLI_TAB, widgetTabKey } from '$lib/utils/pane-tabs';
import { send } from '$lib/stores/messages';
import { setPerfEnabled, perfReset, perfEvents } from '$lib/perf/perf';
import { launchConfirms } from './launch-confirm.svelte';
import { unsentLines } from './unsent-lines';
import { createExecutionActions, STOP_ESCALATION_MS } from './execution-actions.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { widgetPanelStore } from './widget-panels.svelte';
import type { DesktopContext, TabState } from './desktop-shared';
import { createDefaultTabState, endedExecution, MAX_EXECUTIONS } from './desktop-shared';
import { processStore } from './process.svelte';
import { environmentStore } from './environment.svelte';
import { notificationStore } from './notifications.svelte';
import { consolePrompts } from './console-prompts.svelte';
import { forgetPayload } from './continued-terminals';
import type { Execution } from '$lib/types';
import type { Desktop } from '$lib/types/desktop';

const mockSend = send as ReturnType<typeof vi.fn>;

function createMockContext(): DesktopContext & {
  processStates: Map<string, TabState>;
  executionProcessMap: Map<string, string>;
  liveInlinePtys: Map<string, string>;
} {
  const processStates = new Map<string, TabState>();
  const executionProcessMap = new Map<string, string>();
  const liveInlinePtys = new Map<string, string>();
  const desktops: Desktop[] = [];
  const retireHooks = new Set<(id: string) => void>();

  return {
    processStates,
    executionProcessMap,
    liveInlinePtys,
    getLiveInlinePtySession: (id) => liveInlinePtys.get(id),
    takeLiveInlinePtySession: (id) => {
      const s = liveInlinePtys.get(id);
      liveInlinePtys.delete(id);
      return s;
    },
    getDesktops: () => desktops,
    setDesktops: (d) => { desktops.length = 0; desktops.push(...d); },
    getActiveDesktopId: () => desktops[0]?.id ?? null,
    setActiveDesktopId: () => {},
    getActiveDesktop: () => desktops[0],
    updateDesktop: () => {},
    updateProcess: () => {},
    removeProcess: () => {},
    addProcess: () => {},
    setForeground: () => {},
    getProcessState: (id) => processStates.get(id),
    updateProcessState: (id, updater) => {
      const state = processStates.get(id);
      if (!state) return;
      updater(state);
    },
    initProcessState: (id) => {
      if (!processStates.has(id)) processStates.set(id, createDefaultTabState());
    },
    hasProcessStates: () => processStates.size > 0,
    processStateEntries: () => processStates.entries(),
    getDesktopUnreadCount: () => 0,
    clearDesktopUnread: () => {},
    incrementDesktopUnread: () => {},
    getForegroundProcessId: () => null,
    shellAt: () => undefined,
    shellRow: () => undefined,
    getActiveSessionId: () => null,
    getExecutionProcess: (id) => executionProcessMap.get(id),
    setExecutionProcess: (execId, procId) => executionProcessMap.set(execId, procId),
    deleteExecutionProcess: (id) => executionProcessMap.delete(id),
    retireExecution: (id) => {
      executionProcessMap.delete(id);
      liveInlinePtys.delete(id);
      for (const hook of [...retireHooks]) hook(id);
    },
    onRetireExecution: (hook) => { retireHooks.add(hook); return () => retireHooks.delete(hook); },
    onRetireProcess: () => () => {},
    ownerOf: (processId) => {
      for (const d of desktops) {
        const process = d.processes.find((p) => p.id === processId);
        if (process) return { desktopId: d.id, detached: false, process };
      }
      return undefined;
    },
    appendOutputToExecution: (processId, executionId, items) => {
      const state = processStates.get(processId);
      if (!state) return;
      const exec = state.executions.find(e => e.id === executionId);
      if (!exec) return;
      exec.outputs.push(...items);
    },
    findProcessBySessionId: () => undefined,
    findProcessBySessionManagerId: () => undefined,
    setPendingAgentRestore: () => {},
    takePendingAgentRestores: () => [],
    noteAgentEnded: () => {},
    noteOwnerBack: () => {},
    getDetachedDesktops: () => [],
    setDetachedDesktops: () => {},
    renderReattachedDesktop: () => {}
  };
}

describe('the target captured at the keypress', () => {
  const box = { hostKey: 'dev@box:22', processId: 'm2' };
  function atPrompt(shell?: ReturnType<DesktopContext['shellAt']>) {
    const ctx = createMockContext();
    ctx.setDesktops([{ id: 'd1', processes: [{ id: 'p1', type: 'powershell', cliRole: 'cli', sessionId: 's-1', sessionManagerId: 'sm-home' }] }] as never);
    ctx.processStates.set('p1', createDefaultTabState());
    ctx.getForegroundProcessId = () => 'p1';
    ctx.shellAt = () => shell;
    return createExecutionActions(ctx);
  }
  beforeEach(() => { vi.mocked(send).mockClear(); });

  it('is the tab alone while the prompt is on its own machine', () => {
    expect(atPrompt().captureTarget()).toEqual({ desktopId: 'd1', processId: 'p1' });
  });

  it('names the machine the console jumped to, and a command runs there', () => {
    const actions = atPrompt({ ...box, sessionManagerId: 'sm-box' });
    expect(actions.captureTarget()).toEqual({
      desktopId: 'd1', processId: 'p1', shell: { hostKey: 'dev@box:22', processId: 'm2', sessionManagerId: 'sm-box' }
    });
    actions.execute('Get-Location');
    expect(send).toHaveBeenCalledWith('sm:exec', expect.objectContaining({ sessionManagerId: 'sm-box' }));
  });

  it('while that machine is not connected, a command is dropped and never runs in the tab\'s own shell', () => {
    const actions = atPrompt(box);
    expect(actions.executeOn(actions.captureTarget()!, 'Get-Location')).toBe(false);
    expect(send).not.toHaveBeenCalledWith('sm:exec', expect.anything());
  });
});

describe('sm:* execution pipeline handlers', () => {
  let ctx: ReturnType<typeof createMockContext>;
  let actions: ReturnType<typeof createExecutionActions>;
  let unsubs: (() => void)[];
  const processId = 'proc-1';

  beforeEach(() => {
    handlers.clear();
    animationFrameQueue.clear();
    vi.mocked(requestAnimationFrame).mockClear();
    vi.mocked(cancelAnimationFrame).mockClear();

    ctx = createMockContext();
    ctx.processStates.set(processId, createDefaultTabState());

    actions = createExecutionActions(ctx);
    unsubs = subscribed(actions.subscribeTerminalEvents());
  });

  function wireExecution(executionId: string): void {
    ctx.executionProcessMap.set(executionId, processId);
    const state = ctx.processStates.get(processId)!;
    const exec: Execution = {
      id: executionId,
      command: 'Get-Process',
      sessionId: 'sess-1',
      startTime: new Date(),
      outputs: []
    };
    state.executions.push(exec);
    state.activeExecutionIds.push(executionId);
  }

  function getExecution(executionId: string): Execution | undefined {
    return ctx.processStates.get(processId)?.executions.find(e => e.id === executionId);
  }

  it('sm:output appends text output to the matching execution', () => {
    const executionId = 'exec-1';
    wireExecution(executionId);

    emit('sm:output', {
      sessionId: 'sm-1',
      executionId,
      output: { content: 'hello world', stream: 'stdout', timestamp: new Date().toISOString() }
    });
    pumpAnimationFrame();

    const exec = getExecution(executionId);
    expect(exec).toBeDefined();
    expect(exec!.outputs).toHaveLength(1);
    expect(exec!.outputs[0].type).toBe('text');
    if (exec!.outputs[0].type === 'text') {
      expect(exec!.outputs[0].block.content).toBe('hello world');
    }
  });

  it('sm:object appends object output to the matching execution', () => {
    const executionId = 'exec-2';
    wireExecution(executionId);

    const objData = { __BeagleWidget: 'CodeGrid', columns: ['Name'], rows: [['foo']] };
    emit('sm:object', {
      sessionId: 'sm-1',
      executionId,
      data: objData
    });
    pumpAnimationFrame();

    const exec = getExecution(executionId);
    expect(exec).toBeDefined();
    expect(exec!.outputs).toHaveLength(1);
    expect(exec!.outputs[0].type).toBe('object');
    if (exec!.outputs[0].type === 'object') {
      expect(exec!.outputs[0].data).toEqual(objData);
    }
  });

  /** A batch of rows (the daemon's ObjectRowBatch) lands as its rows, in order, at its place among the text. */
  it('sm:objects appends every row of the batch, in order, between the text around it', () => {
    const executionId = 'exec-batch';
    wireExecution(executionId);

    emit('sm:objects', { sessionId: 'sm-1', executionId, data: [{ n: 1 }, { n: 2 }, { n: 3 }] });
    emit('sm:output', {
      sessionId: 'sm-1', executionId,
      output: { content: 'between', stream: 'stdout', timestamp: new Date().toISOString() }
    });
    emit('sm:objects', { sessionId: 'sm-1', executionId, data: [{ n: 4 }] });
    pumpAnimationFrame();

    const exec = getExecution(executionId)!;
    expect(exec.outputs.map((o) => (o.type === 'object' ? (o.data as unknown as { n: number }).n : o.type)))
      .toEqual([1, 2, 3, 'text', 4]);
  });

  /** The batch's shared lists (ObjectRowFrames) are back on every row before the block sees it. */
  it("sm:objects puts each row's shared columns and actions back", () => {
    const executionId = 'exec-shared';
    wireExecution(executionId);
    const cols = [{ name: 'Name', label: 'Name' }];
    const file = [{ icon: 'v', label: 'View', title: 'View', actionType: 'view', value: '{FullPath}' }];
    const dir = [{ icon: 'c', label: 'CD', title: 'CD', actionType: 'execute', value: 'Set-Location' }];
    emit('sm:objects', {
      sessionId: 'sm-1', executionId,
      columnSets: [cols], actionSets: [file, dir], columnsRef: [0, 0, -1], actionsRef: [0, 1, -1],
      data: [{ n: 1 }, { n: 2 }, { n: 3, columns: [{ name: 'Own', label: 'Own' }], actions: [] }]
    });
    pumpAnimationFrame();

    const rows = getExecution(executionId)!.outputs.map((o) => (o.type === 'object' ? o.data : null));
    expect(rows.map((r) => r?.columns)).toEqual([cols, cols, [{ name: 'Own', label: 'Own' }]]);
    expect(rows.map((r) => r?.actions)).toEqual([file, dir, []]);
  });

  it('sm:terminal shows the command\'s terminal inline, attached to the daemon process', () => {
    const executionId = 'exec-term';
    wireExecution(executionId);
    const adopt = vi.spyOn(processStore, 'adoptProcess');

    emit('sm:output', {
      sessionId: 'sm-1', executionId,
      output: { content: 'before', stream: 'stdout', timestamp: new Date().toISOString() }
    });
    emit('sm:terminal', { sessionId: 'sm-1', executionId, processId: 'term-proc-1' });
    pumpAnimationFrame();

    const exec = getExecution(executionId)!;
    // In order with the command's own output, and attached: the daemon already runs its programs on it.
    expect(exec.outputs.map((o) => o.type)).toEqual(['text', 'pty']);
    expect(exec.outputs[1]).toMatchObject({ type: 'pty', attachSessionId: 'term-proc-1', sessionManagerId: 'sm-1' });
    // Input, resize and kill route to the command's session manager, not the default one.
    expect(adopt).toHaveBeenCalledWith('term-proc-1', 'sm-1', 'Get-Process');
    adopt.mockRestore();
  });

  it('sm:terminal records where the command ran, so the terminal has a project to be named by', () => {
    const executionId = 'exec-term-cwd';
    wireExecution(executionId);
    const repo = { state: 'repo' as const, root: '/home/u/work/track', originUrl: 'github.com/acme/track' };
    environmentStore.setCwd('sm-1', '/home/u/work/track', { repo });
    emit('sm:terminal', { sessionId: 'sm-1', executionId, processId: 'term-proc-3' });
    pumpAnimationFrame();
    expect(getExecution(executionId)!.outputs.find((o) => o.type === 'pty'))
      .toMatchObject({ cwd: '/home/u/work/track', repo: { root: '/home/u/work/track' } });
  });

  it('sm:prompt-opened draws the question in place, after the output before it, and closed says how it ended', () => {
    const executionId = 'exec-prompt';
    wireExecution(executionId);
    emit('sm:output', {
      sessionId: 'sm-1', executionId,
      output: { content: 'about to ask', stream: 'stdout', timestamp: new Date().toISOString() }
    });
    const prompt = {
      promptId: 'prompt-1', sessionId: 'sm-1', executionId, kind: 'fields',
      fields: [{ name: 'token', label: 'token', secure: true }]
    };
    emit('sm:prompt-opened', { sessionId: 'sm-1', executionId, prompt });
    // The same prompt again (a reload's list, a resend) is drawn once.
    emit('sm:prompt-opened', { sessionId: 'sm-1', executionId, prompt });

    // Not waiting for a frame: the question is on screen at once, behind what came before it.
    expect(getExecution(executionId)!.outputs.map((o) => o.type)).toEqual(['text', 'prompt']);
    expect(consolePrompts.get('prompt-1')?.state).toBe('open');

    emit('sm:prompt-closed', { sessionId: 'sm-1', executionId, promptId: 'prompt-1', outcome: 'answered', display: 'token: [hidden input]' });
    expect(consolePrompts.get('prompt-1')).toMatchObject({ state: 'closed', display: 'token: [hidden input]' });
  });

  it('sm:terminal for a block not mapped yet is held, not applied', () => {
    const executionId = 'exec-term-unknown';
    // Never mapped and never started: held, not applied, and nothing spawned or adopted.
    const adopt = vi.spyOn(processStore, 'adoptProcess');
    emit('sm:terminal', { sessionId: 'sm-1', executionId, processId: 'term-proc-2' });
    pumpAnimationFrame();
    expect(adopt).not.toHaveBeenCalled();
    adopt.mockRestore();
  });

  it('sm:complete marks execution as done with exit code', () => {
    const executionId = 'exec-3';
    wireExecution(executionId);

    emit('sm:complete', {
      sessionId: 'sm-1',
      executionId,
      exitCode: 0,
      cwd: '/home/user'
    });

    const exec = getExecution(executionId);
    expect(exec).toBeDefined();
    expect(exec!.endTime).toBeDefined();
    expect(exec!.exitCode).toBe(0);

    const state = ctx.processStates.get(processId)!;
    expect(state.activeExecutionIds).not.toContain(executionId);
  });

  it('sm:complete moves the folder of its own machine only', () => {
    ctx.setDesktops([{ id: 'desktop-1', name: 'D1', processes: [{ id: processId, sessionId: 'sess-1', sessionManagerId: 'sm-1' }] } as never]);
    const setCwd = vi.spyOn(environmentStore, 'setCwd');
    wireExecution('exec-there');
    emit('sm:complete', { sessionId: 'sm-server', executionId: 'exec-there', exitCode: 0, cwd: '/srv/shop' });
    expect(setCwd).not.toHaveBeenCalled();
    wireExecution('exec-here');
    emit('sm:complete', { sessionId: 'sm-1', executionId: 'exec-here', exitCode: 0, cwd: '/home/dev' });
    expect(setCwd).toHaveBeenCalledWith('sess-1', '/home/dev', expect.anything());
    setCwd.mockRestore();
  });

  it('sm:complete removes execution from process tracking', () => {
    const executionId = 'exec-4';
    wireExecution(executionId);

    emit('sm:complete', {
      sessionId: 'sm-1',
      executionId,
      exitCode: 0
    });

    expect(ctx.executionProcessMap.has(executionId)).toBe(false);
  });

  it('sm:complete does not re-read the history file', () => {
    // It used to send getHistory after EVERY completion, and the daemon answered by reading the
    // whole PSReadLine history file (megabytes on a long-lived machine) to ship 500 entries back.
    // The submitted command is appended to the in-memory history at submit instead (see the
    // execute() tests); the file is read when a session binds.
    const executionId = 'exec-history-refresh';
    wireExecution(executionId);
    ctx.setDesktops([
      {
        id: 'desktop-1',
        name: 'D1',
        processes: [{ id: processId, sessionId: 'sess-1' }]
      } as never
    ]);
    mockSend.mockClear();

    emit('sm:complete', { sessionId: 'sm-1', executionId, exitCode: 0 });

    expect(mockSend).not.toHaveBeenCalledWith('getHistory', expect.anything());
  });

  it('sm:exec:error on a command that never started closes its block and leaves the queue', () => {
    const executionId = 'pending-9';
    wireExecution(executionId);
    const state = ctx.processStates.get(processId)!;
    state.pendingCommandQueue.push(executionId, 'pending-10');

    emit('sm:exec:error', { sessionId: 'sm-1', executionId, error: 'Session bridge not available' });

    const exec = getExecution(executionId)!;
    expect(exec.outputs.map((o) => o.type)).toEqual(['error']);
    expect(exec.endTime).toBeDefined();
    expect(exec.exitCode).toBe(1);
    expect(ctx.processStates.get(processId)!.pendingCommandQueue).toEqual(['pending-10']);
  });

  it('sm:exec:error on a RUNNING command stays open for its sm:complete', () => {
    const executionId = 'exec-running';
    wireExecution(executionId);

    emit('sm:exec:error', { sessionId: 'sm-1', executionId, error: 'stderr line' });
    pumpAnimationFrame();

    expect(getExecution(executionId)!.endTime).toBeUndefined();
  });

  it('sm:exec:error appends error output to the matching execution', () => {
    const executionId = 'exec-5';
    wireExecution(executionId);

    emit('sm:exec:error', {
      sessionId: 'sm-1',
      executionId,
      error: 'Command not found'
    });
    pumpAnimationFrame();

    const exec = getExecution(executionId);
    expect(exec).toBeDefined();
    expect(exec!.outputs).toHaveLength(1);
    expect(exec!.outputs[0].type).toBe('error');
    if (exec!.outputs[0].type === 'error') {
      expect(exec!.outputs[0].message).toBe('Command not found');
    }
  });

  it('sm:output with unknown executionId is silently ignored', () => {
    emit('sm:output', {
      sessionId: 'sm-1',
      executionId: 'nonexistent',
      output: { content: 'ignored', stream: 'stdout', timestamp: new Date().toISOString() }
    });

    const state = ctx.processStates.get(processId)!;
    expect(state.executions).toHaveLength(0);
  });

  it('sm:complete with unknown executionId is silently ignored', () => {
    emit('sm:complete', {
      sessionId: 'sm-1',
      executionId: 'nonexistent',
      exitCode: 0
    });

    // No crash, no state mutation
    expect(ctx.processStates.get(processId)!.executions).toHaveLength(0);
  });

  it('multiple sm:output messages accumulate on the same execution', () => {
    const executionId = 'exec-multi';
    wireExecution(executionId);

    emit('sm:output', {
      sessionId: 'sm-1',
      executionId,
      output: { content: 'line 1', stream: 'stdout', timestamp: new Date().toISOString() }
    });
    emit('sm:output', {
      sessionId: 'sm-1',
      executionId,
      output: { content: 'line 2', stream: 'stderr', timestamp: new Date().toISOString() }
    });
    pumpAnimationFrame();

    const exec = getExecution(executionId);
    expect(exec).toBeDefined();
    expect(exec!.outputs).toHaveLength(2);
    expect(exec!.outputs[0].type).toBe('text');
    expect(exec!.outputs[1].type).toBe('text');
  });

  it('coalesces a burst of output into one append on the next animation frame', () => {
    const executionId = 'exec-coalesced';
    wireExecution(executionId);
    const append = vi.spyOn(ctx, 'appendOutputToExecution');

    emit('sm:output', {
      sessionId: 'sm-1', executionId,
      output: { content: 'one', stream: 'stdout', timestamp: new Date().toISOString() }
    });
    emit('sm:object', { sessionId: 'sm-1', executionId, data: { value: 2 } });

    expect(append).not.toHaveBeenCalled();
    expect(requestAnimationFrame).toHaveBeenCalledTimes(1);

    pumpAnimationFrame();

    expect(append).toHaveBeenCalledTimes(1);
    expect(append).toHaveBeenCalledWith(processId, executionId, [
      expect.objectContaining({ type: 'text' }),
      expect.objectContaining({ type: 'object', data: { value: 2 } })
    ]);
  });

  /**
   * A rAF scheduled while visible never fires if the window hides before the frame — a
   * hidden window runs no animation frames. With only the rAF armed, a long streaming
   * command in a backgrounded window accumulated its output until 500 items or completion.
   * The 250ms fallback is armed alongside every rAF; whichever fires first flushes.
   */
  it('flushes on the 250ms fallback when the window hides after the frame was scheduled', () => {
    vi.useFakeTimers();
    const executionId = 'exec-hidden-window';
    wireExecution(executionId);

    emit('sm:output', {
      sessionId: 'sm-1', executionId,
      output: { content: 'streamed while hidden', stream: 'stdout', timestamp: new Date().toISOString() }
    });

    // The window hides: the frame never fires (nobody pumps it) — the timer must flush.
    vi.advanceTimersByTime(250);
    expect(getExecution(executionId)!.outputs).toHaveLength(1);
    vi.useRealTimers();
  });

  it('the frame that wins the race cancels the timer, so nothing flushes twice', () => {
    vi.useFakeTimers();
    const executionId = 'exec-race';
    wireExecution(executionId);
    const append = vi.spyOn(ctx, 'appendOutputToExecution');

    emit('sm:output', {
      sessionId: 'sm-1', executionId,
      output: { content: 'one', stream: 'stdout', timestamp: new Date().toISOString() }
    });
    pumpAnimationFrame();
    vi.advanceTimersByTime(1000);

    expect(append).toHaveBeenCalledTimes(1);
    vi.useRealTimers();
  });

  it('flushes buffered output before completing an execution', () => {    const executionId = 'exec-flush-complete';
    wireExecution(executionId);

    emit('sm:output', {
      sessionId: 'sm-1', executionId,
      output: { content: 'last line', stream: 'stdout', timestamp: new Date().toISOString() }
    });
    emit('sm:complete', { sessionId: 'sm-1', executionId, exitCode: 0 });

    const exec = getExecution(executionId)!;
    expect(exec.outputs).toHaveLength(1);
    expect(exec.endTime).toBeDefined();
    expect(exec.exitCode).toBe(0);

    pumpAnimationFrame();
    expect(exec.outputs).toHaveLength(1);
  });

  it('cancels the pending frame and drops buffered output on teardown', () => {
    const executionId = 'exec-teardown';
    wireExecution(executionId);

    emit('sm:output', {
      sessionId: 'sm-1', executionId,
      output: { content: 'discard me', stream: 'stdout', timestamp: new Date().toISOString() }
    });
    unsubs.forEach((unsubscribe) => unsubscribe());

    expect(cancelAnimationFrame).toHaveBeenCalledTimes(1);
    expect(animationFrameQueue.size).toBe(0);
    pumpAnimationFrame();
    expect(getExecution(executionId)!.outputs).toHaveLength(0);
  });

  it('sm:complete with nonzero exit code sets the correct exitCode', () => {
    const executionId = 'exec-fail';
    wireExecution(executionId);

    emit('sm:complete', {
      sessionId: 'sm-1',
      executionId,
      exitCode: 1,
      cwd: '/home/user'
    });

    const exec = getExecution(executionId);
    expect(exec).toBeDefined();
    expect(exec!.exitCode).toBe(1);
    expect(exec!.endTime).toBeDefined();
  });
});

describe('execute() routes to sm:exec or execute based on sessionManagerId', () => {
  const processId = 'proc-1';
  const desktopId = 'desktop-1';

  function setup(opts: { sessionId: string; sessionManagerId?: string }) {
    handlers.clear();
    mockSend.mockClear();

    const desktop: Desktop = {
      id: desktopId,
      name: 'Test',
      processes: [{
        id: processId,
        sessionId: opts.sessionId,
        sessionManagerId: opts.sessionManagerId,
        type: 'powershell',
        name: 'PS',
        command: 'pwsh',
        state: 'running',
        source: { kind: 'local' },
        startedAt: new Date().toISOString()
      }],
      foregroundProcessId: processId,
      outputStream: [],
      createdAt: new Date().toISOString()
    };

    const ctx = createMockContext();
    ctx.setDesktops([desktop]);
    ctx.processStates.set(processId, createDefaultTabState());

    // Override getForegroundProcessId to return our process
    ctx.getForegroundProcessId = () => processId;
    ctx.getActiveDesktop = () => desktop;

    const actions = createExecutionActions(ctx);
    subscribed(actions.subscribeTerminalEvents());
    return { ctx, actions };
  }

  it('sends sm:exec when process has sessionManagerId', () => {
    const { ctx } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-1' });
    const actions = createExecutionActions(ctx);
    actions.execute('Get-Process');

    expect(mockSend).toHaveBeenCalledWith('sm:exec', expect.objectContaining({
      sessionManagerId: 'sm-1',
      command: 'Get-Process'
    }));
    expect(mockSend).not.toHaveBeenCalledWith('execute', expect.anything());
  });

  it('appends the submitted command to the in-memory history, so ArrowUp recalls it at once', () => {
    const { ctx } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-1' });
    const state = ctx.processStates.get(processId)!;
    state.history = [{ index: 1, command: 'Get-Location', timestamp: '' }];
    const actions = createExecutionActions(ctx);

    actions.execute('  Get-Process  ');

    expect(state.history.map((h) => h.command)).toEqual(['Get-Location', 'Get-Process']);
    // The "blank" slot past the last entry: one ArrowUp recalls Get-Process.
    expect(state.historyIndex).toBe(2);
    expect(mockSend).not.toHaveBeenCalledWith('getHistory', expect.anything());
  });

  it('includes executionId in sm:exec payload', () => {
    const { ctx } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-1' });
    const actions = createExecutionActions(ctx);
    actions.execute('Get-Process');

    const call = mockSend.mock.calls.find((c: unknown[]) => c[0] === 'sm:exec');
    expect(call).toBeDefined();
    expect(call![1].executionId).toMatch(/^pending-/);
  });

  it('includes bashMode in sm:exec payload', () => {
    const { ctx } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-1' });
    const actions = createExecutionActions(ctx);
    actions.execute('ls -la', false);

    expect(mockSend).toHaveBeenCalledWith('sm:exec', expect.objectContaining({
      command: 'ls -la',
      bashMode: false
    }));
  });

  it('drops a command for a process with no sessionManagerId — reported, never a stuck pending block', () => {
    const { ctx } = setup({ sessionId: 'sess-1' });
    const actions = createExecutionActions(ctx);
    const toast = vi.spyOn(notificationStore, 'showToast');

    expect(() => actions.execute('Get-Process')).not.toThrow();

    // It used to throw AFTER queueing the pending block, which then sat at "Running..." for good.
    const state = ctx.processStates.get(processId)!;
    expect(state.executions).toEqual([]);
    expect(state.pendingCommandQueue).toEqual([]);
    expect(mockSend).not.toHaveBeenCalledWith('sm:exec', expect.anything());
    expect(toast).toHaveBeenCalledWith('Command not run', expect.stringContaining('not connected'), 'warning');
    toast.mockRestore();
  });

  it('executionId in sm:exec matches the pending execution in process state', () => {
    const { ctx } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-1' });
    const actions = createExecutionActions(ctx);
    actions.execute('Get-Process');

    const call = mockSend.mock.calls.find((c: unknown[]) => c[0] === 'sm:exec');
    const sentExecutionId = call![1].executionId;

    const state = ctx.processStates.get(processId)!;
    expect(state.executions).toHaveLength(1);
    expect(state.executions[0].id).toBe(sentExecutionId);
    expect(state.pendingCommandQueue).toContain(sentExecutionId);
  });

  // A daemon that restarted under a live page answers the page's first command "Session manager
  // not found" (the GUI tags it `session-manager-gone`). The command never ran, so the process is
  // rebound under its key and the same execution is resent once under the new manager id.
  it('rebinds and resends once when the daemon no longer knows the session manager', async () => {
    const { ctx, actions } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-old' });
    const rebind = vi.fn(async () => 'sm-new');
    ctx.rebindProcess = rebind;
    actions.execute('Get-Location', false);
    const executionId = mockSend.mock.calls.find((c: unknown[]) => c[0] === 'sm:exec')![1].executionId;
    mockSend.mockClear();

    emit('sm:exec:error', { sessionId: 'sm-old', executionId, error: 'Session manager not found', code: 'session-manager-gone' });
    await Promise.resolve(); await Promise.resolve();

    expect(rebind).toHaveBeenCalledWith(processId);
    expect(mockSend).toHaveBeenCalledWith('sm:exec', {
      sessionManagerId: 'sm-new', command: 'Get-Location', bashMode: false, executionId
    });
    const exec = ctx.processStates.get(processId)!.executions.find((e) => e.id === executionId)!;
    expect(exec.sessionManagerId).toBe('sm-new');
    pumpAnimationFrame();
    expect(exec.outputs).toHaveLength(0);

    // A second refusal is reported, not retried forever.
    mockSend.mockClear();
    emit('sm:exec:error', { sessionId: 'sm-new', executionId, error: 'Session manager not found', code: 'session-manager-gone' });
    await Promise.resolve();
    expect(rebind).toHaveBeenCalledTimes(1);
    expect(mockSend).not.toHaveBeenCalledWith('sm:exec', expect.anything());
    pumpAnimationFrame();
    expect(ctx.processStates.get(processId)!.executions.find((e) => e.id === executionId)!.outputs)
      .toEqual([expect.objectContaining({ type: 'error', message: 'Session manager not found' })]);
  });

  it('reports the refusal when the rebind fails', async () => {
    const { ctx, actions } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-old' });
    ctx.rebindProcess = vi.fn(async () => null);
    actions.execute('Get-Location');
    const executionId = mockSend.mock.calls.find((c: unknown[]) => c[0] === 'sm:exec')![1].executionId;

    emit('sm:exec:error', { sessionId: 'sm-old', executionId, error: 'Session manager not found', code: 'session-manager-gone' });
    await Promise.resolve(); await Promise.resolve();
    pumpAnimationFrame();

    expect(ctx.processStates.get(processId)!.executions.find((e) => e.id === executionId)!.outputs)
      .toEqual([expect.objectContaining({ type: 'error', message: 'Session manager not found' })]);
  });

  /**
   * The refused command has not run, and the rebind can take as long as a connect does. What the user does with the
   * command in that time decides whether it is sent again. The rebind is held open here to put each act in between.
   */
  describe('while the rebind of a refused command is out', () => {
    function refused() {
      const { ctx, actions } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-old' });
      let settle!: (id: string | null) => void;
      ctx.rebindProcess = vi.fn(() => new Promise<string | null>((resolve) => { settle = resolve; }));
      actions.execute('Remove-Item ./build -Recurse', false);
      const executionId = mockSend.mock.calls.find((c: unknown[]) => c[0] === 'sm:exec')![1].executionId as string;
      mockSend.mockClear();
      emit('sm:exec:error', { sessionId: 'sm-old', executionId, error: 'Session manager not found', code: 'session-manager-gone' });
      const rebound = async (id: string | null) => { settle(id); await Promise.resolve(); await Promise.resolve(); };
      const block = () => ctx.processStates.get(processId)!.executions.find((e) => e.id === executionId);
      return { ctx, actions, executionId, rebound, block };
    }

    it.each([['comes back', 'sm-new'], ['fails', null]])('a command the user stopped is not sent, and ends as cancelled, when the session %s', async (_, id) => {
      const { ctx, actions, executionId, rebound, block } = refused();
      actions.stopExecution(executionId);

      await rebound(id);

      expect(mockSend).not.toHaveBeenCalledWith('sm:exec', expect.anything());
      expect(block()).toMatchObject({ cancelled: true, endTime: expect.any(Date) });
      expect(ctx.processStates.get(processId)!.pendingCommandQueue).toEqual([]);
      expect(actions.pendingExecRequestCountForTest()).toBe(0);
    });

    it('a command whose block was removed is not sent', async () => {
      const { actions, rebound, block } = refused();
      actions.removeExecutions(processId, () => false);

      await rebound('sm-new');

      expect(mockSend).not.toHaveBeenCalledWith('sm:exec', expect.anything());
      expect(block()).toBeUndefined();
    });

    it('a command the user left alone is sent', async () => {
      const { executionId, rebound } = refused();
      await rebound('sm-new');
      expect(mockSend).toHaveBeenCalledWith('sm:exec', expect.objectContaining({ sessionManagerId: 'sm-new', executionId }));
    });
  });

  /**
   * pendingExecRequests existed to answer "what did this in-flight sm:exec ask for". Its entries
   * were removed only by an exec:started echoing clientExecutionId or by an error — a dropped
   * reply, or an older backend that never echoes the id, leaked the entry for the page's life.
   */
  it('settles the retry request when exec:started arrives without clientExecutionId', () => {
    const { ctx, actions } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-1' });
    actions.execute('Get-Process');
    expect(actions.pendingExecRequestCountForTest()).toBe(1);

    ctx.findProcessBySessionManagerId = () => ({ desktopId, processId });
    emit('sm:exec:started', { sessionId: 'sm-1', executionId: 'exec-server-1' });

    expect(actions.pendingExecRequestCountForTest()).toBe(0);
  });

  it('settles the retry request on completion when exec:started never arrived', () => {
    const { actions } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-1' });
    actions.execute('Get-Process');
    const pendingId = mockSend.mock.calls.find((c: unknown[]) => c[0] === 'sm:exec')![1].executionId;

    emit('sm:complete', { sessionId: 'sm-1', executionId: pendingId, exitCode: 0 });

    expect(actions.pendingExecRequestCountForTest()).toBe(0);
  });

  it('settles the retry request when the execution is removed before it starts', () => {
    const { actions } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-1' });
    actions.execute('Get-Process');
    expect(actions.pendingExecRequestCountForTest()).toBe(1);

    // Removing the block (closing it) — a clear no longer removes anything, it folds.
    actions.removeExecutions(processId, () => false);

    expect(actions.pendingExecRequestCountForTest()).toBe(0);
  });

  it('a clear keeps the retry request of a command that has not started: it still runs', () => {
    const { actions } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-1' });
    actions.execute('Get-Process');

    emit('terminal:clear', { sessionId: 'sess-1' });

    expect(actions.pendingExecRequestCountForTest()).toBe(1);
  });
});

describe('cancel() routes to sm:cancel or cancel based on sessionManagerId', () => {
  const processId = 'proc-1';
  const desktopId = 'desktop-1';

  function setup(opts: { sessionId: string; sessionManagerId?: string }) {
    handlers.clear();
    mockSend.mockClear();

    const desktop: Desktop = {
      id: desktopId,
      name: 'Test',
      processes: [{
        id: processId,
        sessionId: opts.sessionId,
        sessionManagerId: opts.sessionManagerId,
        type: 'powershell',
        name: 'PS',
        command: 'pwsh',
        state: 'running',
        source: { kind: 'local' },
        startedAt: new Date().toISOString()
      }],
      foregroundProcessId: processId,
      outputStream: [],
      createdAt: new Date().toISOString()
    };

    const ctx = createMockContext();
    ctx.setDesktops([desktop]);
    const tabState = createDefaultTabState();
    tabState.activeExecutionIds.push('exec-active');
    ctx.processStates.set(processId, tabState);

    ctx.getForegroundProcessId = () => processId;
    ctx.getActiveDesktop = () => desktop;

    const actions = createExecutionActions(ctx);
    subscribed(actions.subscribeTerminalEvents());
    return { ctx, actions };
  }

  it('takes back a line that was not sent, and shows it cancelled with ArrowUp to bring it back', () => {
    const { ctx, actions } = setup({ sessionId: 's1', sessionManagerId: 'sm-1' });
    const state = ctx.processStates.get(processId)!;
    state.activeExecutionIds = [];
    unsentLines.open(processId, () => actions.addWithdrawn({ desktopId, processId }, ' Start-Sleep 60 '));
    expect(actions.cancel()).toBe(true);
    expect(mockSend).not.toHaveBeenCalled();
    expect(state.executions.at(-1)).toMatchObject({ command: 'Start-Sleep 60', cancelled: true, endTime: expect.any(Date) });
    expect(state.pendingCommandQueue).toEqual([]);
    expect(state.history.at(-1)?.command).toBe('Start-Sleep 60');
    // Nothing left to stop: the key is the entry's again (it copies).
    expect(actions.cancel()).toBe(false);
  });

  it('a line taken back for another machine is not recalled at home without its @machine', () => {
    const { ctx, actions } = setup({ sessionId: 's1', sessionManagerId: 'sm-1' });
    const state = ctx.processStates.get(processId)!;
    state.history = [];
    actions.addWithdrawn({ desktopId, processId }, 'rm x', 'box');
    expect(state.executions.at(-1)).toMatchObject({ command: 'rm x', hostKey: 'box' });
    expect(state.history).toEqual([]);
    actions.addWithdrawn({ desktopId, processId }, 'rm x', 'box', '@box rm x');
    expect(state.history.map((h) => h.command)).toEqual(['@box rm x']);
  });

  it('a running command goes before a line not sent yet', () => {
    const { actions } = setup({ sessionId: 's1', sessionManagerId: 'sm-1' });
    const told = vi.fn();
    const later = unsentLines.open(processId, told);
    expect(actions.cancel()).toBe(true);
    expect(told).not.toHaveBeenCalled();
    later.close();
  });

  it('sends sm:cancel with sessionManagerId and executionId', () => {
    const { actions } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-1' });
    actions.cancel();

    expect(mockSend).toHaveBeenCalledWith('sm:cancel', expect.objectContaining({
      sessionManagerId: 'sm-1',
      executionId: 'exec-active'
    }));
    expect(mockSend).not.toHaveBeenCalledWith('cancel', expect.anything());
  });

  it('a process with no sessionManagerId sends nothing and does not throw', () => {
    const { actions } = setup({ sessionId: 'sess-1' });

    expect(() => actions.cancel()).not.toThrow();
    expect(mockSend).not.toHaveBeenCalledWith('sm:cancel', expect.anything());
  });
});

describe('sm:exec:started handler', () => {
  const processId = 'proc-1';
  const desktopId = 'desktop-1';

  function setup() {
    handlers.clear();
    mockSend.mockClear();

    const desktop: Desktop = {
      id: desktopId,
      name: 'Test',
      processes: [{
        id: processId,
        sessionId: 'sess-1',
        sessionManagerId: 'sm-1',
        type: 'powershell',
        name: 'PS',
        command: 'pwsh',
        state: 'running',
        source: { kind: 'local' },
        startedAt: new Date().toISOString()
      }],
      foregroundProcessId: processId,
      outputStream: [],
      createdAt: new Date().toISOString()
    };

    const ctx = createMockContext();
    ctx.setDesktops([desktop]);
    ctx.processStates.set(processId, createDefaultTabState());

    ctx.getForegroundProcessId = () => processId;
    ctx.getActiveDesktop = () => desktop;
    ctx.findProcessBySessionManagerId = (smId: string) => {
      const d = ctx.getDesktops().find(d => d.processes.some(p => p.sessionManagerId === smId));
      if (!d) return undefined;
      const p = d.processes.find(p => p.sessionManagerId === smId);
      if (!p) return undefined;
      return { desktopId: d.id, processId: p.id };
    };

    const actions = createExecutionActions(ctx);
    subscribed(actions.subscribeTerminalEvents());
    return { ctx, actions };
  }

  // The user queued a command and scrolled up to read: its start renames the block and restarts its
  // clock, and the pane must not take that for a command just run (Terminal.svelte, pane-follow.ts).
  it('a queued command that starts is the same block to the pane following its end', async () => {
    const { endsWithNewBlock, submitTimes } = await import('$lib/utils/pane-follow');
    vi.useFakeTimers();
    try {
      const { ctx, actions } = setup();
      const list = () => ctx.processStates.get(processId)!.executions;
      const before = submitTimes(list());
      actions.executeOn({ desktopId, processId }, 'Get-Process', true);
      expect(endsWithNewBlock(before, list())).toBe(true);
      const queued = submitTimes(list());
      const { id, startTime } = { ...list()[0] };

      vi.advanceTimersByTime(60_000);
      emit('sm:exec:started', { sessionId: 'sm-1', executionId: 'server-1', clientExecutionId: id });
      expect(list()[0].id).toBe('server-1');
      expect(list()[0].startTime.getTime()).toBeGreaterThan(startTime.getTime());
      expect(endsWithNewBlock(queued, list())).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it('measures fe.cmd.started from the keypress, so work before sm:exec is counted', () => {
    // The submit mark used to be taken in submit(), AFTER a pty:resolveCommand round trip had come
    // back — invisible to fe.cmd.*. Routing now rides sm:exec itself; the mark still starts at the
    // keypress so anything awaited before the send is counted.
    const { actions } = setup();
    setPerfEnabled(true);
    perfReset();
    try {
      const keypressAt = performance.now() - 250; // the lookup took 250ms
      const desktop = { desktopId, processId };
      actions.executeOn(desktop, 'Get-Process', true, keypressAt);
      emit('sm:exec:started', { sessionId: 'sm-1', executionId: 'server-exec-perf' });

      const [started] = perfEvents('fe.cmd.started');
      expect(started).toBeDefined();
      expect(started.durationMs).toBeGreaterThanOrEqual(250);
    } finally {
      perfReset();
      setPerfEnabled(false);
    }
  });

  /**
   * A warm session answers before the frame that names the pane (AGENTS.md, early-execution-events): a batch of
   * rows that arrives first is held whole and replayed in place when sm:exec:started maps the execution.
   */
  it('holds a batch of rows that arrives before sm:exec:started and replays it after the mapping', () => {
    const { ctx, actions } = setup();
    actions.execute('ls');

    const cols = [{ name: 'Name', label: 'Name' }];
    emit('sm:objects', {
      sessionId: 'sm-1', executionId: 'server-exec-early', data: [{ n: 1 }, { n: 2 }],
      columnSets: [cols], actionSets: [[]], columnsRef: [0, 0], actionsRef: [0, 0]
    });
    emit('sm:exec:started', { sessionId: 'sm-1', executionId: 'server-exec-early' });
    pumpAnimationFrame();

    const exec = ctx.processStates.get(processId)!.executions.find((e) => e.id === 'server-exec-early')!;
    expect(exec.outputs.map((o) => o.type === 'object' && (o.data as unknown as { n: number }).n)).toEqual([1, 2]);
    expect(exec.outputs.map((o) => o.type === 'object' && o.data.columns)).toEqual([cols, cols]);
  });

  it('remaps pending execution to server executionId', () => {
    const { ctx, actions } = setup();
    actions.execute('Get-Process');

    const smExecCall = mockSend.mock.calls.find((c: unknown[]) => c[0] === 'sm:exec');
    const pendingId = smExecCall![1].executionId;

    const serverExecId = 'server-exec-abc';
    emit('sm:exec:started', { sessionId: 'sm-1', executionId: serverExecId });

    const state = ctx.processStates.get(processId)!;
    const exec = state.executions.find(e => e.id === serverExecId);
    expect(exec).toBeDefined();
    expect(exec!.command).toBe('Get-Process');

    // Pending id should no longer exist
    const oldExec = state.executions.find(e => e.id === pendingId);
    expect(oldExec).toBeUndefined();

    // Server executionId is in active list
    expect(state.activeExecutionIds).toContain(serverExecId);
  });

  it('server executionId is tracked in execution-to-process map', () => {
    const { ctx, actions } = setup();
    actions.execute('ls');

    const serverExecId = 'server-exec-xyz';
    emit('sm:exec:started', { sessionId: 'sm-1', executionId: serverExecId });

    expect(ctx.executionProcessMap.get(serverExecId)).toBe(processId);
  });

  it('subsequent sm:output routes to remapped execution', () => {
    const { ctx, actions } = setup();
    actions.execute('echo hello');

    const serverExecId = 'server-exec-route';
    emit('sm:exec:started', { sessionId: 'sm-1', executionId: serverExecId });

    emit('sm:output', {
      sessionId: 'sm-1',
      executionId: serverExecId,
      output: { content: 'hello', stream: 'stdout', timestamp: new Date().toISOString() }
    });
    pumpAnimationFrame();

    const state = ctx.processStates.get(processId)!;
    const exec = state.executions.find(e => e.id === serverExecId);
    expect(exec).toBeDefined();
    expect(exec!.outputs).toHaveLength(1);
    expect(exec!.outputs[0].type).toBe('text');
  });
});

describe('sm:exec:started clientExecutionId routing', () => {
  const processIdA = 'proc-a';
  const processIdB = 'proc-b';
  const desktopIdA = 'desktop-a';
  const desktopIdB = 'desktop-b';

  function setupTwoDesktops() {
    handlers.clear();
    mockSend.mockClear();

    const makeDesktop = (dId: string, pId: string, smId: string): Desktop => ({
      id: dId,
      name: dId,
      processes: [{
        id: pId,
        sessionId: 'sess-' + pId,
        sessionManagerId: smId,
        type: 'powershell',
        name: 'PS',
        command: 'pwsh',
        state: 'running',
        source: { kind: 'local' },
        startedAt: new Date().toISOString()
      }],
      foregroundProcessId: pId,
      outputStream: [],
      createdAt: new Date().toISOString()
    });

    // Both processes share the same session manager id to simulate multi-tab scenario
    const sharedSmId = 'sm-shared';
    const ctx = createMockContext();
    ctx.setDesktops([
      makeDesktop(desktopIdA, processIdA, sharedSmId),
      makeDesktop(desktopIdB, processIdB, sharedSmId),
    ]);
    ctx.processStates.set(processIdA, createDefaultTabState());
    ctx.processStates.set(processIdB, createDefaultTabState());

    ctx.findProcessBySessionManagerId = (smId: string) => {
      const d = ctx.getDesktops().find(d => d.processes.some(p => p.sessionManagerId === smId));
      if (!d) return undefined;
      const p = d.processes.find(p => p.sessionManagerId === smId);
      if (!p) return undefined;
      return { desktopId: d.id, processId: p.id };
    };

    const actions = createExecutionActions(ctx);
    subscribed(actions.subscribeTerminalEvents());
    return { ctx, actions, sharedSmId };
  }

  it('routes output to correct process using clientExecutionId when sessionManagerId is shared', () => {
    const { ctx, sharedSmId } = setupTwoDesktops();

    // Set up process B as the active foreground process
    ctx.getForegroundProcessId = () => processIdB;
    ctx.getActiveDesktop = () => ctx.getDesktops().find(d => d.id === desktopIdB)!;

    const stateB = ctx.processStates.get(processIdB)!;
    stateB.executions.push({
      id: 'pending-b',
      command: 'ls',
      sessionId: 'sess-' + processIdB,
      startTime: new Date(),
      outputs: []
    });
    stateB.pendingCommandQueue.push('pending-b');
    ctx.executionProcessMap.set('pending-b', processIdB);

    // sm:exec:started arrives with clientExecutionId pointing to process B's pending
    emit('sm:exec:started', {
      sessionId: sharedSmId,
      executionId: 'server-b-1',
      clientExecutionId: 'pending-b'
    });

    // Output must go to process B, not A
    expect(ctx.executionProcessMap.get('server-b-1')).toBe(processIdB);
    expect(ctx.executionProcessMap.get('server-b-1')).not.toBe(processIdA);

    const stateA = ctx.processStates.get(processIdA)!;
    expect(stateA.executions.find(e => e.id === 'server-b-1')).toBeUndefined();
    expect(stateB.executions.find(e => e.id === 'server-b-1')).toBeDefined();
    expect(stateB.activeExecutionIds).toContain('server-b-1');
  });
});

describe('createPtyExecution passes sessionManagerId', () => {
  const processId = 'proc-pty';
  const desktopId = 'desktop-pty';

  function setup(opts: { sessionId: string; sessionManagerId?: string }) {
    handlers.clear();
    mockSend.mockClear();

    const desktop: Desktop = {
      id: desktopId,
      name: 'PTY Test',
      processes: [{
        id: processId,
        sessionId: opts.sessionId,
        sessionManagerId: opts.sessionManagerId,
        type: 'powershell',
        name: 'PS',
        command: 'pwsh',
        state: 'running',
        source: { kind: 'local' },
        startedAt: new Date().toISOString()
      }],
      foregroundProcessId: processId,
      outputStream: [],
      createdAt: new Date().toISOString()
    };

    const ctx = createMockContext();
    ctx.setDesktops([desktop]);
    ctx.processStates.set(processId, createDefaultTabState());
    ctx.getForegroundProcessId = () => processId;
    ctx.getActiveSessionId = () => opts.sessionId;

    const actions = createExecutionActions(ctx);
    return { ctx, actions };
  }

  it('includes sessionManagerId in pty execution output when provided', () => {
    const { ctx, actions } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-pty-1' });

    const execId = actions.createPtyExecution('/x bash', {
      command: 'bash',
      args: [],
      sessionManagerId: 'sm-pty-1'
    });

    expect(execId).toBeTruthy();
    const state = ctx.processStates.get(processId)!;
    const exec = state.executions.find(e => e.id === execId);
    expect(exec).toBeDefined();
    expect(exec!.outputs).toHaveLength(1);
    const ptyOutput = exec!.outputs[0];
    expect(ptyOutput.type).toBe('pty');
    if (ptyOutput.type === 'pty') {
      expect(ptyOutput.sessionManagerId).toBe('sm-pty-1');
    }
  });

  it('omits sessionManagerId in pty output when not provided (fallback)', () => {
    const { ctx, actions } = setup({ sessionId: 'sess-1' });

    const execId = actions.createPtyExecution('/x bash', {
      command: 'bash',
      args: []
    });

    expect(execId).toBeTruthy();
    const state = ctx.processStates.get(processId)!;
    const exec = state.executions.find(e => e.id === execId);
    const ptyOutput = exec!.outputs[0];
    expect(ptyOutput.type).toBe('pty');
    if (ptyOutput.type === 'pty') {
      expect(ptyOutput.sessionManagerId).toBeUndefined();
    }
  });

  it('preserves all pty output fields alongside sessionManagerId', () => {
    const { ctx, actions } = setup({ sessionId: 'sess-1', sessionManagerId: 'sm-1' });

    const execId = actions.createPtyExecution('/x htop', {
      command: 'htop',
      args: ['--tree'],
      psSessionId: 'ps-1',
      sessionManagerId: 'sm-1'
    });

    const state = ctx.processStates.get(processId)!;
    const exec = state.executions.find(e => e.id === execId);
    const ptyOutput = exec!.outputs[0];
    expect(ptyOutput.type).toBe('pty');
    if (ptyOutput.type === 'pty') {
      expect(ptyOutput.command).toBe('htop');
      expect(ptyOutput.args).toEqual(['--tree']);
      expect(ptyOutput.psSessionId).toBe('ps-1');
      expect(ptyOutput.sessionManagerId).toBe('sm-1');
    }
  });
});

/**
 * Widget panels are spawned from the object that carries a `widget` kind, and bound to the
 * (session, RepoPath) that object reports — not to the active desktop or the session's live cwd.
 * That is what makes `git status; cd ../web; git status` produce two panels instead of one panel
 * that quietly changed which repository it describes.
 */
describe('widget panel spawning', () => {
  let ctx: ReturnType<typeof createMockContext>;
  let unsubs: (() => void)[];
  const processId = 'proc-1';
  const desktopId = 'desk-1';

  beforeEach(() => {
    handlers.clear();
    animationFrameQueue.clear();
    widgetPanelStore.reset();

    ctx = createMockContext();
    ctx.processStates.set(processId, createDefaultTabState());
    ctx.setDesktops([
      { id: desktopId, name: 'one', processes: [{ id: processId } as never], outputStream: [] } as never
    ]);

    const actions = createExecutionActions(ctx);
    unsubs = subscribed(actions.subscribeTerminalEvents());
  });

  afterEach(() => {
    unsubs.forEach((u) => u());
    widgetPanelStore.reset();
  });

  function emitGitStatus(repoPath: string, branch: string, sessionId = 'sm-1', enhanced?: Execution['enhanced']): void {
    const executionId = `exec-${repoPath}-${branch}`;
    ctx.executionProcessMap.set(executionId, processId);
    const state = ctx.processStates.get(processId)!;
    state.executions.push({
      id: executionId,
      command: 'git status',
      sessionId,
      startTime: new Date(),
      outputs: [],
      ...(enhanced ? { enhanced } : {})
    } as Execution);

    emit('sm:object', {
      sessionId,
      executionId,
      data: {
        id: 'obj-1',
        typeName: 'BeagleGitStatus',
        displayName: `Status: ${branch}`,
        kind: 'gitStatus',
        widget: 'gitStatus',
        properties: { RepoPath: repoPath, Branch: branch }
      }
    });
    pumpAnimationFrame();
  }

  it('spawns a panel bound to the repo the object reports', () => {
    emitGitStatus('/home/jdoe/api', 'main');

    const panels = widgetPanelStore.panelsFor(desktopId);
    expect(panels).toHaveLength(1);
    expect(panels[0].target).toEqual({ sessionManagerId: 'sm-1', repoPath: '/home/jdoe/api' });
    expect(panels[0].data.Branch).toBe('main');
  });

  it('spawns a second panel after a cd rather than re-pointing the first', () => {
    emitGitStatus('/home/jdoe/api', 'main');
    emitGitStatus('/home/jdoe/web', 'dev');

    const panels = widgetPanelStore.panelsFor(desktopId);
    expect(panels).toHaveLength(2);
    expect(panels.map((p) => p.target.repoPath)).toEqual(['/home/jdoe/api', '/home/jdoe/web']);
    // The first panel still describes the repository it was spawned from.
    expect(panels[0].data.Branch).toBe('main');
  });

  it('refreshes in place when the same repo reports again', () => {
    emitGitStatus('/home/jdoe/api', 'main');
    emitGitStatus('/home/jdoe/api', 'feature');

    const panels = widgetPanelStore.panelsFor(desktopId);
    expect(panels).toHaveLength(1);
    expect(panels[0].data.Branch).toBe('feature');
  });

  it('a typed line that opened the view brings it to the front again; the same object from any other line does not', () => {
    emitGitStatus('/home/jdoe/api', 'main');
    const key = widgetTabKey(widgetPanelStore.panelsFor(desktopId)[0].id);
    const front = () => paneTabs.see(desktopId, processId, [CLI_TAB, key]);
    expect(front()).toBe(key);
    paneTabs.select(desktopId, processId, CLI_TAB);

    emitGitStatus('/home/jdoe/api', 'plain');
    expect(front()).toBe(CLI_TAB);
    emitGitStatus('/home/jdoe/api', 'typed', 'sm-1', { title: 'Git status view' });
    expect(front()).toBe(key);
  });

  it('a rebase preview fetches what the object only names, and one already open keeps its contents meanwhile', () => {
    const open = (onto: string) => {
      ctx.executionProcessMap.set(`exec-${onto}`, processId);
      ctx.processStates.get(processId)!.executions.push({
        id: `exec-${onto}`, command: `git rebase ${onto}`, sessionId: 'sm-1', startTime: new Date(), outputs: [], enhanced: { title: 'Rebase preview' }
      } as Execution);
      emit('sm:object', { sessionId: 'sm-1', executionId: `exec-${onto}`, data: {
        id: 'obj-1', typeName: 'BeagleGitHistory', displayName: 'Rebase preview', kind: 'gitHistory', widget: 'gitHistory',
        properties: { RepoPath: '/home/jdoe/api', requestedOnto: onto }
      } });
      pumpAnimationFrame();
      return widgetPanelStore.panelsFor(desktopId);
    };

    const [panel] = open('main');
    expect(panel.args).toEqual({ onto: 'main' });
    expect(paneTabs.see(desktopId, processId, [CLI_TAB, widgetTabKey(panel.id)])).toBe(widgetTabKey(panel.id));

    widgetPanelStore.applyData(desktopId, panel.id, { rows: [], requestedOnto: 'main' });
    const again = open('release');
    expect(again).toHaveLength(1);
    expect(again[0].args).toEqual({ onto: 'release' });
    expect(again[0].data.rows).toEqual([]);
  });

  it('does not spawn for objects with no widget kind', () => {
    const executionId = 'exec-plain';
    ctx.executionProcessMap.set(executionId, processId);
    ctx.processStates.get(processId)!.executions.push({
      id: executionId, command: 'ls', sessionId: 'sm-1', startTime: new Date(), outputs: []
    } as Execution);

    emit('sm:object', {
      sessionId: 'sm-1',
      executionId,
      data: { id: 'o', typeName: 'FileInfo', displayName: 'a.txt', kind: 'fileInfo', properties: {} }
    });
    pumpAnimationFrame();

    expect(widgetPanelStore.panelsFor(desktopId)).toHaveLength(0);
  });

  /**
   * Without a RepoPath there is nothing to pin the panel to, and pinning it to the session's live
   * cwd is exactly the failure the binding exists to prevent. The object still renders inline.
   */
  it('does not spawn when the object reports no repo path', () => {
    const executionId = 'exec-norepo';
    ctx.executionProcessMap.set(executionId, processId);
    ctx.processStates.get(processId)!.executions.push({
      id: executionId, command: 'git status', sessionId: 'sm-1', startTime: new Date(), outputs: []
    } as Execution);

    emit('sm:object', {
      sessionId: 'sm-1',
      executionId,
      data: {
        id: 'o', typeName: 'BeagleGitStatus', displayName: 'Status',
        kind: 'gitStatus', widget: 'gitStatus', properties: { Branch: 'main' }
      }
    });
    pumpAnimationFrame();

    expect(widgetPanelStore.panelsFor(desktopId)).toHaveLength(0);
    const exec = ctx.processStates.get(processId)!.executions.find((e) => e.id === executionId);
    expect(exec!.outputs).toHaveLength(1);
  });
});

/**
 * Removing an execution block is the one thing that can orphan an inline PTY: the block is where
 * the process is re-attached from, and the unmount that follows a removal is a detach, not a kill
 * (InlinePtyTerminal never kills on cleanup, so a tab switch can re-attach). Every removal path
 * therefore has to end the PTYs it drops — Ctrl+L and `cls` used to disagree about this, and
 * `cls` left the process running unseen and still recorded for the next restore to resurrect.
 */
describe('removing executions ends the inline PTYs they hold', () => {
  let ctx: ReturnType<typeof createMockContext>;
  let actions: ReturnType<typeof createExecutionActions>;
  let unsubs: (() => void)[];
  const processId = 'proc-1';

  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    ctx = createMockContext();
    ctx.processStates.set(processId, createDefaultTabState());
    ctx.getForegroundProcessId = () => processId;
    actions = createExecutionActions(ctx);
    unsubs = subscribed(actions.subscribeTerminalEvents());
  });

  afterEach(() => {
    unsubs.forEach((u) => u());
  });

  /** A PTY execution with a live server-side process behind it, the way InlinePtyTerminal leaves one. */
  function liveInlinePty(executionId: string, sessionId: string) {
    const id = actions.createPtyExecutionForProcess(processId, 'htop', { args: [] });
    expect(id).not.toBeNull();
    // Re-key so the assertions can name it. The store adopts the process (as reattach does) so
    // killProcess knows which session manager to address.
    const state = ctx.processStates.get(processId)!;
    state.executions.find((e) => e.id === id)!.id = executionId;
    ctx.liveInlinePtys.set(executionId, sessionId);
    processStore.adoptProcess(sessionId, 'sm-1', 'htop');
  }

  function killsSent() {
    return mockSend.mock.calls.filter(([t]) => t === 'process:kill').map(([, p]) => p as { processId: string });
  }

  function forgetsSent() {
    return mockSend.mock.calls.filter(([t]) => t === 'desktop:forgetAttachment').map(([, p]) => p as { id: string });
  }

  /** The blocks still there: a clear removes finished ones (utils/console-clear.ts). */
  function shown(pid = processId) {
    return ctx.processStates.get(pid)!.executions.map((e) => e.id);
  }

  it('clear() (Ctrl+L) leaves a running inline terminal running and on screen — no kill, no forget', () => {
    liveInlinePty('pty-a', 'process:a');
    liveInlinePty('pty-b', 'process:b');
    mockSend.mockClear();

    actions.clear();

    expect(shown().sort()).toEqual(['pty-a', 'pty-b']);
    expect(killsSent()).toEqual([]);
    expect(forgetsSent()).toEqual([]);
    // Still bound: the terminals are reachable as before.
    expect(ctx.liveInlinePtys.get('pty-a')).toBe('process:a');
    expect(ctx.liveInlinePtys.get('pty-b')).toBe('process:b');
  });

  it('clear() removes ended blocks, keeps the running terminal, and keeps the commands for recall', () => {
    wireStaticExecution();
    liveInlinePty('pty-a', 'process:a');
    mockSend.mockClear();

    actions.clear();

    expect(shown()).toEqual(['pty-a']);
    expect(killsSent()).toEqual([]);
    expect(ctx.processStates.get(processId)!.clearedCommands).toHaveLength(1);
  });

  it('terminal:clear (cls / Clear-Host) takes the same path as Ctrl+L, and takes the cls block itself', () => {
    wireStaticExecution();
    liveInlinePty('pty-a', 'process:a');
    // The `clear` block is still running when the daemon's terminal:clear names it.
    ctx.processStates.get(processId)!.executions.push({
      id: 'exec-cls', command: 'clear', sessionId: 'sess-1', startTime: new Date(), outputs: []
    });
    ctx.getExecutionProcess = (id) => (id === 'exec-cls' ? processId : undefined);
    mockSend.mockClear();

    emit('terminal:clear', { sessionId: undefined, executionId: 'exec-cls' });

    expect(shown()).toEqual(['pty-a']);
    expect(killsSent()).toEqual([]);
    expect(forgetsSent()).toEqual([]);
  });

  it('terminal:clear addressed to a mapped session clears that process, not the foreground one', () => {
    ctx.processStates.set('proc-2', createDefaultTabState());
    ctx.findProcessBySessionId = (sid) => (sid === 'sess-2' ? { desktopId: 'd', processId: 'proc-2' } : undefined);
    ctx.processStates.get('proc-2')!.executions.push(endedExecution({
      id: 'exec-two', command: 'Get-Date', sessionId: 'sess-2', startTime: new Date(), outputs: []
    }, { endTime: new Date(), reason: 'complete' }));
    wireStaticExecution();
    mockSend.mockClear();

    emit('terminal:clear', { sessionId: 'sess-2' });

    expect(shown('proc-2')).toEqual([]);
    expect(shown()).toEqual(['exec-static']);
    expect(killsSent()).toEqual([]);
  });

  it('a block without a live PTY is removed without any kill', () => {
    wireStaticExecution();
    mockSend.mockClear();

    actions.clear();

    expect(shown()).toEqual([]);
    expect(killsSent()).toEqual([]);
    expect(forgetsSent()).toEqual([]);
  });

  it('retention never evicts a block whose PTY is still running', () => {
    liveInlinePty('pty-live', 'process:live');
    for (let i = 0; i < MAX_EXECUTIONS + 5; i++) {
      actions.createPtyExecutionForProcess(processId, `echo ${i}`, { args: [] });
    }
    const ids = ctx.processStates.get(processId)!.executions.map((e) => e.id);
    // The cap still holds — a newer, finished block was evicted in the live one's place.
    expect(ids).toContain('pty-live');
    expect(ids.length).toBe(MAX_EXECUTIONS);
    expect(killsSent()).toEqual([]);
  });

  function wireStaticExecution() {
    ctx.processStates.get(processId)!.executions.push(endedExecution({
      id: 'exec-static', command: 'Get-Date', sessionId: 'sess-1', startTime: new Date(), outputs: []
    }, { endTime: new Date(), reason: 'complete' }));
  }
});

describe('createPtyExecutionForProcess is idempotent on the process a block runs', () => {
  it('an attach for a process a block already holds live returns that block, even unstamped', () => {
    handlers.clear();
    const ctx = createMockContext();
    ctx.processStates.set('tile', createDefaultTabState());
    const actions = createExecutionActions(ctx);

    // A spawn block: no attachSessionId. Its spawn landed and bound it to p-htop.
    const spawned = actions.createPtyExecutionForProcess('tile', 'htop', { command: 'htop', args: [] })!;
    ctx.liveInlinePtys.set(spawned, 'p-htop');

    const again = actions.createPtyExecutionForProcess('tile', 'htop', {
      command: 'htop', args: [], attachSessionId: 'p-htop'
    });

    expect(again).toBe(spawned);
    expect(ctx.processStates.get('tile')!.executions).toHaveLength(1);
  });
});

/**
 * The 2026-12-07 replace: each restart of a cut-off terminal waited for its block to have a box to measure, so a
 * terminal on a desktop nobody was looking at came back only when that desktop was opened (minutes later), and one
 * on a desktop never opened never came back. A restart's spawn (`continueOf`) is sent by the store at once.
 */
describe('a restart of a cut-off terminal spawns now, not when its block is first on screen', () => {
  it('asks the store to spawn a continueOf block at once, and nothing else', () => {
    handlers.clear();
    const ctx = createMockContext();
    const spawnInlineNow = vi.fn();
    ctx.spawnInlineNow = spawnInlineNow;
    ctx.processStates.set('tab-on-hidden-desktop', createDefaultTabState());
    const actions = createExecutionActions(ctx);

    const restart = actions.createPtyExecutionForProcess('tab-on-hidden-desktop', 'claude', {
      command: 'claude', args: ['--dangerously-skip-permissions', '-c'], sessionManagerId: 'sm-1', cwd: '/w', continueOf: 'old-1'
    })!;
    expect(spawnInlineNow).toHaveBeenCalledWith(restart, {
      sessionManagerId: 'sm-1', command: 'claude', args: ['--dangerously-skip-permissions', '-c'], cwd: '/w', continueOf: 'old-1'
    });

    // Its record goes with the tombstone; the server must hear that it was reopened, not dismissed.
    expect(forgetPayload('old-1')).toEqual({ id: 'old-1', reason: 'continued' });

    // A typed command, and an attach, still spawn (or attach) from their terminal as before.
    actions.createPtyExecutionForProcess('tab-on-hidden-desktop', 'htop', { command: 'htop', args: [], sessionManagerId: 'sm-1' });
    actions.createPtyExecutionForProcess('tab-on-hidden-desktop', 'claude', { args: [], sessionManagerId: 'sm-1', attachSessionId: 'live-1', continueOf: 'old-2' });
    expect(spawnInlineNow).toHaveBeenCalledTimes(1);
  });
});

/**
 * A command is for the tab it was typed into. Routing it can wait up to 30s behind a running
 * command, and by then "the active tab" may be another one on another host — so the target is
 * captured at the keypress and every later step addresses it explicitly.
 */
describe('explicit execution targets', () => {
  function proc(id: string, sessionManagerId: string) {
    return {
      id,
      sessionId: `sess-${id}`,
      sessionManagerId,
      type: 'powershell' as const,
      name: 'PS',
      command: 'pwsh',
      state: 'running' as const,
      startedAt: new Date().toISOString()
    };
  }

  function setup() {
    handlers.clear();
    mockSend.mockClear();
    notificationStore.dismissAll();

    const local: Desktop = {
      id: 'desk-local', name: 'Local', processes: [proc('p-local', 'sm-local')],
      foregroundProcessId: 'p-local', outputStream: [], createdAt: new Date().toISOString()
    };
    const remote: Desktop = {
      id: 'desk-remote', name: 'Remote', processes: [proc('p-remote', 'sm-remote')],
      foregroundProcessId: 'p-remote', outputStream: [], createdAt: new Date().toISOString()
    };

    const ctx = createMockContext();
    ctx.setDesktops([local, remote]);
    ctx.processStates.set('p-local', createDefaultTabState());
    ctx.processStates.set('p-remote', createDefaultTabState());

    // The user starts on the local desktop.
    let active = local;
    ctx.getActiveDesktop = () => active;
    ctx.getForegroundProcessId = () => active.foregroundProcessId;
    ctx.getActiveSessionId = () => active.processes[0].sessionId ?? null;

    const actions = createExecutionActions(ctx);
    return { ctx, actions, switchTo: (d: 'local' | 'remote') => { active = d === 'local' ? local : remote; } };
  }

  function droppedToasts() {
    return notificationStore.notifications.filter((n) => n.title === 'Command not run');
  }

  it('captures the active desktop and its foreground process', () => {
    const { actions } = setup();
    expect(actions.captureTarget()).toEqual({ desktopId: 'desk-local', processId: 'p-local' });
  });

  it('runs on the captured tab after the user switched to another one', () => {
    const { ctx, actions, switchTo } = setup();
    const target = actions.captureTarget()!;

    switchTo('remote');
    expect(actions.executeOn(target, 'Remove-Item ./build -Recurse', false)).toBe(true);

    const execs = mockSend.mock.calls.filter((c: unknown[]) => c[0] === 'sm:exec');
    expect(execs).toHaveLength(1);
    expect(execs[0][1]).toMatchObject({
      sessionManagerId: 'sm-local',
      command: 'Remove-Item ./build -Recurse',
      bashMode: false
    });
    expect(ctx.processStates.get('p-local')!.executions).toHaveLength(1);
    expect(ctx.processStates.get('p-remote')!.executions).toHaveLength(0);
    expect(ctx.executionProcessMap.get(execs[0][1].executionId)).toBe('p-local');
  });

  it('execute() still follows whatever is active when it is called', () => {
    const { actions, switchTo } = setup();
    switchTo('remote');
    actions.execute('ls');
    expect(mockSend).toHaveBeenCalledWith('sm:exec', expect.objectContaining({ sessionManagerId: 'sm-remote' }));
  });

  it('follows a rebind of the target process rather than its stale session manager', () => {
    const { ctx, actions } = setup();
    const target = actions.captureTarget()!;
    ctx.getDesktops()[0].processes[0].sessionManagerId = 'sm-local-rebound';

    actions.executeOn(target, 'ls');

    expect(mockSend).toHaveBeenCalledWith('sm:exec', expect.objectContaining({ sessionManagerId: 'sm-local-rebound' }));
  });

  it('drops the command with a notice when the captured tab is gone, never rerouting it', () => {
    const { ctx, actions, switchTo } = setup();
    const target = actions.captureTarget()!;

    switchTo('remote');
    ctx.getDesktops()[0].processes = [];

    expect(actions.executeOn(target, 'git push --force')).toBe(false);

    expect(mockSend).not.toHaveBeenCalledWith('sm:exec', expect.anything());
    expect(ctx.processStates.get('p-remote')!.executions).toHaveLength(0);
    expect(droppedToasts()).toHaveLength(1);
    expect(droppedToasts()[0].message).toContain('git push --force');
  });

  it('says the connection failed, not that the tab is gone, when the tab was kept', () => {
    const { actions } = setup();

    actions.reportDroppedCommand('npm test', 'connect-failed');
    actions.reportDroppedCommand('npm run build');

    // Newest first.
    const [gone, kept] = droppedToasts().map((t) => t.message);
    expect(kept).toContain('npm test');
    expect(kept).toContain('connection for its tab failed');
    expect(kept).not.toContain('no longer available');
    expect(gone).toContain('no longer available');
  });

  it('sends nothing, and reports nothing, while the target session is not up yet', () => {
    const { ctx, actions } = setup();
    const target = actions.captureTarget()!;
    ctx.getDesktops()[0].processes[0].sessionId = undefined;

    expect(actions.executeOn(target, 'ls')).toBe(false);
    expect(mockSend).not.toHaveBeenCalledWith('sm:exec', expect.anything());
    expect(droppedToasts()).toHaveLength(0);
  });

  it('opens a routed PTY block in the captured tab, stamped with that tab session', () => {
    const { ctx, actions, switchTo } = setup();
    const target = actions.captureTarget()!;

    switchTo('remote');
    const id = actions.createPtyExecutionOn(target, 'htop', { command: 'htop', args: [], sessionManagerId: 'sm-local' });

    expect(id).toBeTruthy();
    const block = ctx.processStates.get('p-local')!.executions[0];
    expect(block.id).toBe(id);
    expect(block.sessionId).toBe('sess-p-local');
    expect(ctx.processStates.get('p-remote')!.executions).toHaveLength(0);
    expect(ctx.executionProcessMap.get(id!)).toBe('p-local');
  });

  it('a PTY block opened after its host answered keeps when its line was submitted', () => {
    const { ctx, actions } = setup();
    const target = { ...actions.captureTarget()!, submittedAt: Date.now() - 5_000 };

    actions.createPtyExecutionOn(target, '/x bash', { command: 'bash', args: [], sessionManagerId: 'sm-local' });

    expect(ctx.processStates.get('p-local')!.executions[0].submittedAt?.getTime()).toBe(target.submittedAt);
    expect(ctx.processStates.get('p-local')!.executions[0].untyped).toBeUndefined();
  });

  it('a PTY block or command no typed line started says so', () => {
    const { ctx, actions } = setup();
    actions.createPtyExecutionForProcess('p-local', 'claude', { command: 'claude', args: [], respawnOf: 'r-1' });
    actions.executeOn(actions.captureTarget()!, 'htop', false);
    expect(ctx.processStates.get('p-local')!.executions.map((e) => e.untyped)).toEqual([true, true]);
  });

  it('does not open a routed PTY block anywhere when the captured tab is gone', () => {
    const { ctx, actions, switchTo } = setup();
    const target = actions.captureTarget()!;
    switchTo('remote');
    ctx.getDesktops()[0].processes = [];

    expect(actions.createPtyExecutionOn(target, 'htop', { command: 'htop', args: [] })).toBeNull();
    expect(ctx.processStates.get('p-remote')!.executions).toHaveLength(0);
    expect(droppedToasts()).toHaveLength(1);
  });

  it('writes a routing error into the captured tab, not the one in front', () => {
    const { ctx, actions, switchTo } = setup();
    const target = actions.captureTarget()!;
    switchTo('remote');

    actions.addSystemError('foo', 'Could not run "foo": bridge is down', target);

    expect(ctx.processStates.get('p-local')!.executions).toHaveLength(1);
    expect(ctx.processStates.get('p-remote')!.executions).toHaveLength(0);
  });

  it('writes a late result (a finished transfer) into the captured tab, not the one in front', () => {
    const { ctx, actions, switchTo } = setup();
    const target = actions.captureTarget()!;
    switchTo('remote');

    actions.addSystemInfo('/upload a.txt', 'Upload complete: a.txt (1 KB)', target);

    expect(ctx.processStates.get('p-local')!.executions).toHaveLength(1);
    expect(ctx.processStates.get('p-remote')!.executions).toHaveLength(0);
  });
});

/**
 * A clear has to hold across a reload: the daemon's console timeline is what `sm:get-history`
 * refills the transcript from, so the daemon deletes the output there (`sm:clear-output`).
 */
describe('clearing a transcript deletes the daemon history of that process', () => {
  function proc(id: string, sessionManagerId?: string) {
    return {
      id,
      sessionId: `sess-${id}`,
      sessionManagerId,
      type: 'powershell' as const,
      name: 'PS',
      command: 'pwsh',
      state: 'running' as const,
      startedAt: new Date().toISOString()
    };
  }

  function setup(opts: { frontManager?: string } = { frontManager: 'sm-front' }) {
    handlers.clear();
    mockSend.mockClear();

    const desktop: Desktop = {
      id: 'desk', name: 'D', processes: [proc('p-front', opts.frontManager), proc('p-back', 'sm-back')],
      foregroundProcessId: 'p-front', outputStream: [], createdAt: new Date().toISOString()
    };
    const ctx = createMockContext();
    ctx.setDesktops([desktop]);
    for (const p of desktop.processes) {
      const state = createDefaultTabState();
      state.executions.push(endedExecution({
        id: `exec-${p.id}`, command: 'Get-Date', sessionId: p.sessionId ?? '', startTime: new Date(), outputs: []
      }, { endTime: new Date(), reason: 'complete' }));
      ctx.processStates.set(p.id, state);
    }
    ctx.getForegroundProcessId = () => 'p-front';
    ctx.findProcessBySessionManagerId = (id) => {
      const found = desktop.processes.find((p) => p.sessionManagerId === id);
      return found ? { desktopId: desktop.id, processId: found.id } : undefined;
    };

    const actions = createExecutionActions(ctx);
    const unsubs = subscribed(actions.subscribeTerminalEvents());
    return { ctx, actions, unsubs };
  }

  /** The blocks still drawn. */
  function shown(ctx: ReturnType<typeof setup>['ctx'], pid: string) {
    return ctx.processStates.get(pid)!.executions;
  }

  function clearRequests() {
    return mockSend.mock.calls
      .filter(([t]) => t === 'sm:clear-output')
      .map(([, p]) => p as { sessionManagerId: string; correlationId: string });
  }

  /** Answer every outstanding request, so none is left holding its silence timer. */
  afterEach(() => {
    for (const { correlationId } of clearRequests()) emit('sm:clear-output:result', { correlationId });
  });

  it('clear() (Ctrl+L) asks the foreground process session manager to delete its finished output', () => {
    const { ctx, actions, unsubs } = setup();

    actions.clear();

    expect(shown(ctx, 'p-front')).toEqual([]);
    expect(clearRequests()).toHaveLength(1);
    expect(clearRequests()[0].sessionManagerId).toBe('sm-front');
    expect(clearRequests()[0].correlationId).toBeTruthy();
    unsubs.forEach((u) => u());
  });

  it('terminal:clear carries a session-manager id and clears THAT process, here and in the daemon', () => {
    const { ctx, unsubs } = setup();

    // What SmHandler sends for `cls`: the session manager id, under the name `sessionId`.
    emit('terminal:clear', { sessionId: 'sm-back' });

    expect(shown(ctx, 'p-back')).toEqual([]);
    expect(ctx.processStates.get('p-front')!.executions).toHaveLength(1);
    expect(clearRequests().map((r) => r.sessionManagerId)).toEqual(['sm-back']);
    unsubs.forEach((u) => u());
  });

  /**
   * The bug: a claude tile riding the console's manager was found first, so `clear` / `cls` in
   * the console cleared the tile (and the daemon refused the tile's history clear), leaving every
   * block on screen with the cls block itself showing a green tick and "no output".
   */
  function shareManager(ctx: ReturnType<typeof setup>['ctx'], tileFirst = true) {
    const desktop = ctx.getDesktops()[0];
    const tile = { ...proc('p-tile', 'sm-front'), type: 'pty' as const, name: 'claude', command: 'claude' };
    desktop.processes = tileFirst ? [tile, ...desktop.processes] : [...desktop.processes, tile];
    const state = createDefaultTabState();
    state.executions.push({ id: 'exec-p-tile', command: 'claude', sessionId: 'sess-p-tile', startTime: new Date(), outputs: [] });
    ctx.processStates.set('p-tile', state);
    ctx.findProcessBySessionManagerId = (id) => {
      const found = desktop.processes.find((p) => p.sessionManagerId === id);
      return found ? { desktopId: desktop.id, processId: found.id } : undefined;
    };
    return desktop;
  }

  it('cls clears the console that ran it, not a PTY tile listed first on the same manager', () => {
    const { ctx, actions, unsubs } = setup();
    shareManager(ctx);
    actions.execute('cls');
    const clsId = ctx.processStates.get('p-front')!.executions.at(-1)!.id;

    emit('terminal:clear', { sessionId: 'sm-front', executionId: clsId });
    emit('sm:exec:complete', { sessionId: 'sm-front', executionId: clsId, exitCode: 0 });

    // Every block folds, the cls block included, and the tile is untouched.
    expect(shown(ctx, 'p-front')).toEqual([]);
    expect(ctx.processStates.get('p-tile')!.executions).toHaveLength(1);
    const sent = clearRequests()[0] as unknown as { sessionManagerId: string; ending?: { processId: string } };
    expect(sent.sessionManagerId).toBe('sm-front');
    expect(sent.ending?.processId).toBe('p-front');
    unsubs.forEach((u) => u());
  });

  it('without an execution id (older backend) a shared manager resolves to the foreground process', () => {
    const { ctx, unsubs } = setup();
    shareManager(ctx);

    emit('terminal:clear', { sessionId: 'sm-front' });

    expect(shown(ctx, 'p-front')).toEqual([]);
    expect(ctx.processStates.get('p-tile')!.executions).toHaveLength(1);
    unsubs.forEach((u) => u());
  });

  it('without an execution id, a shared manager not in front resolves to its shell, not its tile', () => {
    const { ctx, unsubs } = setup();
    const desktop = ctx.getDesktops()[0];
    const tile = { ...proc('p-tile', 'sm-back'), type: 'pty' as const, name: 'claude', command: 'claude' };
    desktop.processes = [tile, ...desktop.processes];
    const state = createDefaultTabState();
    state.executions.push({ id: 'exec-p-tile', command: 'claude', sessionId: 'sess-p-tile', startTime: new Date(), outputs: [] });
    ctx.processStates.set('p-tile', state);

    emit('terminal:clear', { sessionId: 'sm-back' });

    expect(shown(ctx, 'p-back')).toEqual([]);
    expect(ctx.processStates.get('p-tile')!.executions).toHaveLength(1);
    unsubs.forEach((u) => u());
  });

  it('takes recovered and ended blocks too — everything that has ended', () => {
    const { ctx, unsubs } = setup();
    const execs = ctx.processStates.get('p-front')!.executions;
    execs.push({ id: 'exec-recovered', command: 'cd proj', sessionId: 'sess-p-front', startTime: new Date(), endTime: new Date(), outputs: [], recovered: true } as never);
    execs.push({ id: 'exec-ended-pty', command: 'claude', sessionId: 'sess-p-front', startTime: new Date(), endTime: new Date(),
      outputs: [{ type: 'pty', command: 'claude', args: [], attachSessionId: 'process:gone' }] } as never);

    emit('terminal:clear', { sessionId: 'sm-front' });

    expect(shown(ctx, 'p-front')).toEqual([]);
    unsubs.forEach((u) => u());
  });

  it('clears one finished block, naming it to the daemon, and leaves the rest', () => {
    const { ctx, actions, unsubs } = setup();
    const state = ctx.processStates.get('p-front')!;
    state.executions.push(
      endedExecution({ id: 'two', command: 'ls', sessionId: '', startTime: new Date(), outputs: [] }, { endTime: new Date(), reason: 'complete' }),
      { id: 'running', command: 'sleep 9', sessionId: '', startTime: new Date(), outputs: [] });
    const marks = () => clearRequests() as unknown as { sessionManagerId: string; correlationId: string; executionIds: string[] }[];

    expect(actions.clearFinishedOutput('p-front', 'two')).toBe(true);
    expect(shown(ctx, 'p-front').map((e) => e.id)).toEqual(['exec-p-front', 'running']);
    expect(marks()).toEqual([expect.objectContaining({ sessionManagerId: 'sm-front', executionIds: ['two'] })]);

    // Not a finished block, and one already cleared: nothing to do, nothing sent.
    expect(actions.clearFinishedOutput('p-front', 'running')).toBe(false);
    expect(actions.clearFinishedOutput('p-front', 'two')).toBe(false);
    expect(actions.clearFinishedOutput('p-back', 'two')).toBe(false);
    expect(marks()).toHaveLength(1);

    // All finished output: the running command stays, and only what went is named.
    expect(actions.clearFinishedOutput('p-front', null)).toBe(true);
    expect(shown(ctx, 'p-front').map((e) => e.id)).toEqual(['running']);
    expect(marks()[1].executionIds).toEqual(['exec-p-front']);
    unsubs.forEach((u) => u());
  });

  it("the console's clear reaches every machine whose rows it shows, each block on the host that ran it", () => {
    const { ctx, unsubs } = setup();
    const actions = createExecutionActions(ctx, { machineShells: (id) =>
      (id === 'p-front' ? [{ processId: 'shell-b', sessionManagerId: 'sm-b', hostKey: 'host-b' }] : []) });
    const add = () => ctx.processStates.get('p-front')!.executions.push({
      id: 'on-b', command: 'make', sessionId: '', startTime: new Date(), endTime: new Date(), outputs: [], hostKey: 'host-b' });
    add();

    actions.clearFinishedOutput('p-front', null);
    expect(clearRequests().map((r) => [r.sessionManagerId, (r as unknown as { executionIds: string[] }).executionIds]))
      .toEqual([['sm-front', ['exec-p-front']], ['sm-b', ['on-b']]]);
    // What was typed there is still recalled (↑ with that machine as the target).
    expect(ctx.processStates.get('p-front')!.clearedCommands).toContainEqual({ command: 'make', hostKey: 'host-b' });

    add();
    actions.clear();
    expect(clearRequests().slice(2).map((r) => r.sessionManagerId)).toEqual(['sm-front', 'sm-b']);
    unsubs.forEach((u) => u());
  });

  it("another window's clear takes the same output from here, and nothing running", () => {
    const { ctx, unsubs } = setup();
    const execs = ctx.processStates.get('p-front')!.executions;
    execs.push({ id: 'later', command: 'ls', sessionId: '', startTime: new Date(), endTime: new Date(), outputs: [] });
    execs.push({ id: 'going', command: 'sleep 9', sessionId: '', startTime: new Date(), outputs: [] });

    emit('sm:output-cleared', { sessionId: 'sm-front', executionIds: ['exec-p-front', 'going'], all: true, running: ['going'] });

    expect(shown(ctx, 'p-front').map((e) => e.id)).toEqual(['later', 'going']);
    expect(shown(ctx, 'p-back')).toHaveLength(1);
    expect(clearRequests(), 'hearing of a clear is not one').toEqual([]);
    unsubs.forEach((u) => u());
  });

  it('sends only which process asks (facts), never a naming of its own — the backend names, the daemon decides', () => {
    const { actions, unsubs } = setup();

    actions.clear();

    const sent = clearRequests()[0] as unknown as { processIds?: string[]; ending?: { processId: string; type?: string } };
    expect(sent.processIds).toBeUndefined();
    expect(sent.ending?.processId).toBe('p-front');
    unsubs.forEach((u) => u());
  });

  it('a process with no session manager is cleared locally and sends nothing', () => {
    const { ctx, actions, unsubs } = setup({ frontManager: undefined });

    actions.clear();

    expect(shown(ctx, 'p-front')).toEqual([]);
    expect(clearRequests()).toEqual([]);
    unsubs.forEach((u) => u());
  });

  it('a refused clear leaves the page cleared, and says the output may come back', async () => {
    const { ctx, actions, unsubs } = setup();
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});

    actions.clear();
    const { correlationId } = clearRequests()[0];
    emit('sm:clear-output:error', { correlationId, error: 'Session manager not found' });
    await Promise.resolve();
    await Promise.resolve();

    expect(shown(ctx, 'p-front')).toEqual([]);
    expect(warn).toHaveBeenCalledTimes(1);
    warn.mockRestore();
    unsubs.forEach((u) => u());
  });
});

/**
 * A clear takes finished output; it never ends or forgets work. A command running or queued when the clear
 * lands stays on screen with its ids intact, so Stop still reaches it and its start and completion
 * still land on its block. It used to remove the blocks and retire their ids, which is how a queued
 * command came back as a blank block and Stop-all cancelled ids the daemon never heard of.
 */
describe('clearing keeps running and queued commands where they are', () => {
  function setup() {
    handlers.clear();
    mockSend.mockClear();
    const desktop: Desktop = {
      id: 'desk', name: 'D', foregroundProcessId: 'p1', outputStream: [], createdAt: new Date().toISOString(),
      processes: [{
        id: 'p1', sessionId: 'sess-1', sessionManagerId: 'sm-1', type: 'powershell', name: 'PS',
        command: 'pwsh', state: 'running', startedAt: new Date().toISOString()
      }]
    };
    const ctx = createMockContext();
    ctx.setDesktops([desktop]);
    ctx.processStates.set('p1', createDefaultTabState());
    ctx.getForegroundProcessId = () => 'p1';
    ctx.findProcessBySessionManagerId = (id) => (id === 'sm-1' ? { desktopId: 'desk', processId: 'p1' } : undefined);
    const actions = createExecutionActions(ctx);
    const unsubs = subscribed(actions.subscribeTerminalEvents());
    const execIds = () => mockSend.mock.calls.filter(([t]) => t === 'sm:exec').map(([, p]) => (p as { executionId: string }).executionId);
    return { ctx, actions, unsubs, execIds };
  }

  afterEach(() => {
    for (const [type, p] of mockSend.mock.calls) {
      if (type === 'sm:clear-output') emit('sm:clear-output:result', { correlationId: (p as { correlationId: string }).correlationId });
    }
  });

  it('`cls` takes its own block and leaves a queued command queued and on screen', () => {
    const { ctx, actions, unsubs, execIds } = setup();
    actions.execute('sleep 5');
    actions.execute('cls');
    const [queued, cls] = execIds();

    // What SmHandler answers `cls` with: a clear naming the cls block, then its completion.
    emit('terminal:clear', { sessionId: 'sm-1', executionId: cls });
    emit('sm:exec:complete', { sessionId: 'sm-1', executionId: cls, exitCode: 0 });

    const state = ctx.processStates.get('p1')!;
    expect(state.executions.map((e) => e.id)).toEqual([queued]);
    expect(state.pendingCommandQueue).toContain(queued);
    expect(ctx.executionProcessMap.get(queued)).toBe('p1');
    unsubs.forEach((u) => u());
  });

  it('a queued command keeps its block through a clear, and its start lands on it', () => {
    const { ctx, actions, unsubs, execIds } = setup();
    actions.execute('Get-Date');
    const [pending] = execIds();
    actions.clear();

    emit('sm:exec:started', { sessionId: 'sm-1', executionId: 'x-1', clientExecutionId: pending });

    const state = ctx.processStates.get('p1')!;
    expect(state.executions.map((e) => [e.id, e.command])).toEqual([['x-1', 'Get-Date']]);
    expect(state.activeExecutionIds).toEqual(['x-1']);
    unsubs.forEach((u) => u());
  });
});

/**
 * Every running block can be ended by the user. Stop asks the block's OWN session manager to
 * cancel THAT execution; when the server does not settle it in time — or cannot be asked — the
 * control becomes Dismiss, which ends the block here. Nothing depends on a reply to `sm:cancel`.
 */
describe('Stop / Dismiss on a running block', () => {
  const processId = 'proc-1';
  const desktopId = 'desktop-1';

  function setup(opts: { processManager?: string; adopt?: Record<string, 'connected' | 'disconnected'> } = {}) {
    handlers.clear();
    mockSend.mockClear();
    vi.useFakeTimers();
    const adopt: Record<string, 'connected' | 'disconnected'> = opts.adopt ?? { 'sm-own': 'connected', 'sm-front': 'connected' };
    for (const [id, state] of Object.entries(adopt)) {
      sessionManagerStore.adoptSessionManager({
        id, connectionKind: 'local', connectionUri: null, cwd: '', env: {}, shellPath: '', state
      });
    }

    const desktop: Desktop = {
      id: desktopId,
      name: 'Test',
      processes: [{
        id: processId,
        sessionId: 'sess-1',
        sessionManagerId: opts.processManager ?? 'sm-front',
        type: 'powershell',
        name: 'PS',
        command: 'pwsh',
        state: 'running',
        source: { kind: 'local' },
        startedAt: new Date().toISOString()
      }],
      foregroundProcessId: processId,
      outputStream: [],
      createdAt: new Date().toISOString()
    };

    const ctx = createMockContext();
    ctx.setDesktops([desktop]);
    ctx.processStates.set(processId, createDefaultTabState());
    ctx.getForegroundProcessId = () => processId;
    ctx.getActiveDesktop = () => desktop;
    ctx.findProcessBySessionManagerId = (id) =>
      desktop.processes.some((p) => p.sessionManagerId === id) ? { desktopId, processId } : undefined;

    const actions = createExecutionActions(ctx);
    const unsubs = subscribed(actions.subscribeTerminalEvents());
    return { ctx, actions, unsubs };
  }

  afterEach(() => {
    vi.useRealTimers();
  });

  /** A block the daemon has already named, running on `sessionManagerId`. */
  function running(ctx: ReturnType<typeof createMockContext>, id: string, sessionManagerId = 'sm-own'): void {
    ctx.executionProcessMap.set(id, processId);
    const state = ctx.processStates.get(processId)!;
    state.executions.push({ id, command: 'sleep 999', sessionId: 'sess-1', sessionManagerId, startTime: new Date(), outputs: [] });
    state.activeExecutionIds.push(id);
  }

  function exec(ctx: ReturnType<typeof createMockContext>, id: string): Execution | undefined {
    return ctx.processStates.get(processId)!.executions.find((e) => e.id === id);
  }

  function cancels(): Array<Record<string, unknown>> {
    return mockSend.mock.calls
      .filter((c: unknown[]) => c[0] === 'sm:cancel')
      .map((c: unknown[]) => c[1] as Record<string, unknown>);
  }

  it('Stop cancels THAT execution on its own session manager — never the active one', () => {
    const { ctx, actions, unsubs } = setup();
    running(ctx, 'x-1', 'sm-own');

    actions.stopExecution('x-1');

    expect(cancels()).toEqual([expect.objectContaining({ sessionManagerId: 'sm-own', executionId: 'x-1' })]);
    expect(exec(ctx, 'x-1')!.stopRequested).toBe(true);
    expect(exec(ctx, 'x-1')!.stopEscalated).toBeFalsy();
    // A second press while it is stopping asks nothing more.
    actions.stopExecution('x-1');
    expect(cancels()).toHaveLength(1);
    unsubs.forEach((u) => u());
  });

  it('a Stop the server settles in time is an ordinary completion — no Dismiss is ever offered', () => {
    const { ctx, actions, unsubs } = setup();
    running(ctx, 'x-1');

    actions.stopExecution('x-1');
    emit('sm:complete', { sessionId: 'sm-own', executionId: 'x-1', exitCode: 130 });
    vi.advanceTimersByTime(10_000);

    expect(exec(ctx, 'x-1')!.endTime).toBeInstanceOf(Date);
    expect(exec(ctx, 'x-1')!.stopEscalated).toBeFalsy();
    expect(exec(ctx, 'x-1')!.dismissed).toBeUndefined();
    unsubs.forEach((u) => u());
  });

  it('an unconfirmed Stop escalates to Dismiss, which ends the block locally; late frames are ignored', () => {
    const { ctx, actions, unsubs } = setup();
    running(ctx, 'x-1');

    actions.stopExecution('x-1');
    vi.advanceTimersByTime(STOP_ESCALATION_MS);
    expect(exec(ctx, 'x-1')!.stopEscalated).toBe(true);
    expect(exec(ctx, 'x-1')!.endTime).toBeUndefined();

    actions.stopExecution('x-1');
    const dismissed = exec(ctx, 'x-1')!;
    expect(dismissed.endTime).toBeInstanceOf(Date);
    expect(dismissed.dismissed).toBe('user');
    expect(ctx.processStates.get(processId)!.activeExecutionIds).toEqual([]);

    // The server answers after all: nothing is revived, re-ended or thrown.
    expect(() => {
      emit('sm:output', { sessionId: 'sm-own', executionId: 'x-1', output: { content: 'late' } });
      emit('sm:complete', { sessionId: 'sm-own', executionId: 'x-1', exitCode: 0 });
      vi.advanceTimersByTime(1_000);
    }).not.toThrow();
    const after = exec(ctx, 'x-1')!;
    expect(after.outputs).toEqual([]);
    expect(after.exitCode).toBeUndefined();
    expect(after.dismissed).toBe('user');
    expect(ctx.processStates.get(processId)!.executions).toHaveLength(1);
    unsubs.forEach((u) => u());
  });

  it('a refused cancel escalates at once rather than waiting out the deadline', async () => {
    const { ctx, actions, unsubs } = setup();
    running(ctx, 'x-1');

    actions.stopExecution('x-1');
    const { correlationId } = cancels()[0];
    emit('sm:error', { correlationId, error: 'Local SessionServer bridge is not available' });
    await Promise.resolve();
    await Promise.resolve();

    expect(exec(ctx, 'x-1')!.stopEscalated).toBe(true);
    unsubs.forEach((u) => u());
  });

  it('a block whose session manager is gone or disconnected offers Dismiss immediately', () => {
    const { ctx, actions, unsubs } = setup({ adopt: { 'sm-own': 'disconnected' } });
    running(ctx, 'x-down', 'sm-own');
    running(ctx, 'x-unknown', 'sm-nobody-knows');

    actions.stopExecution('x-down');
    actions.stopExecution('x-unknown');

    expect(exec(ctx, 'x-down')!.stopEscalated).toBe(true);
    expect(exec(ctx, 'x-unknown')!.stopEscalated).toBe(true);
    unsubs.forEach((u) => u());
  });

  it('a queued command is cancelled by its real id as soon as the daemon names it', () => {
    const { ctx, actions, unsubs } = setup({ processManager: 'sm-own' });
    actions.execute('sleep 999');
    const pendingId = ctx.processStates.get(processId)!.pendingCommandQueue[0];

    actions.stopExecution(pendingId);
    // Nothing to address yet: sm.exec never takes our id, so the cancel waits for the daemon's.
    expect(cancels()).toEqual([]);
    expect(exec(ctx, pendingId)!.stopRequested).toBe(true);

    emit('sm:exec:started', { sessionId: 'sm-own', executionId: 'x-real', clientExecutionId: pendingId });
    expect(cancels()).toEqual([expect.objectContaining({ sessionManagerId: 'sm-own', executionId: 'x-real' })]);

    // The escalation armed under the pending id follows the rename.
    vi.advanceTimersByTime(STOP_ESCALATION_MS);
    expect(exec(ctx, 'x-real')!.stopEscalated).toBe(true);
    unsubs.forEach((u) => u());
  });

  it('a pending block that never gets a reply can be stopped and dismissed, and its late start is not revived', () => {
    const { ctx, actions, unsubs } = setup({ processManager: 'sm-own' });
    actions.execute('Get-Thing');
    const pendingId = ctx.processStates.get(processId)!.pendingCommandQueue[0];

    actions.stopExecution(pendingId);
    vi.advanceTimersByTime(STOP_ESCALATION_MS);
    expect(exec(ctx, pendingId)!.stopEscalated).toBe(true);

    actions.stopExecution(pendingId);
    const state = ctx.processStates.get(processId)!;
    expect(state.pendingCommandQueue).toEqual([]);
    expect(exec(ctx, pendingId)!.dismissed).toBe('user');
    expect(actions.pendingExecRequestCountForTest()).toBe(0);

    // The command did start after all: no second block appears, and the daemon is told to stop it.
    mockSend.mockClear();
    emit('sm:exec:started', { sessionId: 'sm-own', executionId: 'x-late', clientExecutionId: pendingId });
    emit('sm:output', { sessionId: 'sm-own', executionId: 'x-late', output: { content: 'late' } });
    emit('sm:complete', { sessionId: 'sm-own', executionId: 'x-late', exitCode: 0 });
    vi.advanceTimersByTime(20_000);

    expect(state.executions).toHaveLength(1);
    expect(state.activeExecutionIds).toEqual([]);
    expect(cancels()).toEqual([expect.objectContaining({ sessionManagerId: 'sm-own', executionId: 'x-late' })]);
    unsubs.forEach((u) => u());
  });

  it('dismissing a terminal block kills its inline PTY and retires its restore record', async () => {
    const { ctx, actions, unsubs } = setup();
    ctx.executionProcessMap.set('pty-1', processId);
    ctx.processStates.get(processId)!.executions.push({
      id: 'pty-1', command: 'htop', sessionId: 'sess-1', startTime: new Date(),
      outputs: [{ type: 'pty', command: 'htop', args: [], sessionManagerId: 'sm-own' }]
    });
    ctx.liveInlinePtys.set('pty-1', 'proc-daemon-7');
    processStore.adoptProcess('proc-daemon-7', 'sm-own', 'htop');

    actions.stopExecution('pty-1');
    expect(mockSend).toHaveBeenCalledWith('process:kill',
      expect.objectContaining({ processId: 'proc-daemon-7', sessionManagerId: 'sm-own' }));

    vi.advanceTimersByTime(STOP_ESCALATION_MS);
    actions.stopExecution('pty-1');
    expect(exec(ctx, 'pty-1')!.dismissed).toBe('user');
    emit('process:killed', { processId: 'proc-daemon-7' });
    await vi.advanceTimersByTimeAsync(0);
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: 'proc-daemon-7' });
    expect(ctx.liveInlinePtys.has('pty-1')).toBe(false);
    unsubs.forEach((u) => u());
  });

  it('Stop and Dismiss kill an inline terminal the process store never saw, by its own session manager', async () => {
    // The store does not track inline terminals. Without the block naming its manager, the kill
    // was refused unsent: Stop did nothing, and Dismiss left the PTY running in the daemon.
    const { ctx, actions, unsubs } = setup();
    ctx.executionProcessMap.set('pty-9', processId);
    ctx.processStates.get(processId)!.executions.push({
      id: 'pty-9', command: 'htop', sessionId: 'sess-1', startTime: new Date(),
      outputs: [{ type: 'pty', command: 'htop', args: [], sessionManagerId: 'sm-own' }]
    });
    ctx.liveInlinePtys.set('pty-9', 'proc-unseen');

    actions.stopExecution('pty-9');
    expect(mockSend).toHaveBeenCalledWith('process:kill',
      expect.objectContaining({ processId: 'proc-unseen', sessionManagerId: 'sm-own' }));

    mockSend.mockClear();
    vi.advanceTimersByTime(STOP_ESCALATION_MS);
    actions.stopExecution('pty-9');
    expect(exec(ctx, 'pty-9')!.dismissed).toBe('user');
    expect(mockSend).toHaveBeenCalledWith('process:kill',
      expect.objectContaining({ processId: 'proc-unseen', sessionManagerId: 'sm-own' }));
    emit('process:killed', { processId: 'proc-unseen' });
    await vi.advanceTimersByTimeAsync(0);
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: 'proc-unseen' });
    unsubs.forEach((u) => u());
  });

  it('a terminal block whose spawn was never answered is dismissable at once', () => {
    const { ctx, actions, unsubs } = setup();
    ctx.processStates.get(processId)!.executions.push({
      id: 'pty-2', command: 'vim', sessionId: 'sess-1', startTime: new Date(),
      outputs: [{ type: 'pty', command: 'vim', args: [], sessionManagerId: 'sm-own' }]
    });

    actions.stopExecution('pty-2');
    expect(exec(ctx, 'pty-2')!.stopEscalated).toBe(true);
    actions.stopExecution('pty-2');
    expect(exec(ctx, 'pty-2')!.dismissed).toBe('user');
    expect(actions.isDismissed('pty-2')).toBe(true);
    unsubs.forEach((u) => u());
  });

  it('a page-run block is stopped by its registered local stopper', () => {
    const { ctx, actions, unsubs } = setup();
    ctx.processStates.get(processId)!.executions.push({
      id: 'ai-1', command: '/explain x', sessionId: 'sess-1', startTime: new Date(),
      outputs: [{ type: 'ai-response', content: '', done: false }]
    });
    const stop = vi.fn();
    actions.registerLocalStop('ai-1', stop);

    actions.stopExecution('ai-1');
    expect(stop).toHaveBeenCalledTimes(1);
    expect(cancels()).toEqual([]);
    unsubs.forEach((u) => u());
  });

  it('Stop all stops every running and queued command, then dismisses what the server did not settle', () => {
    const { ctx, actions, unsubs } = setup({ processManager: 'sm-own' });
    running(ctx, 'x-1');
    actions.execute('second');
    const pendingId = ctx.processStates.get(processId)!.pendingCommandQueue[0];
    // An id still counted as running whose block was cleared while it ran.
    ctx.processStates.get(processId)!.activeExecutionIds.push('x-orphan');

    actions.stopAllExecutions(processId);
    expect(cancels().map((c) => c.executionId).sort()).toEqual(['x-1', 'x-orphan']);
    expect(exec(ctx, 'x-1')!.stopRequested).toBe(true);
    expect(exec(ctx, pendingId)!.stopRequested).toBe(true);
    expect(ctx.processStates.get(processId)!.activeExecutionIds).not.toContain('x-orphan');

    vi.advanceTimersByTime(STOP_ESCALATION_MS);
    actions.stopAllExecutions(processId);

    const state = ctx.processStates.get(processId)!;
    expect(state.activeExecutionIds).toEqual([]);
    expect(state.pendingCommandQueue).toEqual([]);
    expect(state.executions.every((e) => e.dismissed === 'user' && e.endTime)).toBe(true);
    unsubs.forEach((u) => u());
  });

  it('Ctrl+C stops the newest running block with the same escalation, but never dismisses', () => {
    const { ctx, actions, unsubs } = setup();
    running(ctx, 'x-1');

    actions.cancel();
    vi.advanceTimersByTime(STOP_ESCALATION_MS);
    expect(exec(ctx, 'x-1')!.stopEscalated).toBe(true);

    actions.cancel();
    expect(exec(ctx, 'x-1')!.endTime).toBeUndefined();
    unsubs.forEach((u) => u());
  });

  it('Ctrl+C before the daemon has started the command stops it the moment it is named', () => {
    const { ctx, actions, unsubs } = setup({ processManager: 'sm-own' });
    actions.execute('Start-Sleep 60');
    const pendingId = ctx.processStates.get(processId)!.pendingCommandQueue[0];
    expect(ctx.processStates.get(processId)!.activeExecutionIds).toEqual([]);

    expect(actions.cancel()).toBe(true);
    expect(exec(ctx, pendingId)!.stopRequested).toBe(true);
    expect(cancels()).toEqual([]);

    emit('sm:exec:started', { sessionId: 'sm-own', executionId: 'x-real', clientExecutionId: pendingId });
    expect(cancels()).toEqual([expect.objectContaining({ sessionManagerId: 'sm-own', executionId: 'x-real' })]);
    unsubs.forEach((u) => u());
  });

  it('Ctrl+C with nothing to stop is not taken, a stale pending id included, so it can copy', () => {
    const { ctx, actions, unsubs } = setup({ processManager: 'sm-own' });
    expect(actions.cancel()).toBe(false);
    ctx.processStates.get(processId)!.pendingCommandQueue.push('pending-with-no-block');
    expect(actions.cancel()).toBe(false);
    expect(cancels()).toEqual([]);
    unsubs.forEach((u) => u());
  });

  /** The daemon's answer is used when it comes — and only then; the tests above never answer. */
  async function answer(state: string, extra: Record<string, unknown> = {}) {
    const { correlationId, executionId } = cancels()[0];
    emit('sm:cancel:result', { correlationId, executionId, cancelled: state !== 'idle', state, ...extra });
    await Promise.resolve();
    await Promise.resolve();
  }

  it('a not-found cancel settles the block at once: nothing on the server will ever complete it', async () => {
    const { ctx, actions, unsubs } = setup();
    running(ctx, 'x-1');
    actions.stopExecution('x-1');
    await answer('not-found');

    expect(exec(ctx, 'x-1')!.endTime).toBeInstanceOf(Date);
    expect(exec(ctx, 'x-1')!.dismissed).toBe('not-found');
    expect(ctx.processStates.get(processId)!.activeExecutionIds).toEqual([]);
    unsubs.forEach((u) => u());
  });

  it('a completed cancel settles the block with the exit code it finished with', async () => {
    const { ctx, actions, unsubs } = setup();
    running(ctx, 'x-1');
    actions.stopExecution('x-1');
    await answer('completed', { exitCode: 3 });

    expect(exec(ctx, 'x-1')!.endTime).toBeInstanceOf(Date);
    expect(exec(ctx, 'x-1')!.exitCode).toBe(3);
    expect(exec(ctx, 'x-1')!.dismissed).toBeUndefined();
    expect(ctx.processStates.get(processId)!.activeExecutionIds).toEqual([]);
    unsubs.forEach((u) => u());
  });

  it('an idle cancel offers Dismiss at once; a running one waits for its completion', async () => {
    const { ctx, actions, unsubs } = setup();
    running(ctx, 'x-idle');
    actions.stopExecution('x-idle');
    await answer('idle');
    expect(exec(ctx, 'x-idle')!.stopEscalated).toBe(true);

    mockSend.mockClear();
    running(ctx, 'x-run');
    actions.stopExecution('x-run');
    await answer('running');
    expect(exec(ctx, 'x-run')!.stopEscalated).toBeFalsy();
    expect(exec(ctx, 'x-run')!.endTime).toBeUndefined();
    unsubs.forEach((u) => u());
  });

  it('sm:complete tells a cancel that stopped from one the command ignored', () => {
    const { ctx, actions, unsubs } = setup();
    running(ctx, 'x-stopped');
    running(ctx, 'x-stuck');
    actions.stopExecution('x-stopped');
    actions.stopExecution('x-stuck');

    emit('sm:complete', { sessionId: 'sm-own', executionId: 'x-stopped', exitCode: -1, cancelled: true });
    emit('sm:complete', { sessionId: 'sm-own', executionId: 'x-stuck', exitCode: -1, cancelled: true, abandoned: true });

    expect(exec(ctx, 'x-stopped')).toMatchObject({ cancelled: true, exitCode: -1 });
    expect(exec(ctx, 'x-stopped')!.abandoned).toBeFalsy();
    expect(exec(ctx, 'x-stuck')).toMatchObject({ abandoned: true, exitCode: -1 });
    unsubs.forEach((u) => u());
  });
});

/**
 * `routePty`: the PTY routing that used to be a `pty:resolveCommand` round trip before every
 * submit is decided inside the `sm:exec` request. A PowerShell command is one request; a command
 * that needs a terminal comes back as `sm:exec:routed` and is spawned through the submit's handler,
 * in place of the pending block it was given.
 */
describe('sm:exec with PTY routing', () => {
  const processId = 'proc-route';
  const desktopId = 'desktop-route';
  const target = { desktopId, processId };

  function setup() {
    handlers.clear();
    mockSend.mockClear();
    const desktop: Desktop = {
      id: desktopId,
      name: 'Test',
      processes: [{
        id: processId,
        sessionId: 'sess-1',
        sessionManagerId: 'sm-1',
        type: 'powershell',
        name: 'PS',
        command: 'pwsh',
        state: 'running',
        source: { kind: 'local' },
        startedAt: new Date().toISOString()
      }],
      foregroundProcessId: processId,
      outputStream: [],
      createdAt: new Date().toISOString()
    };
    const ctx = createMockContext();
    ctx.setDesktops([desktop]);
    ctx.processStates.set(processId, createDefaultTabState());
    ctx.getForegroundProcessId = () => processId;
    ctx.getActiveDesktop = () => desktop;
    const actions = createExecutionActions(ctx);
    subscribed(actions.subscribeTerminalEvents());
    // What Terminal.svelte's ptyRouteFor does: open an inline terminal on the captured tab.
    const spawned: Array<string | null> = [];
    const routeFor = (command: string) => vi.fn((resolved: string | null) => {
      spawned.push(resolved);
      const [executable, ...args] = (resolved ?? command).split(' ');
      return actions.createPtyExecutionOn(target, command, { command: executable, args });
    });
    return { ctx, actions, routeFor, spawned };
  }

  const sentExec = () => mockSend.mock.calls.filter((c: unknown[]) => c[0] === 'sm:exec').map((c) => c[1]);
  const state = (ctx: ReturnType<typeof createMockContext>) => ctx.processStates.get(processId)!;

  it('a PowerShell command is ONE request — no pty:resolveCommand, and it starts as before', () => {
    const { ctx, actions, routeFor } = setup();
    const onRoute = routeFor('Write-Output 1');

    expect(actions.executeOn(target, 'Write-Output 1', false, undefined, onRoute)).toBe(true);

    expect(mockSend.mock.calls.map((c: unknown[]) => c[0])).toEqual(['sm:exec']);
    expect(mockSend).not.toHaveBeenCalledWith('pty:resolveCommand', expect.anything());
    const [request] = sentExec();
    expect(request).toMatchObject({ sessionManagerId: 'sm-1', command: 'Write-Output 1', routePty: true });

    emit('sm:exec:started', { sessionId: 'sm-1', executionId: 'ex-1', clientExecutionId: request.executionId });

    expect(onRoute).not.toHaveBeenCalled();
    expect(state(ctx).executions.map((e) => e.id)).toEqual(['ex-1']);
    expect(actions.ptyRouteHandlerCountForTest()).toBe(0);
  });

  describe('a launch right after a failed cd (sm:exec:confirm)', () => {
    function asked() {
      const env = setup();
      env.actions.executeOn(target, 'htop', false, undefined, env.routeFor('htop'));
      const pendingId = sentExec()[0].executionId;
      emit('sm:exec:confirm', { sessionId: 'sm-1', route: 'confirm', reason: 'after-failed-cd', verb: 'cd', cwd: '/home/dev', clientExecutionId: pendingId });
      return { ...env, pendingId };
    }

    it('asks, and Start sends the same command confirmed, which then spawns', () => {
      const { actions, spawned, pendingId } = asked();
      expect(launchConfirms.of('sm-1')).toMatchObject({ executionId: pendingId, program: 'htop', cwd: '/home/dev' });
      expect(spawned).toEqual([]);

      expect(actions.confirmLaunch(pendingId)).toBe(true);
      expect(launchConfirms.of('sm-1')).toBeUndefined();
      expect(sentExec()).toHaveLength(2);
      expect(sentExec()[1]).toMatchObject({ executionId: pendingId, command: 'htop', sessionManagerId: 'sm-1', routePty: true, launchConfirmed: true });
      emit('sm:exec:routed', { sessionId: 'sm-1', route: 'pty', resolvedCommand: null, clientExecutionId: pendingId });
      expect(spawned).toEqual([null]);
    });

    it.each(['cancel', 'stop'] as const)('%s starts nothing and leaves nothing behind', (how) => {
      const { ctx, actions, spawned, pendingId } = asked();
      if (how === 'cancel') actions.cancelLaunch(pendingId);
      else actions.stopExecution(pendingId);
      expect(launchConfirms.of('sm-1')).toBeUndefined();
      expect(state(ctx).executions).toEqual([]);
      expect(state(ctx).pendingCommandQueue).toEqual([]);
      expect(actions.pendingExecRequestCountForTest()).toBe(0);
      expect(actions.ptyRouteHandlerCountForTest()).toBe(0);
      expect(sentExec()).toHaveLength(1);
      expect(spawned).toEqual([]);
    });
  });

  describe('answered only after the link had dropped and come back', () => {
    function dropped() {
      const env = setup();
      env.actions.executeOn(target, 'htop', false, undefined, env.routeFor('htop'));
      const pendingId = sentExec()[0].executionId;
      env.actions.settleUnanswered();
      expect(state(env.ctx).executions[0].endTime).toBeDefined();
      return { ...env, pendingId };
    }

    it('a command that needs a terminal gets it, in its block\'s place', () => {
      const { ctx, actions, spawned, pendingId } = dropped();
      emit('sm:exec:routed', { sessionId: 'sm-1', route: 'pty', resolvedCommand: null, clientExecutionId: pendingId });
      expect(spawned).toEqual([null]);
      expect(state(ctx).executions).toHaveLength(1);
      expect(state(ctx).executions[0].outputs).toEqual([expect.objectContaining({ type: 'pty', command: 'htop' })]);
      expect(actions.pendingExecRequestCountForTest()).toBe(0);
      expect(actions.ptyRouteHandlerCountForTest()).toBe(0);
    });

    it.each(['start', 'cancel'] as const)('a launch asked about first is still asked about (%s)', (how) => {
      const { ctx, actions, spawned, pendingId } = dropped();
      emit('sm:exec:confirm', { sessionId: 'sm-1', route: 'confirm', reason: 'after-failed-cd', verb: 'cd', cwd: '/home/dev', clientExecutionId: pendingId });
      expect(launchConfirms.of('sm-1')).toMatchObject({ executionId: pendingId });
      if (how === 'cancel') {
        actions.cancelLaunch(pendingId);
        expect(state(ctx).executions).toEqual([]);
      } else {
        expect(actions.confirmLaunch(pendingId)).toBe(true);
        emit('sm:exec:routed', { sessionId: 'sm-1', route: 'pty', resolvedCommand: null, clientExecutionId: pendingId });
        expect(spawned).toEqual([null]);
        expect(state(ctx).executions).toHaveLength(1);
      }
      expect(actions.pendingExecRequestCountForTest()).toBe(0);
    });

    it('a second drop says it once, and clearing the block forgets the request', () => {
      const { ctx, actions } = dropped();
      const said = state(ctx).executions[0].outputs.length;
      actions.settleUnanswered();
      expect(state(ctx).executions[0].outputs).toHaveLength(said);
      actions.clear();
      expect(actions.pendingExecRequestCountForTest()).toBe(0);
    });
  });

  it('a routed command replaces its pending block with the terminal the handler spawns', () => {
    const { ctx, actions, routeFor, spawned } = setup();
    const onRoute = routeFor('htop');
    actions.executeOn(target, 'htop', false, undefined, onRoute);
    const pendingId = sentExec()[0].executionId;

    emit('sm:exec:routed', { sessionId: 'sm-1', route: 'pty', resolvedCommand: null, clientExecutionId: pendingId, correlationId: 'c1' });

    expect(spawned).toEqual([null]);
    const s = state(ctx);
    expect(s.executions).toHaveLength(1);
    expect(s.executions[0].id).not.toBe(pendingId);
    expect(s.executions[0].command).toBe('htop');
    expect(s.executions[0].outputs).toEqual([expect.objectContaining({ type: 'pty', command: 'htop', args: [] })]);
    expect(s.pendingCommandQueue).toEqual([]);
    expect(s.activeExecutionIds).toEqual([]);
    expect(ctx.executionProcessMap.has(pendingId)).toBe(false);
    expect(ctx.executionProcessMap.get(s.executions[0].id)).toBe(processId);
    expect(actions.pendingExecRequestCountForTest()).toBe(0);
    expect(actions.ptyRouteHandlerCountForTest()).toBe(0);
  });

  it.each([false, true])('the terminal keeps when its command was submitted, however long the route took (cleared: %s)', (cleared) => {
    vi.useFakeTimers();
    try {
      const { ctx, actions, routeFor } = setup();
      const submitted = Date.now();
      actions.executeOn(target, 'htop', false, undefined, routeFor('htop'));
      const pendingId = sentExec()[0].executionId;
      if (cleared) actions.clear();
      vi.advanceTimersByTime(5_000);
      emit('sm:exec:routed', { route: 'pty', resolvedCommand: null, clientExecutionId: pendingId });
      expect(state(ctx).executions[0].submittedAt?.getTime()).toBe(submitted);
    } finally {
      vi.useRealTimers();
    }
  });

  it('the terminal keeps the submit time its target carries, not when the line was sent', () => {
    const { ctx, actions, routeFor } = setup();
    const submittedAt = Date.now() - 5_000;
    actions.executeOn({ ...target, submittedAt }, 'htop', false, undefined, routeFor('htop'));
    emit('sm:exec:routed', { route: 'pty', resolvedCommand: null, clientExecutionId: sentExec()[0].executionId });
    expect(state(ctx).executions[0].submittedAt?.getTime()).toBe(submittedAt);
  });

  it('spawns what an alias resolves to, labelled with what was typed', () => {
    const { ctx, actions, routeFor, spawned } = setup();
    actions.executeOn(target, 'lg', false, undefined, routeFor('lg'));
    const pendingId = sentExec()[0].executionId;

    emit('sm:exec:routed', { route: 'pty', resolvedCommand: 'lazygit --debug', clientExecutionId: pendingId });

    expect(spawned).toEqual(['lazygit --debug']);
    expect(state(ctx).executions[0]).toMatchObject({ command: 'lg' });
    expect(state(ctx).executions[0].outputs[0]).toMatchObject({ type: 'pty', command: 'lazygit', args: ['--debug'] });
  });

  it('keeps the terminal where the pending block stood, ahead of commands typed after it', () => {
    const { ctx, actions, routeFor } = setup();
    actions.executeOn(target, 'htop', false, undefined, routeFor('htop'));
    actions.executeOn(target, 'Get-Date', false, undefined, routeFor('Get-Date'));
    const [htop, getDate] = sentExec().map((r) => r.executionId);

    emit('sm:exec:routed', { route: 'pty', resolvedCommand: null, clientExecutionId: htop });

    expect(state(ctx).executions.map((e) => e.command)).toEqual(['htop', 'Get-Date']);
    expect(state(ctx).executions[1].id).toBe(getDate);
    expect(state(ctx).pendingCommandQueue).toEqual([getDate]);
  });

  it('never spawns for a pending block the user dismissed', () => {
    const { ctx, actions, routeFor } = setup();
    const onRoute = routeFor('htop');
    actions.executeOn(target, 'htop', false, undefined, onRoute);
    const pendingId = sentExec()[0].executionId;
    actions.dismissExecution(pendingId);

    emit('sm:exec:routed', { route: 'pty', resolvedCommand: null, clientExecutionId: pendingId });

    expect(onRoute).not.toHaveBeenCalled();
    expect(state(ctx).executions.every((e) => !e.outputs.some((o) => o.type === 'pty'))).toBe(true);
    expect(actions.ptyRouteHandlerCountForTest()).toBe(0);
  });

  it('never spawns for a pending block the user stopped; the block ends as stopped', () => {
    const { ctx, actions, routeFor } = setup();
    const onRoute = routeFor('htop');
    actions.executeOn(target, 'htop', false, undefined, onRoute);
    const pendingId = sentExec()[0].executionId;
    actions.stopExecution(pendingId);

    emit('sm:exec:routed', { route: 'pty', resolvedCommand: null, clientExecutionId: pendingId });

    expect(onRoute).not.toHaveBeenCalled();
    const [block] = state(ctx).executions;
    expect(block).toMatchObject({ id: pendingId, stopRequested: true });
    expect(block.endTime).toBeDefined();
    expect(state(ctx).pendingCommandQueue).toEqual([]);
  });

  it('a resend after the daemon forgot the session manager still asks for the route', async () => {
    const { ctx, actions, routeFor } = setup();
    ctx.rebindProcess = vi.fn(async () => 'sm-new');
    actions.executeOn(target, 'htop', false, undefined, routeFor('htop'));
    const pendingId = sentExec()[0].executionId;
    mockSend.mockClear();

    emit('sm:exec:error', { sessionId: 'sm-1', executionId: pendingId, error: 'Session manager not found', code: 'session-manager-gone' });
    await Promise.resolve(); await Promise.resolve();

    expect(sentExec()).toEqual([{ sessionManagerId: 'sm-new', command: 'htop', bashMode: false, executionId: pendingId, routePty: true }]);
    // ...and its route is still answered by the same handler.
    emit('sm:exec:routed', { route: 'pty', resolvedCommand: null, clientExecutionId: pendingId });
    expect(state(ctx).executions[0].outputs[0]).toMatchObject({ type: 'pty', command: 'htop' });
  });

  it('an exec error settles the route handler with the block', () => {
    const { actions, routeFor } = setup();
    actions.executeOn(target, 'htop', false, undefined, routeFor('htop'));
    const pendingId = sentExec()[0].executionId;

    emit('sm:exec:error', { sessionId: 'sm-1', executionId: pendingId, error: 'The session is busy running a command' });

    expect(actions.ptyRouteHandlerCountForTest()).toBe(0);
    expect(actions.pendingExecRequestCountForTest()).toBe(0);
  });

  it('without a route handler the request is the plain exec it always was', () => {
    const { actions } = setup();
    actions.executeOn(target, 'htop', false);
    expect(sentExec()[0]).not.toHaveProperty('routePty');
  });

  it('consumes the submit mark on a route, so the next start is timed from its own keypress', () => {
    const { actions, routeFor } = setup();
    setPerfEnabled(true);
    perfReset();
    // A frozen clock: the verdict is WHICH mark the start is timed from (htop's, 10s back, or its
    // own), never how long the real calls took — so the duration is exact, not "under 10s".
    const now = vi.spyOn(performance, 'now').mockReturnValue(1_000_000);
    try {
      actions.executeOn(target, 'htop', false, performance.now() - 10_000, routeFor('htop'));
      actions.executeOn(target, 'Get-Date', false, performance.now(), routeFor('Get-Date'));
      const [htop, getDate] = sentExec().map((r) => r.executionId);

      emit('sm:exec:routed', { route: 'pty', resolvedCommand: null, clientExecutionId: htop });
      emit('sm:exec:started', { sessionId: 'sm-1', executionId: 'ex-date', clientExecutionId: getDate });

      expect(perfEvents('fe.cmd.routed')).toHaveLength(1);
      const [started] = perfEvents('fe.cmd.started');
      expect(started.durationMs).toBe(0);
    } finally {
      now.mockRestore();
      perfReset();
      setPerfEnabled(false);
    }
  });
});
