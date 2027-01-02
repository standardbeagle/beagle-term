import { flushSync } from 'svelte';
import { on, send } from '$lib/stores/messages';
import { perfCommandStarted, perfCommandRouted } from '$lib/perf/perf';
import type { createExecutionStops } from './execution-stops.svelte';
import type { Execution } from '$lib/types';
import type { EnhancedRun } from '$lib/types/terminal';
import type { DesktopContext } from './desktop-shared';
import type { createEarlyExecutionEvents } from './early-execution-events';
import { appendExecution, endExecution } from './desktop-shared';
import { turnIndex } from './turn-index.svelte';
import { launchConfirms, parseLaunchConfirm } from './launch-confirm.svelte';
import type { createExecutionOutput } from './execution-output';
import type { EnhanceKey, PtyRouteHandler } from './execution-actions.svelte';

interface SmExecStartedPayload {
  sessionId: string;
  executionId: string;
  clientExecutionId?: string;
  /** The line a bash history reference expanded to (`!!` → `git status`): what ran, shown as bash echoes it. */
  expandedCommand?: string | null;
  /** The enhanced command the line's rule ran instead of it (docs/features/enhanced-commands.md). */
  enhanced?: EnhancedReply | null;
}

/** `unavailable`: why the view cannot open here, so the standard command runs after all (its block says so). */
type EnhancedReply = EnhancedRun & { ruleId: string; unavailable?: string | null };

/**
 * `sm:exec:routed` — the backend decided a `routePty` exec needs a terminal and did NOT run it.
 * `resolvedCommand` is what an alias or wrapper expands to; null when the typed command is
 * already the executable.
 */
interface SmExecRoutedPayload {
  sessionId?: string;
  executionId?: string;
  clientExecutionId?: string;
  route: 'pty';
  resolvedCommand?: string | null;
  /** What to start, expanded by the host (aliases, `~`, `$VAR`, globs); null from an older daemon or a line that needs a shell. */
  argv?: string[] | null;
  /** The line a bash history reference expanded to: the terminal runs it, not the `!!` typed. */
  expandedCommand?: string | null;
  /** The rule whose command the terminal runs instead of the typed one. */
  enhanced?: EnhancedReply | null;
}

interface SmExecErrorPayload {
  sessionId: string;
  executionId: string;
  error: string;
  /** `session-manager-gone`: the daemon no longer knows this manager — it restarted. */
  code?: string;
}

/** What a `sm:exec` in flight asked for. */
interface ExecRequest { command: string; bashMode: boolean; retried: boolean; routePty: boolean; enhance?: EnhanceKey }

/**
 * A bash history reference the daemon expanded (`!!`, `!$`, …): the history the bar recalls from holds what ran, not
 * the reference, as bash's does — the newest entry that is the typed line becomes the expanded one.
 */
function recordExpansion(state: { history: { command: string }[] }, typed: string | undefined, expanded: string) {
  if (!typed) return;
  for (let i = state.history.length - 1; i >= 0; i--) {
    if (state.history[i].command === typed) {
      state.history[i] = { ...state.history[i], command: expanded };
      return;
    }
  }
}

/**
 * From the submit of a command until its host has answered: it started, it needs a terminal, it asks first, it failed, or
 * the host no longer knows the session and it is sent again.
 */
