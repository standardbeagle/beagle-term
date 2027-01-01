/**
 * Stop / Dismiss: every running execution block can be ended by the user.
 *
 * Split out of `execution-actions.svelte.ts` (`.claude/rules/god-objects.md`): this owns what a
 * Stop is waiting on — escalation timers, the pending ids whose cancel waits for the daemon to name
 * them, the ids the user dismissed — and reads and writes execution state only through
 * `DesktopContext`. The execution pipeline consults it (`isDismissed`, `onStarted`, `onSettled`)
 * and it hands back what the pipeline owns through `deps.forget`.
 *
 * The request is `sm:cancel { sessionManagerId, executionId }`, addressed to the block's OWN
 * session manager, and answered `sm:cancel:result { cancelled, executionId, state, exitCode? }`
 * (or `sm:cancel:error`) with the request's ids echoed. The reply is USED when it comes —
 * `not-found` and `completed` settle the block at once, `idle` offers Dismiss at once, `queued` and
 * `running` wait for the `sm:complete` that follows — but nothing WAITS on it: a cancel that is
 * lost, refused or never answered escalates the block's control to Dismiss after
 * {@link STOP_ESCALATION_MS}; a refusal or a dropped link escalates at once; a block with no
 * reachable session manager (or a terminal whose spawn was never answered) is dismissable at once.
 * Dismiss ends the block here, and whatever still arrives for it is dropped.
 */
import { launchConfirms } from './launch-confirm.svelte';
import { flushSync } from 'svelte';
import { tryRequest } from '$lib/stores/rpc';
import { processStore } from '$lib/stores/process.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { stopControlFor } from '$lib/utils/execution-stop';
import type { Execution } from '$lib/types';
import type { DesktopContext } from './desktop-shared';
import { endExecution, inlinePtyProcessOf } from './desktop-shared';

/**
 * How long a Stop waits for the server to settle a block before the block offers Dismiss. A
 * budget on the user's patience, not on the server: nothing here depends on any particular reply
 * to `sm:cancel` arriving, so a cancel that is lost, refused or never answered still leaves the
 * user a way out.
 */
export const STOP_ESCALATION_MS = 5_000;

/** Dismissed execution ids remembered so late frames for them are dropped. Bounded. */
const MAX_DISMISSED = 512;

/** `sm:cancel:result` — see {@link applyCancelReply}. An older backend's `sm:cancelled` has no state. */
interface CancelReply {
  cancelled?: boolean;
  executionId?: string;
  state?: 'queued' | 'running' | 'completed' | 'not-found' | 'idle';
  exitCode?: number;
}

export interface ExecutionStopDeps {
  /**
   * The page gives up on an execution: drop everything the pipeline holds for it — its retry
   * request, frames held for it before it was named, the inline PTY it runs (killed, record
   * retired).
   */
  forget(executionId: string): void;
  /** Stop on a launch the bar is still asking about: nothing was started, so it is that question's Cancel. */
  cancelLaunch(executionId: string): void;
}

