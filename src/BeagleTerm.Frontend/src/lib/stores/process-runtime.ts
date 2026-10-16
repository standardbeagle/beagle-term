/**
 * The per-process runtime bookkeeping the desktop store keeps beside its rendered state — and the
 * ONE way that bookkeeping is retired.
 *
 * An execution block is more than its row in a process's transcript. While it lives, the page
 * also holds: the route from its execution id to its process (`executionToProcess`), the server
 * process its inline terminal runs (`liveInlinePtySessions`), a PTY spawn still in flight, an
 * `sm:exec` retry request, frames held for it before it was named, and restore's note that it
 * put the block there. Each of those had its own owner, and every act that removes blocks —
 * clear, `cls`, closing a process, shutting a desktop down, a re-initialize — cleared a
 * DIFFERENT subset of them. What was left behind routed output to blocks that no longer existed,
 * cancelled ids the daemon never heard of, and bound late spawns to nothing on screen.
 *
 * The two maps every module reads live here. Everything else stays with the module that owns it
 * and registers a retire hook, so `retireExecution` / `retireProcess` are complete by
 * construction: a new piece of per-execution state joins by registering, not by every remover
 * remembering it.
 *
 * Retiring forgets; it never ends anything. Killing an inline PTY is a separate, deliberate act
 * (`endInlinePty`) taken BEFORE retiring, by the paths that mean it — a process is server-owned
 * and outlives the page by design.
 */
import { SvelteMap } from 'svelte/reactivity';

export type RetireHook = (id: string) => void;

export function createProcessRuntime() {
  /** Execution id → the process whose transcript it is in. Routes every sm:* frame. */
  const executionToProcess = new Map<string, string>();
  /**
   * Inline PTYs still running, execution id → server process id. Reactive (SvelteMap) because
   * each Terminal reads it to hand a remounting block its `attachSessionId`, which is what makes a
   * tab switch re-attach instead of respawning.
   */
  const liveInlinePtySessions = new SvelteMap<string, string>();

  const executionHooks = new Set<RetireHook>();
  const processHooks = new Set<RetireHook>();

  function register(set: Set<RetireHook>, hook: RetireHook): () => void {
    set.add(hook);
    return () => { set.delete(hook); };
  }

  /** Every execution id routed to `processId`. */
  function executionsOf(processId: string): string[] {
    const ids: string[] = [];
    for (const [executionId, owner] of executionToProcess) if (owner === processId) ids.push(executionId);
    return ids;
  }

  /** Forgets everything the page holds for one execution. Never kills its process. */
  function retireExecution(executionId: string) {
    executionToProcess.delete(executionId);
    liveInlinePtySessions.delete(executionId);
    for (const hook of [...executionHooks]) hook(executionId);
  }

  /**
   * Forgets everything the page holds for a process's executions — those routed to it, plus
   * `executionIds` (its transcript's blocks, which need not all be routed) — and whatever the
   * process itself was keyed under.
   */
  function retireProcess(processId: string, executionIds: Iterable<string> = []) {
    const ids = new Set([...executionsOf(processId), ...executionIds]);
    for (const id of ids) retireExecution(id);
    for (const hook of [...processHooks]) hook(processId);
  }

  return {
    processOf: (executionId: string) => executionToProcess.get(executionId),
    bind: (executionId: string, processId: string) => { executionToProcess.set(executionId, processId); },
    /** The execution finished; its block stays. Only its route goes. */
    unbind: (executionId: string) => { executionToProcess.delete(executionId); },
    executionsOf,

    liveSession: (executionId: string) => liveInlinePtySessions.get(executionId),
    setLiveSession: (executionId: string, sessionId: string) => { liveInlinePtySessions.set(executionId, sessionId); },
    takeLiveSession(executionId: string): string | undefined {
      const sessionId = liveInlinePtySessions.get(executionId);
      if (sessionId !== undefined) liveInlinePtySessions.delete(executionId);
      return sessionId;
    },
    /** True while some block still holds `sessionId` as its live terminal. */
    isLiveSession: (sessionId: string) => [...liveInlinePtySessions.values()].includes(sessionId),
    /** The session went (exited, killed, record retired): no block holds it any more. */
    dropLiveSession(sessionId: string) {
      for (const [executionId, live] of liveInlinePtySessions) {
        if (live === sessionId) liveInlinePtySessions.delete(executionId);
      }
    },

    onRetireExecution: (hook: RetireHook) => register(executionHooks, hook),
    onRetireProcess: (hook: RetireHook) => register(processHooks, hook),
    retireExecution,
    retireProcess,

    /** A re-initialize: nothing from before survives. Hooks stay registered (their owners do). */
    reset() {
      executionToProcess.clear();
      liveInlinePtySessions.clear();
    }
  };
}

export type ProcessRuntime = ReturnType<typeof createProcessRuntime>;