export function createExecutionLaunch(
  ctx: DesktopContext,
  stops: ReturnType<typeof createExecutionStops>,
  earlyEvents: ReturnType<typeof createEarlyExecutionEvents>,
  output: Pick<ReturnType<typeof createExecutionOutput>, 'bufferOutput' | 'flushExecution'>,
  holdsLiveInlinePty: (executionId: string) => boolean
) {
  /**
   * What each in-flight `sm:exec` asked for, so a request the daemon refused because it no
   * longer knows the session manager can be sent again after the rebind. Removed once the
   * execution starts or fails for good.
   */
  const pendingExecRequests = new Map<string, ExecRequest>();
  /**
   * How each in-flight `routePty` exec is spawned if the backend routes it to a PTY. Kept apart
   * from `pendingExecRequests` because clearing the screen drops the retry request but not the
   * command: a cleared pending block that turns out to need a terminal still opens one. Dropped
   * when the exec starts, routes, fails or completes.
   */
  const ptyRouteHandlers = new Map<string, PtyRouteHandler>();

  /**
   * Pending commands whose blocks were cleared before they started, pending id → what they were.
   * The command was sent and still runs; when `sm:exec:started` names it, its block comes back
   * with its command line. Dropped when it starts, completes or fails.
   */
  const clearedPending = new Map<string, { processId: string; command: string; submittedAt: Date }>();

  /** Submitted: its host has not answered yet. `onPtyRoute` opens its terminal, should it turn out to need one. */
  function submitted(pendingId: string, request: ExecRequest, onPtyRoute?: PtyRouteHandler) {
    pendingExecRequests.set(pendingId, request);
    if (onPtyRoute) ptyRouteHandlers.set(pendingId, onPtyRoute);
  }

  /** Its block was cleared before it started: sent, not yet started, so it WILL start. */
  function cleared(processId: string, execution: Execution) {
    clearedPending.set(execution.id, { processId, command: execution.command, submittedAt: execution.submittedAt ?? execution.startTime });
  }

  /** It is not sent again after a rebind: its block is gone, or its command has ended. */
  function dropRequest(executionId: string) {
    pendingExecRequests.delete(executionId);
  }

  /** Nothing more comes for it. */
  function settled(executionId: string) {
    pendingExecRequests.delete(executionId);
    ptyRouteHandlers.delete(executionId);
    clearedPending.delete(executionId);
  }

  // What this module holds per execution, retired with it (process-runtime.ts).
  ctx.onRetireExecution(settled);
  ctx.onRetireProcess((processId) => {
    for (const [id, entry] of clearedPending) if (entry.processId === processId) clearedPending.delete(id);
  });

  /**
   * Start, on the bar's "Last cd failed. Start … anyway?" (sm:exec:confirm): the same exec is sent again with
   * `launchConfirmed`, and the daemon routes it to a terminal as it would have — `sm:exec:routed` then spawns it in the
   * pending block's place. Returns false when there is no such question open (or nothing left to resend).
   */
  function confirmLaunch(executionId: string): boolean {
    const confirm = launchConfirms.close(executionId);
    if (confirm?.start) {
      confirm.start();
      return true;
    }
    const request = pendingExecRequests.get(executionId);
    if (!confirm || !request) return false;
    const processId = ctx.getExecutionProcess(executionId);
    const execution = processId ? ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId) : undefined;
    send('sm:exec', {
      sessionManagerId: execution?.sessionManagerId ?? confirm.sessionManagerId,
      command: request.command,
      bashMode: request.bashMode,
      executionId,
      routePty: true,
      launchConfirmed: true,
      ...(request.enhance ? { enhance: request.enhance } : {})
    });
    return true;
  }

  /**
   * Cancel (or Escape) on that question: nothing was started and nothing will be — the pending block goes, as a route
   * with nothing spawned leaves it. The session's failed `cd` stays the latest command, so the bar keeps its warning.
   */
  function cancelLaunch(executionId: string): void {
    launchConfirms.close(executionId);
    const processId = ctx.getExecutionProcess(executionId)
      ?? (pendingExecRequests.has(executionId) ? clearedPending.get(executionId)?.processId : undefined);
    ptyRouteHandlers.delete(executionId);
    pendingExecRequests.delete(executionId);
    clearedPending.delete(executionId);
    stops.onSettled(executionId);
    turnIndex.dropped(executionId);
    if (!processId) return;
    ctx.updateProcessState(processId, (state) => {
      state.pendingCommandQueue = state.pendingCommandQueue.filter((id) => id !== executionId);
      const index = state.executions.findIndex((e) => e.id === executionId);
      if (index >= 0) state.executions.splice(index, 1);
    });
    ctx.deleteExecutionProcess(executionId);
    flushSync();
  }

  /**
   * The daemon answered "Session manager not found": it restarted while this page stayed up, so
   * the manager id this process holds names nothing. The command never ran, which makes resending
   * it safe — once. Reconnect the process under its own key (the same runspace-key a reload would
   * use), then resend under the new id. A second refusal, or a failed reconnect, is reported.
   */
  function retryAfterSessionManagerGone(processId: string, executionId: string, giveUp: () => void): boolean {
    const request = pendingExecRequests.get(executionId);
    if (!request || request.retried || !ctx.rebindProcess) return false;
    request.retried = true;
    void ctx.rebindProcess(processId).then((sessionManagerId) => {
      // Dismissed while the rebind was out: the user has given up on this command, so it is not
      // sent again behind their back.
      if (stops.isDismissed(executionId)) return;
      // Its block was removed meanwhile, and its request with it. Nothing was sent, so no start is still to come.
      if (pendingExecRequests.get(executionId) !== request) {
        clearedPending.delete(executionId);
        return;
      }
      if (stops.settleStoppedUnsent(executionId)) return;
      if (!sessionManagerId) {
        pendingExecRequests.delete(executionId);
        giveUp();
        return;
      }
      ctx.updateProcessState(processId, (s) => {
        const exec = s.executions.find((e) => e.id === executionId);
        if (exec) exec.sessionManagerId = sessionManagerId;
      });
      send('sm:exec', {
        sessionManagerId,
        command: request.command,
        bashMode: request.bashMode,
        executionId,
        ...(request.routePty ? { routePty: true } : {}),
        ...(request.enhance ? { enhance: request.enhance } : {})
      });
    });
    return true;
  }

  /**
   * An error on a RUNNING command is one more line of its output, and `sm:complete` closes the
   * block. An error on a command that never started — the GUI could not reach the bridge, or
   * the rebind failed — is the whole outcome: nothing else will arrive. Left open, the block
   * showed the error with no result for good, and its id stayed at the head of the pending
   * queue, where the next id-less `started` would have renamed it into another command.
   */
  function reportExecError(processId: string, executionId: string, message: string) {
    output.bufferOutput(processId, executionId, [{ type: 'error', message }]);
    if (!ctx.getProcessState(processId)?.pendingCommandQueue.includes(executionId)) return;
    // Settled by the failure: a Stop pressed while it was pending has nothing left to cancel.
    stops.onSettled(executionId);
    output.flushExecution(executionId);
    ctx.updateProcessState(processId, (state) => {
      state.pendingCommandQueue = state.pendingCommandQueue.filter((id) => id !== executionId);
      const exec = state.executions.find((e) => e.id === executionId);
      if (exec && !exec.endTime) endExecution(exec, { exit: 1, reason: 'failed-start' });
    });
    ctx.deleteExecutionProcess(executionId);
    flushSync();
  }

  /** The page's link to the backend dropped: no answer comes for a command sent on it and not named yet, so its block ends. */
  function settleUnanswered() {
    for (const executionId of [...pendingExecRequests.keys()]) {
      // One the bar still asks about was not sent: its Start is still to come. One ended here already is not ended twice.
      if (launchConfirms.has(executionId) || clearedPending.has(executionId)) continue;
      const processId = ctx.getExecutionProcess(executionId);
      const execution = processId ? ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId) : undefined;
      if (!processId || !execution) {
        pendingExecRequests.delete(executionId);
        ptyRouteHandlers.delete(executionId);
        continue;
      }
      // Its answer can still arrive on the new link: a start then shows below as a block of its own, with this command
      // line; a terminal it needs opens in this block's place; a question before the launch is asked. The request and
      // the way to open the terminal are kept for that, until then or until the block goes.
      clearedPending.set(executionId, { processId, command: execution.command, submittedAt: execution.submittedAt ?? execution.startTime });
      reportExecError(processId, executionId, 'The link to the backend dropped before this command was confirmed. It may have run.');
    }
  }

  /** The host's answers to a submitted command. Returns unsub functions. */
  function subscribe(): (() => void)[] {
    const unsubs: (() => void)[] = [];
    unsubs.push(() => clearedPending.clear());
    unsubs.push(() => ptyRouteHandlers.clear());

    // sm:exec:started — remap pending execution to server-assigned executionId.
    // Uses clientExecutionId (the pending id echoed back by the backend) to find the
    // owning process directly, avoiding incorrect routing when multiple tabs share
    // the same session manager.
    unsubs.push(
      on<SmExecStartedPayload>('sm:exec:started', (payload) => {
        const { sessionId, executionId, clientExecutionId } = payload;
        perfCommandStarted(executionId);
        if (clientExecutionId) {
          pendingExecRequests.delete(clientExecutionId);
          ptyRouteHandlers.delete(clientExecutionId);
        }

        // A block the user dismissed stays dismissed: its start must not append a fresh block
        // (the fallback below would, by session manager). If it was dismissed while still pending,
        // the command did start after all — and the user asked for it to stop, so now that the
        // daemon has named it, tell the daemon.
        if (stops.isDismissed(executionId)) return;
        if (clientExecutionId && stops.isDismissed(clientExecutionId)) {
          stops.markDismissed(executionId);
          if (sessionId) stops.sendCancel(sessionId, executionId);
          return;
        }

        // A queued command whose block was cleared before it started: it runs, and comes back
        // with its own command line rather than as a blank block.
        const cleared = clientExecutionId ? clearedPending.get(clientExecutionId) : undefined;
        if (clientExecutionId) clearedPending.delete(clientExecutionId);

        // Prefer direct lookup via the client-assigned pending id for precise routing.
        // Fall back to sessionManagerId lookup for older backends that don't echo clientExecutionId.
        let processId: string | undefined = clientExecutionId
          ? ctx.getExecutionProcess(clientExecutionId) ?? cleared?.processId
          : undefined;
        if (!processId) {
          const match = ctx.findProcessBySessionManagerId(sessionId);
          if (!match) return;
          processId = match.processId;
        }

        ctx.setExecutionProcess(executionId, processId);

        // The pending id this start renamed, if any — a Stop pressed while it was pending is sent
        // for the real id below.
        let renamedFrom: string | undefined;
        // Mutated directly and flushed after (flush-sync rule: `flushSync(fn)` never runs fn
        // under vitest's server build).
        ctx.updateProcessState(processId!, (state) => {
          // Check if execution with this ID already exists (prevent duplicates)
          if (state.executions.some((e) => e.id === executionId)) {
            return;
          }

          // Find the pending execution by clientExecutionId first, then queue order
          const pendingId = clientExecutionId ?? state.pendingCommandQueue[0];
          if (pendingId) {
            const queueIdx = state.pendingCommandQueue.indexOf(pendingId);
            const pendingExec = state.executions.find((e) => e.id === pendingId);
            if (pendingExec && queueIdx >= 0) {
              // A backend that does not echo clientExecutionId reaches the remap through
              // the queue instead — the retry request is just as answered, so clear it
              // here too or the entry leaks for the rest of the page's life.
              pendingExecRequests.delete(pendingId);
              state.pendingCommandQueue.splice(queueIdx, 1);
              ctx.deleteExecutionProcess(pendingId);
              ctx.setExecutionProcess(executionId, processId!);
              const collision = state.executions.find((e) => e !== pendingExec && e.id === executionId);
              if (collision) {
                state.executions = state.executions.filter((e) => e !== pendingExec);
                turnIndex.dropped(pendingId);
              } else {
                // `!!` and the like: the block shows the line that ran.
                if (typeof payload.expandedCommand === 'string' && payload.expandedCommand) {
                  recordExpansion(state, pendingExec.command, payload.expandedCommand);
                  pendingExec.command = payload.expandedCommand;
                }
                if (payload.enhanced && !payload.enhanced.unavailable) {
                  pendingExec.enhanced = { title: payload.enhanced.title, view: payload.enhanced.view };
                }
                pendingExec.id = executionId;
                pendingExec.submittedAt ??= pendingExec.startTime;
                pendingExec.startTime = new Date();
                // The same turn, renamed: it takes the server's id and its work key here.
                turnIndex.started(pendingId, executionId, pendingExec.startTime.getTime());
                state.activeExecutionIds.push(executionId);
                renamedFrom = pendingId;
              }
              return;
            }
          }

          const execution: Execution = {
            id: executionId,
            command: cleared?.command ?? '',
            sessionId,
            startTime: new Date(),
            ...(cleared ? { submittedAt: cleared.submittedAt } : {}),
            outputs: []
          };
          appendExecution(state, execution, holdsLiveInlinePty);
          state.activeExecutionIds.push(executionId);
          // A cleared pending row's turn is renamed; a start nobody queued here creates one.
          const desktopId = ctx.ownerOf(processId!)?.desktopId;
          turnIndex.started(clientExecutionId, executionId, execution.startTime.getTime(),
            desktopId ? { processId: processId!, desktopId, command: execution.command } : undefined);
        });
        flushSync();

        // Stopped while it waited to be named: the cancel can be addressed now.
        if (renamedFrom) stops.onStarted(renamedFrom, executionId, sessionId);

        // Whatever this execution produced before it was named — see early-execution-events.
        earlyEvents.release(executionId);
      })
    );

    /**
     * `sm:exec:routed` — a `routePty` exec the backend found needs a terminal. It never ran: the
     * pending block it was given is replaced, in place, by the PTY block the handler spawns, which
     * is the same block `createInlinePtyExecution` has always made for a TUI. A block the user
     * dismissed or stopped while it waited is not spawned behind their back.
     */
    unsubs.push(
      on<SmExecRoutedPayload>('sm:exec:routed', (payload) => {
        const pendingId = payload.clientExecutionId ?? payload.executionId;
        if (!pendingId) return;
        perfCommandRouted();
        const typed = pendingExecRequests.get(pendingId)?.command;
        const expanded = typeof payload.expandedCommand === 'string' && payload.expandedCommand ? payload.expandedCommand : null;
        const spawn = ptyRouteHandlers.get(pendingId);
        ptyRouteHandlers.delete(pendingId);
        pendingExecRequests.delete(pendingId);
        const cleared = clearedPending.get(pendingId);
        clearedPending.delete(pendingId);
        stops.onSettled(pendingId);
        if (stops.isDismissed(pendingId)) return;

        const processId = ctx.getExecutionProcess(pendingId) ?? cleared?.processId;
        if (!processId) return;

        let index = -1;
        let stopped = false;
        let submittedAt = cleared?.submittedAt;
        ctx.updateProcessState(processId, (state) => {
          state.pendingCommandQueue = state.pendingCommandQueue.filter((id) => id !== pendingId);
          index = state.executions.findIndex((e) => e.id === pendingId);
          const pending = index >= 0 ? state.executions[index] : undefined;
          if (pending?.stopRequested) {
            // Stopped before it was ever started: it ends here, as stopped, with nothing spawned.
            stopped = true;
            endExecution(pending, { reason: 'stopped' });
            return;
          }
          if (index >= 0) state.executions.splice(index, 1);
          submittedAt = pending?.submittedAt ?? pending?.startTime ?? submittedAt;
          if (expanded) recordExpansion(state, typed ?? pending?.command, expanded);
        });
        if (!stopped) ctx.deleteExecutionProcess(pendingId);

        const ptyId = stopped || !spawn ? null : spawn(payload.resolvedCommand ?? expanded, payload.argv ?? null);
        // The same turn, now shown by the PTY block; a route with nothing spawned leaves no turn.
        if (ptyId) turnIndex.replaced(pendingId, ptyId);
        else if (!stopped) turnIndex.dropped(pendingId);
        const instead = payload.enhanced;
        if (ptyId) {
          ctx.updateProcessState(processId, (state) => {
            const block = state.executions.find((e) => e.id === ptyId);
            if (!block) return;
            // The route can come long after the submit, behind a running command.
            if (submittedAt) block.submittedAt = submittedAt;
            if (instead) block.enhanced = { title: instead.title, view: instead.view };
          });
        }
        if (ptyId && index >= 0) {
          // Where the pending block stood, not after commands typed while the route was decided.
          ctx.updateProcessState(processId, (state) => {
            const at = state.executions.findIndex((e) => e.id === ptyId);
            if (at < 0 || at === index) return;
            const [block] = state.executions.splice(at, 1);
            state.executions.splice(Math.min(index, state.executions.length), 0, block);
          });
        }
        flushSync();
      })
    );

    /**
     * `sm:exec:confirm` — the daemon routed the line to a terminal but asks first (`LaunchAfterFailedCd`: the
     * session's latest command was a folder change that left the shell where it was). Nothing started; the pending
     * block stays, and the bar asks — Start resends the exec confirmed, Cancel drops the block.
     */
    unsubs.push(
      on<unknown>('sm:exec:confirm', (payload) => {
        const pendingId = (payload as { clientExecutionId?: string; executionId?: string })?.clientExecutionId
          ?? (payload as { executionId?: string })?.executionId;
        if (!pendingId) return;
        if (stops.isDismissed(pendingId)) return;
        const processId = ctx.getExecutionProcess(pendingId)
          ?? (pendingExecRequests.has(pendingId) ? clearedPending.get(pendingId)?.processId : undefined);
        const execution = processId ? ctx.getProcessState(processId)?.executions.find((e) => e.id === pendingId) : undefined;
        const parsed = parseLaunchConfirm(payload, execution?.command ?? pendingExecRequests.get(pendingId)?.command);
        const sessionManagerId = parsed?.sessionManagerId ?? execution?.sessionManagerId;
        if (!parsed || !processId || !sessionManagerId) {
          // Nothing to ask on: the launch cannot go ahead unseen, so it is dropped like a cancel.
          cancelLaunch(pendingId);
          return;
        }
        if (execution?.stopRequested) {
          cancelLaunch(pendingId);
          return;
        }
        launchConfirms.open({ ...parsed, sessionManagerId, drop: () => cancelLaunch(pendingId) });
      })
    );

    unsubs.push(
      on<SmExecErrorPayload>('sm:exec:error', function onSmExecError(payload) {
        clearedPending.delete(payload.executionId);
        if (stops.isDismissed(payload.executionId)) return;
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmExecError(payload));
        if (payload.code === 'session-manager-gone'
            && retryAfterSessionManagerGone(processId, payload.executionId, () =>
              reportExecError(processId, payload.executionId, payload.error))) return;
        pendingExecRequests.delete(payload.executionId);
        ptyRouteHandlers.delete(payload.executionId);
        reportExecError(processId, payload.executionId, payload.error);
      })
    );

    return unsubs;
  }

  return {
    submitted, cleared, dropRequest, settled, confirmLaunch, cancelLaunch, settleUnanswered, subscribe,
    reset() {
      launchConfirms.reset();
      pendingExecRequests.clear();
      ptyRouteHandlers.clear();
      clearedPending.clear();
    },
    requestCount: () => pendingExecRequests.size,
    routeHandlerCount: () => ptyRouteHandlers.size
  };
}