export function createExecutionStops(ctx: DesktopContext, deps: ExecutionStopDeps) {

  /**
   * Execution ids — pending and server-assigned alike — the user dismissed. Anything that still
   * arrives for one (its `sm:exec:started`, output, completion) is dropped rather than reviving a
   * block the user ended or crashing on a block that is gone. Insertion-ordered and bounded.
   */
  const dismissed = new Set<string>();
  /**
   * Pending ids whose Stop is waiting for the daemon to name them: `sm:cancel` addresses an
   * execution by the id the daemon assigned (`sm.exec` does not take ours), so a command that has
   * not been answered yet is cancelled the moment `sm:exec:started` names it.
   */
  const stopOnStart = new Set<string>();
  /** A pending id that `sm:exec:started` renamed while its Stop was in flight → its real id. */
  const renamedWhileStopping = new Map<string, string>();
  const escalationTimers = new Map<string, ReturnType<typeof setTimeout>>();
  /**
   * Blocks the page itself runs, ended by local means rather than `sm:cancel`.
   */
  const localStoppers = new Map<string, () => void>();

  function locateExecution(executionId: string): { processId: string; execution: Execution } | undefined {
    const mapped = ctx.getExecutionProcess(executionId);
    if (mapped) {
      const execution = ctx.getProcessState(mapped)?.executions.find((e) => e.id === executionId);
      if (execution) return { processId: mapped, execution };
    }
    for (const [processId, state] of ctx.processStateEntries()) {
      const execution = state.executions.find((e) => e.id === executionId);
      if (execution) return { processId, execution };
    }
    return undefined;
  }

  function processSessionManagerId(processId: string): string | undefined {
    return ctx.getDesktops().flatMap((d) => d.processes).find((p) => p.id === processId)?.sessionManagerId;
  }

  /** The session manager an inline terminal block's process lives in: its own record first. */
  function inlinePtySessionManagerId(processId: string, execution: Execution): string | undefined {
    const pty = execution.outputs.find((o) => o.type === 'pty');
    return (pty && pty.type === 'pty' ? pty.sessionManagerId : undefined)
      ?? execution.sessionManagerId
      ?? processSessionManagerId(processId);
  }

  /**
   * No session manager the server could act for: none at all, one this page no longer knows, or
   * one whose link is down. A cancel sent there cannot be confirmed, so Stop goes straight to
   * Dismiss instead of making the user wait out the escalation for nothing.
   */
  function sessionManagerUnreachable(sessionManagerId: string | undefined): boolean {
    if (!sessionManagerId) return true;
    const sm = sessionManagerStore.getSessionManager(sessionManagerId);
    return !sm || sm.state === 'disconnected' || sm.state === 'failed';
  }

  function markDismissed(executionId: string) {
    dismissed.add(executionId);
    deps.forget(executionId);
    if (dismissed.size > MAX_DISMISSED) {
      const oldest = dismissed.values().next().value;
      if (oldest !== undefined) dismissed.delete(oldest);
    }
  }

  function clearEscalation(executionId: string) {
    const timer = escalationTimers.get(executionId);
    if (timer !== undefined) clearTimeout(timer);
    escalationTimers.delete(executionId);
  }

  function armEscalation(executionId: string) {
    clearEscalation(executionId);
    escalationTimers.set(executionId, setTimeout(() => {
      escalationTimers.delete(executionId);
      escalateStop(executionId);
    }, STOP_ESCALATION_MS));
  }

  /** The Stop was not confirmed (or cannot be): the block's control becomes Dismiss. */
  function escalateStop(executionId: string) {
    const id = renamedWhileStopping.get(executionId) ?? executionId;
    renamedWhileStopping.delete(executionId);
    clearEscalation(executionId);
    clearEscalation(id);
    const found = locateExecution(id);
    if (!found || found.execution.endTime || found.execution.stopEscalated) return;
    ctx.updateProcessState(found.processId, (s) => {
      const e = s.executions.find((x) => x.id === id);
      if (e && !e.endTime) e.stopEscalated = true;
    });
    // From a timer or a reply callback: paint now (flush-sync rule).
    flushSync();
  }

  /**
   * Asks the daemon to cancel one execution, by its own id, on its own session manager — never
   * the active one. Correlated, so its answer settles what it can (see {@link applyCancelReply}),
   * and a refusal (`sm:cancel:error` / `sm:error` echoing our id) or a dropped link escalates at
   * once. Silence is NOT a failure here — an older backend answers with an id-less `sm:cancelled`
   * — and the escalation timer owns that case.
   */
  function sendCancel(sessionManagerId: string, executionId: string, escalateId?: string) {
    void tryRequest<CancelReply>('sm:cancel', { sessionManagerId, executionId }, {
      resultTypes: ['sm:cancel:result', 'sm:cancelled'],
      errorTypes: ['sm:cancel:error', 'sm:error'],
      timeoutMs: STOP_ESCALATION_MS
    }).then((outcome) => {
      if (!escalateId) return;
      if (outcome.ok) {
        applyCancelReply(escalateId, outcome.value);
        return;
      }
      if (outcome.error.code === 'timeout') return;
      escalateStop(escalateId);
    });
  }

  /**
   * What the daemon said about the execution it was asked to cancel:
   *   not-found  it does not know the execution (or the manager is gone): nothing will ever
   *              complete it, so it is settled here, now.
   *   completed  it had already finished: settled with its exit code (its `sm:complete` may have
   *              crossed the cancel, or been lost).
   *   idle       nothing was running for it — yet the block thinks it is: Dismiss is offered now.
   *   queued / running  the `sm:complete` that settles it follows (queued: already sent).
   */
  function applyCancelReply(executionId: string, reply: CancelReply) {
    const id = renamedWhileStopping.get(executionId) ?? executionId;
    switch (reply?.state) {
      case 'not-found':
        dismissExecution(id, undefined, 'not-found');
        return;
      case 'completed':
        settleCompleted(id, typeof reply.exitCode === 'number' ? reply.exitCode : undefined);
        return;
      case 'idle':
        escalateStop(id);
        return;
      default:
        return;
    }
  }

  /** The daemon says it already finished: end the block as finished, not as dismissed. */
  function settleCompleted(executionId: string, exitCode: number | undefined) {
    const found = locateExecution(executionId);
    if (!found || found.execution.endTime) return;
    clearEscalation(executionId);
    stopOnStart.delete(executionId);
    ctx.updateProcessState(found.processId, (s) => {
      s.activeExecutionIds = s.activeExecutionIds.filter((x) => x !== executionId);
      s.pendingCommandQueue = s.pendingCommandQueue.filter((x) => x !== executionId);
      const e = s.executions.find((x) => x.id === executionId);
      if (e && !e.endTime) endExecution(e, { exit: exitCode, reason: 'complete' });
    });
    // A reply callback: paint now (flush-sync rule).
    flushSync();
  }

  /**
   * The user stopped a command that no host is running or will run: it was refused unrun, and was waiting to be sent
   * again. It ends here as cancelled. Answers whether it did; false when no Stop was asked for.
   */
  function settleStoppedUnsent(executionId: string): boolean {
    const found = locateExecution(executionId);
    if (!found?.execution.stopRequested || found.execution.endTime) return false;
    onSettled(executionId);
    deps.forget(executionId);
    ctx.updateProcessState(found.processId, (s) => {
      s.pendingCommandQueue = s.pendingCommandQueue.filter((x) => x !== executionId);
      const e = s.executions.find((x) => x.id === executionId);
      if (!e) return;
      e.cancelled = true;
      endExecution(e, { reason: 'stopped' });
    });
    ctx.deleteExecutionProcess(executionId);
    // A reply callback: paint now (flush-sync rule).
    flushSync();
    return true;
  }

  /** Marks the block stopping and sends whatever can stop it. Never ends the block itself. */
  function requestStop(processId: string, execution: Execution) {
    const id = execution.id;
    if (launchConfirms.has(id)) {
      deps.cancelLaunch(id);
      return;
    }
    ctx.updateProcessState(processId, (s) => {
      const e = s.executions.find((x) => x.id === id);
      if (e) e.stopRequested = true;
    });
    armEscalation(id);

    let unreachable = false;
    const local = localStoppers.get(id);
    if (local) {
      local();
    } else if (execution.outputs.some((o) => o.type === 'pty')) {
      // A terminal block: stopping it is ending its process. One whose spawn was never answered
      // has nothing on the server to stop, so it is dismissable at once.
      // The live binding, else the block's own record: a restored block not yet on screen has no
      // live binding, and Stop used to go straight to Dismiss for it with nothing sent — the agent
      // ran on in the daemon behind a block that said "Stopped" (inlinePtyProcessOf).
      const live = inlinePtyProcessOf(ctx, execution);
      if (live) {
        // Named by the block's own session manager. The process store does not track inline
        // terminals, and an unknown process with no manager to address is refused without a
        // word — so Stop sent nothing, the block waited out the escalation, and Dismiss then
        // "ended" it in the page while the terminal ran on in the daemon with nothing pointing
        // at it. A kill that still cannot be sent goes straight to Dismiss.
        void processStore.killProcess(live, { sessionManagerId: inlinePtySessionManagerId(processId, execution) })
          .then((outcome) => { if (!outcome.ok) escalateStop(id); });
      } else if (!ctx.hasPendingInlineSpawn?.(id)) {
        unreachable = true;
      }
      // else: the spawn is still out. The block is marked stopping, and the process is killed the
      // moment it is bound (inline-pty-record.ts recordInlinePtySession); the escalation still runs,
      // so a spawn that never answers ends at Dismiss as before.
    } else {
      const sessionManagerId = execution.sessionManagerId ?? processSessionManagerId(processId);
      unreachable = sessionManagerUnreachable(sessionManagerId);
      if (ctx.getProcessState(processId)?.pendingCommandQueue.includes(id)) {
        stopOnStart.add(id);
      } else if (sessionManagerId) {
        sendCancel(sessionManagerId, id, id);
      }
    }

    if (unreachable) escalateStop(id);
    flushSync();
  }

  /**
   * The block's own Stop control. Stop on a running block; Dismiss once the Stop has escalated;
   * nothing while a Stop is still waiting on the server.
   */
  function stopExecution(executionId: string) {
    const found = locateExecution(executionId);
    if (!found) return;
    switch (stopControlFor(found.execution)) {
      case 'stop': requestStop(found.processId, found.execution); return;
      case 'dismiss': dismissExecution(executionId); return;
      default: return;
    }
  }

  /**
   * Ends a block HERE, without the server: the user gave up on it. Everything the page holds for
   * it goes — its place in the running and pending lists (so the input stops saying "Running..."),
   * its retry request, early frames held for it, its inline PTY (killed, record retired) and any
   * local work behind it — and it is marked dismissed, so it reads "Stopped — the server did not
   * confirm" (or, for a `not-found` cancel, that the server no longer has it) rather than as a
   * command that finished. What still arrives for it is dropped.
   */
  function dismissExecution(
    executionId: string,
    processIdHint?: string,
    reason: 'user' | 'not-found' = 'user'
  ) {
    const found = locateExecution(executionId);
    const id = found?.execution.id ?? executionId;
    if (found?.execution.endTime) return;

    clearEscalation(id);
    markDismissed(id);
    stopOnStart.delete(id);
    const local = localStoppers.get(id);
    localStoppers.delete(id);
    local?.();

    const processId = found?.processId ?? ctx.getExecutionProcess(id) ?? processIdHint;
    if (processId) {
      ctx.updateProcessState(processId, (s) => {
        s.activeExecutionIds = s.activeExecutionIds.filter((x) => x !== id);
        s.pendingCommandQueue = s.pendingCommandQueue.filter((x) => x !== id);
        const e = s.executions.find((x) => x.id === id);
        if (e && !e.endTime) {
          // The user ended it: an ending (the turn leaves the index) that files no return.
          endExecution(e, { reason: 'stopped' });
          e.dismissed = reason;
          e.stopRequested = true;
        }
      });
    }
    ctx.deleteExecutionProcess(id);
    // From a click (or a test): paint now; harmless inside a Svelte event.
    flushSync();
  }

  /** The commands of one process still running or waiting for the daemon to name them. */
  function queuedExecutions(processId: string): { executions: Execution[]; orphanIds: string[] } {
    const state = ctx.getProcessState(processId);
    if (!state) return { executions: [], orphanIds: [] };
    const ids = [...new Set([...state.activeExecutionIds, ...state.pendingCommandQueue])];
    const executions: Execution[] = [];
    const orphanIds: string[] = [];
    for (const id of ids) {
      const e = state.executions.find((x) => x.id === id);
      if (!e) orphanIds.push(id);
      else if (!e.endTime) executions.push(e);
    }
    return { executions, orphanIds };
  }

  /**
   * The queue line's control: Stop every running or queued command of the process; once nothing
   * is left to ask, Dismiss what the server did not settle. An id still counted as running with no
   * block behind it is told to stop and dropped from the count — there is no block to escalate,
   * and leaving it would keep "Running..." on screen for nothing.
   */
  function stopAllExecutions(processId: string) {
    const { executions, orphanIds } = queuedExecutions(processId);
    const toStop = executions.filter((e) => stopControlFor(e) === 'stop');
    if (orphanIds.length > 0) {
      const sessionManagerId = processSessionManagerId(processId);
      for (const id of orphanIds) {
        if (sessionManagerId && !sessionManagerUnreachable(sessionManagerId)) sendCancel(sessionManagerId, id);
        dismissExecution(id, processId);
      }
    }
    if (toStop.length > 0) {
      for (const e of toStop) requestStop(processId, e);
      return;
    }
    for (const e of executions) {
      if (stopControlFor(e) === 'dismiss') dismissExecution(e.id);
    }
  }

  /**
   * Registers how a page-run block is stopped (its own local stop).
   * Returns the unregister; call it when the block settles by itself.
   */
  function registerLocalStop(executionId: string, stop: () => void): () => void {
    localStoppers.set(executionId, stop);
    return () => {
      if (localStoppers.get(executionId) === stop) localStoppers.delete(executionId);
    };
  }

  /** True for a block the user dismissed — its late events (and late PTY spawn) are not ours. */
  function isDismissed(executionId: string): boolean {
    return dismissed.has(executionId);
  }

  /**
   * `sm:exec:started` named a pending block. A Stop pressed while it was pending is sent now, for
   * the daemon's id, and its escalation follows the rename.
   */
  function onStarted(pendingId: string, executionId: string, sessionManagerId: string | undefined) {
    if (!stopOnStart.delete(pendingId)) return;
    renamedWhileStopping.set(pendingId, executionId);
    if (sessionManagerId) sendCancel(sessionManagerId, executionId, executionId);
  }

  /** The block settled by itself (completed, or failed before it started): nothing left to escalate. */
  function onSettled(executionId: string) {
    stopOnStart.delete(executionId);
    clearEscalation(executionId);
  }

  /** The session manager an inline terminal block's process lives in, by block id. */
  function ptySessionManagerFor(executionId: string): string | undefined {
    const found = locateExecution(executionId);
    return found ? inlinePtySessionManagerId(found.processId, found.execution) : undefined;
  }

  return {
    requestStop,
    ptySessionManagerFor,
    stopExecution,
    dismissExecution,
    stopAllExecutions,
    queuedExecutions,
    registerLocalStop,
    isDismissed,
    markDismissed,
    sendCancel,
    onStarted,
    onSettled,
    settleStoppedUnsent
  };
}
