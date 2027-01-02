/**
 * Execution actions store — execute commands, manage AI/PTY executions,
 * render state, xterm snapshots, and terminal message subscriptions.
 */
import { flushSync } from 'svelte';
import { on, send } from '$lib/stores/messages';
import { closeInlineTerminal } from './agent-close';
import { perfCommandSubmitted, perfCommandComplete } from '$lib/perf/perf';
import { environmentStore } from '$lib/stores/environment.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { stopControlFor } from '$lib/utils/execution-stop';
import { createExecutionStops } from './execution-stops.svelte';
import { createExecutionClear } from './execution-clear';
import { createExecutionLaunch } from './execution-launch';
import { createExecutionOutput } from './execution-output';
import { createTerminalBlocks } from './terminal-blocks';
import type { DesktopProcess } from '$lib/types/desktop';
import type { Execution, ExecutionRenderState, RepoIdentity } from '$lib/types';
import type { ConnectFailed } from '$lib/types/terminal';
import type { DesktopContext, TabState } from './desktop-shared';
import { createEarlyExecutionEvents } from './early-execution-events';
import {
  appendExecution, backgroundExecution, endExecution, endedExecution, inlinePtyProcessOf, releaseShell, takeOffActive, type EndReason
} from './desktop-shared';
import { turnIndex } from './turn-index.svelte';
import { xrayEnabled } from './object-preferences.svelte';
import type { PlaceDelivery } from '$lib/types/session-models';
import { terminalPlaces } from './terminal-places.svelte';
import { parseRunOutcome } from '../utils/run-outcome';
import { launchConfirms } from './launch-confirm.svelte';
import { unsentLines } from './unsent-lines';

interface SmCompletePayload {
  sessionId: string;
  executionId: string;
  exitCode: number;
  cwd?: string;
  /** Where `cwd` is as a project · branch, else a folder (the daemon's rule); absent from an older daemon. */
  place?: PlaceDelivery;
  /** How it ended, as the daemon classified it (run-outcome.ts); absent from an older daemon. */
  outcome?: unknown;
  /** Ended by a cancel (exit code -1). */
  cancelled?: boolean;
  /**
   * Ignored the cancel: the daemon stopped waiting for it, but the runspace stays busy until it
   * really ends, and later commands queue behind it.
   */
  abandoned?: boolean;
  /** The repository `cwd` is in, read by the daemon after the command (B1). */
  repo?: RepoIdentity;
  /** The session's command sequence `repo` rides on; an older delivery is dropped. */
  repoSeq?: number;
}

/**
 * What asked for a typed line: the submit key, the other key (`command:alternate`), or running an enhanced block again.
 * The session's host decides from it what runs. Absent, the line runs as written: every line nobody typed.
 */
export type EnhanceKey = 'enter' | 'other' | 'enhanced';

/**
 * Where a command goes: one process on one desktop. Identity only — the session and session
 * manager are read off the process when the command is finally sent, so a rebind during the wait
 * (a daemon restart) is followed rather than fought.
 */
export interface ExecutionTarget {
  desktopId: string;
  processId: string;
  /**
   * When the line was submitted (epoch ms). Its terminal can open long after, once the host has answered, and must not
   * take a line typed after a later command (center-focus claimSpawn).
   */
  submittedAt?: number;
  /**
   * The CLI's machine this command runs on (docs/features/cli.md), when it is not the process's own: the
   * machine shell's session manager, the machine's key, and the command's place in the CLI's order. The
   * execution still belongs to `processId` (its list), but runs in this shell. Absent: the process's own shell.
   * No session manager: that machine is not connected, so nothing can run there, and it runs nowhere else.
   * Read it through `promptPlace` (prompt-place.ts), never the process's own session beside it.
   */
  shell?: { sessionManagerId?: string; hostKey: string; processId?: string };
  consoleSeq?: number;
  acceptId?: string;
}

/**
 * Spawns the terminal for a command the backend routed to a PTY (`sm:exec:routed`), given what to
 * run (`resolvedCommand`, or null for the command as typed). Returns the new block's id, or null
 * when nothing was spawned. Supplied by whoever knows how a PTY is opened for the target
 * (Terminal.svelte); passing one is what makes `executeOn` ask the backend to route.
 */
export type PtyRouteHandler = (resolvedCommand: string | null, argv?: string[] | null) => string | null;

/** Why a command was dropped instead of run — see `reportDroppedCommand`. */
export type DroppedCommandReason = 'tab-gone' | 'connect-failed' | 'no-session-manager';

/** Cap on the in-memory command history a tab accumulates between binds (the daemon sends 500). */
const MAX_IN_MEMORY_HISTORY = 1000;

/** ArrowUp's newest entry. */
function recallable(s: TabState, command: string): void {
  s.history = [
    ...s.history,
    { index: s.history.length + 1, command, timestamp: new Date().toISOString() }
  ].slice(-MAX_IN_MEMORY_HISTORY);
  s.historyIndex = s.history.length;
}

const DROPPED_COMMAND_REASONS: Record<DroppedCommandReason, string> = {
  'tab-gone': 'the tab it was meant for is no longer available.',
  'connect-failed': 'the connection for its tab failed. Retry the connection, then run it again.',
  'no-session-manager': 'its tab is not connected to a session yet. Reconnect the tab, then run it again.'
};

// The Stop / Dismiss machinery lives in execution-stops.svelte.ts; its budget is re-exported for
// existing importers.
export { STOP_ESCALATION_MS } from './execution-stops.svelte';

export interface ExecutionActionDeps {
  /** Docks the live terminal a block runs (inline-pty-dock.ts), its process untouched; false when it cannot yet. */
  dockTerminal?(executionId: string): boolean;
  /** The connected shells of the console's other machines, whose rows its list shows (console.svelte.ts `machineShellsOf`). */
  machineShells?(processId: string): Array<{ processId: string; sessionManagerId: string; hostKey: string }>;
}

export type ExecutionActions = ReturnType<typeof createExecutionActions>;

export function createExecutionActions(ctx: DesktopContext, deps: ExecutionActionDeps = {}) {

  /**
   * Retention must not evict a block whose inline PTY is still running — see appendExecution. A
   * restored block not on screen since has no live binding yet but runs its terminal all the same.
   */
  const holdsLiveInlinePty = (executionId: string) =>
    ctx.getLiveInlinePtySession(executionId) !== undefined || recordedInlinePty(executionId) !== undefined;

  /**
   * THE way executions leave a process's transcript. Every path that removes a block — closing or
   * ending one terminal block, or anything added later — goes through here (a clear does NOT: it
   * takes finished output and ends nothing, see clearTranscript), because removing a block is not free: an inline PTY still running
   * inside one has nothing left to re-attach to once the block is gone, so the process must end
   * with it or it runs on unseen, still recorded against the desktop for the next restore to
   * resurrect. The unmount that follows the removal never kills (InlinePtyTerminal treats it as a
   * detach, which is what lets a tab switch re-attach), so the kill has to happen here.
   *
   * flushSync: the callers are a WS handler and a key handler; without it the signal updates but
   * the DOM waits for the next unrelated event, so `cls` looked like it did nothing.
   */
  function removeExecutions(processId: string, keep: (execution: Execution) => boolean) {
    const state = ctx.getProcessState(processId);
    if (!state) return;

    // A launch the bar is still asking about started nothing: clearing its block is its Cancel.
    for (const e of state.executions.filter((x) => !keep(x) && launchConfirms.has(x.id))) launch.cancelLaunch(e.id);

    const removed = state.executions.filter((e) => !keep(e));
    for (const execution of removed) {
      // A cleared block is not resent after a rebind, so its retry request goes with it.
      launch.dropRequest(execution.id);
      endInlinePty(execution.id);
    }

    // The ids go with the blocks. A pending command left in the queue was later cancelled by
    // Stop-all as a `pending-…` id the daemon never heard of; a mapping left behind routed
    // output to a block that no longer exists. A command still RUNNING keeps its route and its
    // active entry: Ctrl+C can still stop it, and its completion retires it as usual.
    const removedIds = new Set(removed.map((e) => e.id));
    for (const execution of removed) {
      if (state.pendingCommandQueue.includes(execution.id)) {
        // Sent, not yet started: it WILL start. Remembered so its start shows what it runs
        // instead of a blank block (see sm:exec:started).
        launch.cleared(processId, execution);
        ctx.deleteExecutionProcess(execution.id);
      } else if (!state.activeExecutionIds.includes(execution.id)) {
        // Everything held for it goes in one call (process-runtime.ts) — its route, a PTY spawn
        // still in flight (abandoned, so a late reply is killed rather than bound to nothing),
        // held frames, restore's note.
        ctx.retireExecution(execution.id);
      }
    }

    // Mutated directly, flushed after (flush-sync rule).
    ctx.updateProcessState(processId, (s) => {
      s.executions = s.executions.filter(keep);
      s.pendingCommandQueue = s.pendingCommandQueue.filter((id) => !removedIds.has(id));
    });
    flushSync();
  }

  // What this module holds per execution, retired with it (process-runtime.ts).
  ctx.onRetireExecution((executionId) => earlyEvents.disown(executionId));

  /** The process an unended inline block records, when the page holds no live binding for it. */
  function recordedInlinePty(executionId: string): string | undefined {
    for (const [, state] of ctx.processStateEntries()) {
      const execution = state.executions.find((e) => e.id === executionId);
      if (execution) return inlinePtyProcessOf({ getLiveInlinePtySession: () => undefined }, execution);
    }
    return undefined;
  }

  /**
   * Ends the inline PTY a block holds, if it holds a live one: the process is killed and its
   * restore record retired — otherwise the next reload reattaches a terminal to a process we just
   * killed. Shared by the two acts that end a block's terminal from the page: removing the block
   * (clear, `cls`) and dismissing it.
   */
  function endInlinePty(executionId: string) {
    // Read before the block lets go of its terminal: the kill must name the process's own session
    // manager, or the process store refuses it unsent and the PTY runs on, unreachable.
    const sessionManagerId = stops.ptySessionManagerFor(executionId);
    // The block's own record when the page holds no live binding for it (inlinePtyProcessOf): a
    // restored block not yet on screen is still the user's terminal, and ending it ends its process.
    const recorded = recordedInlinePty(executionId);
    const sessionId = ctx.takeLiveInlinePtySession(executionId) ?? recorded;
    if (!sessionId) return;
    // Its record goes when its host says it ended, not before.
    void closeInlineTerminal(sessionId, sessionManagerId);
  }

  /**
   * The tab a command typed NOW is for: the active desktop's foreground process. Captured
   * synchronously at the keypress and carried through every await that follows — routing a
   * command can wait up to 30s behind a running one, and "whatever is active when the reply
   * lands" may be another tab on another host. The machine is part of it: a console's lines run on
   * the machine its prompt names, which after a `cd` to another host is not the tab's own.
   */
  function captureTarget(): ExecutionTarget | null {
    const desktop = ctx.getActiveDesktop();
    const processId = ctx.getForegroundProcessId();
    if (!desktop || !processId) return null;
    const shell = ctx.shellAt(desktop.processes.find((p) => p.id === processId));
    return { desktopId: desktop.id, processId, ...(shell ? { shell } : {}) };
  }

  /** The process a target names, or undefined once its tab (or its desktop's tab) is gone. */
  function resolveTarget(target: ExecutionTarget): DesktopProcess | undefined {
    return ctx.getDesktops()
      .find((d) => d.id === target.desktopId)
      ?.processes.find((p) => p.id === target.processId);
  }

  /**
   * A command whose target went away while it was being routed is dropped, and said to be —
   * never rerouted to the tab that happens to be in front, and never dropped in silence.
   *
   * `reason` says which: the tab is gone (the default), or it is still there and its connection
   * failed — telling the user a tab they are looking at "is no longer available" sent them
   * hunting for something that had not moved.
   */
  function reportDroppedCommand(command: string, reason: DroppedCommandReason = 'tab-gone') {
    // No flushSync: this is also reached from a component effect, where a synchronous flush is
    // not allowed; a toast raised from a promise continuation paints without one (as the
    // connection-failed toasts in process-state do).
    notificationStore.showToast(
      'Command not run',
      `"${command.trim()}" was not run: ${DROPPED_COMMAND_REASONS[reason]}`,
      'warning'
    );
  }

  function execute(command: string, bashMode = true) {
    const target = captureTarget();
    const proc = target ? resolveTarget(target) : undefined;
    if (!command.trim() || !target || !proc) return;
    if (submit(proc, command, bashMode, undefined, undefined, { shell: target.shell })) setInput('');
  }

  /**
   * Runs `command` on the process `target` names — wherever the user has since gone. Returns
   * false when nothing was sent: the target is gone (reported), or its session is not up yet.
   */
  function executeOn(
    target: ExecutionTarget,
    command: string,
    bashMode = true,
    submittedAtMs?: number,
    onPtyRoute?: PtyRouteHandler,
    enhance?: EnhanceKey
  ): boolean {
    if (!command.trim()) return false;
    const proc = resolveTarget(target);
    if (!proc) {
      reportDroppedCommand(command);
      return false;
    }
    return submit(proc, command, bashMode, submittedAtMs, onPtyRoute,
      { shell: target.shell, consoleSeq: target.consoleSeq, acceptId: target.acceptId, enhance, submittedAt: target.submittedAt });
  }

  /**
   * @param submittedAtMs `performance.now()` at the keypress, when work ran between it and here
   *   (slash-command checks); the `fe.cmd.*` marks run from it.
   * @param onPtyRoute When given, the backend decides in this same request whether the command
   *   needs a terminal (`routePty`): a PowerShell command starts as usual, one that needs a PTY is
   *   answered `sm:exec:routed` without running and is spawned through this. This replaced a
   *   separate `pty:resolveCommand` round trip before every submit.
   */
  function submit(
    proc: DesktopProcess,
    command: string,
    bashMode: boolean,
    submittedAtMs?: number,
    onPtyRoute?: PtyRouteHandler,
    opts?: { shell?: ExecutionTarget['shell']; consoleSeq?: number; acceptId?: string; enhance?: EnhanceKey; submittedAt?: number }
  ): boolean {
    if (!proc.sessionId) return false;
    // Checked BEFORE the pending block exists. A process with a session but no session manager (a
    // legacy attach, a connect that never finished binding) has nowhere to send `sm:exec`; this
    // used to throw after the block was queued, leaving a "Running..." block nothing would ever
    // settle and nothing could cancel.
    // A CLI command for another machine runs in that machine's shell, and stays in the CLI's list.
    const sessionManagerId = opts?.shell ? opts.shell.sessionManagerId : proc.sessionManagerId;
    if (!sessionManagerId) {
      reportDroppedCommand(command, 'no-session-manager');
      return false;
    }
    const foregroundProcessId = proc.id;

    const trimmed = command.trim();

    const pendingId = `pending-${crypto.randomUUID()}`;
    const pendingExecution: Execution = {
      id: pendingId,
      command: trimmed,
      sessionId: proc.sessionId,
      sessionManagerId,
      startTime: new Date(),
      ...(opts?.submittedAt !== undefined ? { submittedAt: new Date(opts.submittedAt) } : { untyped: true }),
      ...(opts?.shell ? { hostKey: opts.shell.hostKey } : {}),
      ...(opts?.consoleSeq ? { consoleSeq: opts.consoleSeq } : {}),
      outputs: []
    };

    ctx.setExecutionProcess(pendingId, foregroundProcessId);
    const desktopId = ctx.ownerOf(foregroundProcessId)?.desktopId;
    ctx.updateProcessState(foregroundProcessId, (s) => {
      appendExecution(s, pendingExecution, holdsLiveInlinePty);
      s.pendingCommandQueue.push(pendingId);
      // A new turn — `appendExecution` is not an index writer (system rows, tombstones and PTY
      // blocks are appended through it too, and none of those is a turn).
      if (desktopId) {
        turnIndex.pending({
          executionId: pendingId, processId: foregroundProcessId, desktopId, command: trimmed,
          startedAt: pendingExecution.startTime.getTime(), pty: false
        });
      }
      // ArrowUp recalls what was just typed, now, from memory. This used to wait for the command
      // to COMPLETE and then re-fetch the history, which the daemon answered by reading the whole
      // PSReadLine file — megabytes, after every command. The file is read when a session binds
      // (process-session.ts); between binds the page's own submissions are the new entries. Like
      // PSReadLine's in-memory history, this includes what the file's sensitive-word filter keeps
      // off disk.
      recallable(s, trimmed);
    });

    perfCommandSubmitted(submittedAtMs);
    const routePty = onPtyRoute !== undefined;
    const enhance = opts?.enhance;
    // A machine shell's manager is not this process's to rebind: a refusal there is reported, not retried here.
    launch.submitted(pendingId, { command: trimmed, bashMode, retried: !!opts?.shell, routePty, ...(enhance ? { enhance } : {}) }, onPtyRoute);
    send('sm:exec', {
      sessionManagerId,
      command: trimmed,
      bashMode,
      executionId: pendingId,
      ...(routePty ? { routePty: true } : {}),
      ...(enhance ? { enhance } : {}),
      // The CLI's order: the machine's daemon keeps it on the command's history entry.
      ...(opts?.consoleSeq ? { consoleSeq: opts.consoleSeq } : {}),
      ...(opts?.acceptId ? { acceptId: opts.acceptId } : {}),
      // The daemon X-rays the command if it is a pipeline it can capture (sm:xray), during the real run.
      ...(xrayEnabled.value ? { xray: true } : {})
    });
    return true;
  }

  /** sm:* frames that beat the `sm:exec:started` naming their execution. */
  const earlyEvents = createEarlyExecutionEvents();
  /** Stop / Dismiss for every running block — see execution-stops.svelte.ts. */
  const stops = createExecutionStops(ctx, {
    cancelLaunch: (executionId) => launch.cancelLaunch(executionId),
    forget: (executionId) => {
      launch.dropRequest(executionId);
      earlyEvents.disown(executionId);
      endInlinePty(executionId);
    }
  });
  const output = createExecutionOutput(ctx, stops, earlyEvents);
  const launch = createExecutionLaunch(ctx, stops, earlyEvents, output, holdsLiveInlinePty);
  const clearing = createExecutionClear(ctx, deps, holdsLiveInlinePty, removeExecutions);
  const blocks = createTerminalBlocks(ctx, holdsLiveInlinePty);

  /**
   * Ctrl+C: stop the NEWEST running execution of the foreground process. The same Stop a block's
   * own control sends (so it escalates to Dismiss the same way), but never a Dismiss itself — an
   * interrupt key that silently abandoned a block on its second press would surprise anyone who
   * pressed it twice out of habit.
   *
   * With nothing running it stops the newest command still PENDING — submitted, not yet named by
   * `sm:exec:started`. That window is seconds on a cold session, and it is exactly when someone
   * who mistyped presses Ctrl+C; the key used to do nothing there, and the command then ran in
   * full. requestStop already holds a pending block's stop until the daemon names it.
   *
   * Returns whether the key was taken, so the input lets Ctrl+C copy otherwise. A pending id with
   * no open block behind it (the queue is not kept tidy on every path) does not take it.
   *
   * Last, the newest line not sent yet (`unsentLines`): no host was asked to run it, and now none is.
   */
  function cancel(): boolean {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return false;
    const state = ctx.getProcessState(foregroundProcessId);
    if (!state) return false;
    const desktop = ctx.getActiveDesktop();
    const proc = desktop?.processes.find((p) => p.id === foregroundProcessId);
    if (!proc?.sessionId) return false;

    if (state.activeExecutionIds.length > 0) {
      const executionId = state.activeExecutionIds[state.activeExecutionIds.length - 1];
      const execution = state.executions.find((e) => e.id === executionId);
      if (execution) {
        if (stopControlFor(execution) === 'stop') stops.requestStop(foregroundProcessId, execution);
        return true;
      }
      // Listed as running with no block behind it (cleared while it ran): nothing to mark, but the
      // daemon can still be told to stop it.
      if (proc.sessionManagerId) stops.sendCancel(proc.sessionManagerId, executionId);
      return true;
    }

    for (let i = state.pendingCommandQueue.length - 1; i >= 0; i--) {
      const pending = state.executions.find((e) => e.id === state.pendingCommandQueue[i]);
      if (pending && !pending.endTime && stopControlFor(pending) === 'stop') {
        stops.requestStop(foregroundProcessId, pending);
        return true;
      }
    }
    return unsentLines.withdrawNewest(foregroundProcessId);
  }

  /**
   * The block and the recall of a line Ctrl+C took back before it was sent: it ran nowhere, and says so. `hostKey`: the
   * CLI's machine it was for, when that is not the CLI's own; ArrowUp brings a line back on its machine only, or as it
   * was `typed`, with the `@machine` in front.
   */
  function addWithdrawn(target: ExecutionTarget, command: string, hostKey?: string, typed = command): void {
    const proc = resolveTarget(target);
    const trimmed = command.trim();
    if (!proc?.sessionId || !trimmed) return;
    const now = new Date();
    ctx.updateProcessState(proc.id, (s) => {
      appendExecution(s, {
        ...endedExecution({
          id: `withdrawn-${crypto.randomUUID()}`,
          command: trimmed,
          sessionId: proc.sessionId!,
          startTime: now,
          submittedAt: new Date(target.submittedAt ?? now.getTime()),
          ...(hostKey ? { hostKey } : {}),
          outputs: []
        }, { endTime: now, reason: 'stopped' }),
        cancelled: true
      }, holdsLiveInlinePty);
      if (!hostKey) recallable(s, trimmed);
      else if (typed.trim() !== trimmed) recallable(s, typed.trim());
    });
    // From a key press: paint now, so the key is seen to have worked.
    flushSync();
  }

  function clear() {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return;
    clearing.clearTranscript(foregroundProcessId);
  }

  function setInput(value: string) {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return;
    ctx.updateProcessState(foregroundProcessId, (s) => { s.inputBuffer = value; });
  }

  /** The console whose shell a backgrounded or docked command holds. */
  function holderOf(executionId: string): string | undefined {
    for (const [processId, state] of ctx.processStateEntries()) {
      if (state.heldShells?.some((h) => h.executionId === executionId)) return processId;
    }
    return undefined;
  }

  function markBackgrounded(executionId: string) {
    const foregroundProcessId = ctx.getForegroundProcessId();
    const processId = ctx.getExecutionProcess(executionId) ?? foregroundProcessId;
    if (!processId) return;
    ctx.updateProcessState(processId, (state) => {
      const exec = state.executions.find((e) => e.id === executionId);
      // Not an ending: the command keeps running. Its route stays too, so that what it still prints, and how it
      // ends, reach this block; `sm:complete` takes the route away.
      if (exec) {
        backgroundExecution(exec);
        takeOffActive(state, exec, ctx.ownerOf(processId)?.process.sessionManagerId);
      }
      state.activeExecutionIds = state.activeExecutionIds.filter((id) => id !== executionId);
    });
  }

  function addSystemMessage(
    command: string, message: string, kind: 'info' | 'error', from: 'app' | 'typed', target?: ExecutionTarget,
    connectFailed?: ConnectFailed
  ) {
    // With a target the message lands in the tab the command was typed into, not the one in front.
    const foregroundProcessId = target ? target.processId : ctx.getForegroundProcessId();
    if (!foregroundProcessId) return;
    const now = new Date();
    const proc = target
      ? resolveTarget(target)
      : ctx.getActiveDesktop()?.processes.find((p) => p.id === foregroundProcessId);
    const execution = endedExecution({
      // Never from the clock: two messages in one millisecond would share a list key. `system-` marks a row
      // there is nothing to run again (Terminal.svelte).
      id: `system-${crypto.randomUUID()}`,
      command,
      sessionId: proc?.sessionId ?? '',
      startTime: now,
      ...(from === 'app' ? { notice: true as const } : {}),
      outputs: [kind === 'error' && connectFailed ? { type: kind, message, connectFailed } : { type: kind, message }]
    }, { endTime: now, reason: 'complete' });
    ctx.updateProcessState(foregroundProcessId, (state) => {
      appendExecution(state, execution, holdsLiveInlinePty);
    });
  }

  /** A message from the app (an upload's progress, a refused button). It is not a command: `Execution.notice`. */
  function addSystemInfo(command: string, message: string, target?: ExecutionTarget) {
    addSystemMessage(command, message, 'info', 'app', target);
  }

  function addSystemError(command: string, message: string, target?: ExecutionTarget) {
    addSystemMessage(command, message, 'error', 'app', target);
  }

  /** The answer to a line the user typed (`/help`, an unknown slash command): that line's row, so a command. */
  function addCommandInfo(command: string, message: string, target?: ExecutionTarget) {
    addSystemMessage(command, message, 'info', 'typed', target);
  }

  function addCommandError(command: string, message: string, target?: ExecutionTarget) {
    addSystemMessage(command, message, 'error', 'typed', target);
  }

  /** The console's entry for a machine it could not connect to (console-add.ts), with what to do about it. */
  function addConnectFailed(cliId: string, command: string, message: string, failed: ConnectFailed) {
    const desktopId = ctx.getDesktops().find((d) => d.processes.some((p) => p.id === cliId))?.id;
    if (desktopId) addSystemMessage(command, message, 'error', 'app', { desktopId, processId: cliId }, failed);
  }

  /** The helper the user agreed to is there: the entry that asked says so, in place of "Not connected" (console-add.ts). */
  function settleInstallAsked(cliId: string, hostKey: string, message: string) {
    ctx.updateProcessState(cliId, (state) => {
      for (const e of state.executions) {
        if (e.outputs.some((o) => o.type === 'error' && o.connectFailed?.setup && o.connectFailed.hostKey === hostKey)) {
          e.outputs = [{ type: 'info', message }];
        }
      }
    });
  }

  function updateExecutionRenderState(
    executionId: string,
    update: Partial<ExecutionRenderState>,
  ) {
    for (const [processId] of ctx.processStateEntries()) {
      const state = ctx.getProcessState(processId);
      if (!state) continue;
      const exec = state.executions.find(e => e.id === executionId);
      if (exec) {
        ctx.updateProcessState(processId, (s) => {
          const e = s.executions.find(e => e.id === executionId);
          if (!e) return;
          e.renderState = { ...e.renderState, ...update };
        });
        return;
      }
    }
  }

  function getExecutionRenderState(executionId: string): ExecutionRenderState | undefined {
    for (const [, state] of ctx.processStateEntries()) {
      const exec = state.executions.find(e => e.id === executionId);
      if (exec) return exec.renderState;
    }
    return undefined;
  }

  function createPtyExecution(
    command: string,
    ptyInfo: { command?: string; args: string[]; psSessionId?: string; attachSessionId?: string; sessionManagerId?: string; cwd?: string }
  ): string | null {
    const foregroundProcessId = ctx.getForegroundProcessId();
    if (!foregroundProcessId) return null;
    return blocks.createPtyExecutionForProcess(foregroundProcessId, command, ptyInfo);
  }

  /**
   * {@link createPtyExecution} for a captured target: the block opens in the tab the command was
   * typed into. A target that is gone drops the command (reported) rather than opening the
   * terminal in whichever tab is in front.
   */
  function createPtyExecutionOn(
    target: ExecutionTarget,
    command: string,
    ptyInfo: { command?: string; args: string[]; psSessionId?: string; attachSessionId?: string; sessionManagerId?: string; cwd?: string }
  ): string | null {
    if (!resolveTarget(target)) {
      reportDroppedCommand(command);
      return null;
    }
    return blocks.createPtyExecutionForProcess(target.processId, command, { ...ptyInfo, submittedAt: target.submittedAt });
  }

  /** Subscribe to terminal:* message events. Returns unsub functions. */
  function subscribeTerminalEvents(): (() => void)[] {
    const unsubs: (() => void)[] = [...clearing.subscribe(), ...launch.subscribe(), ...output.subscribe()];

    /**
     * `sm:exec:complete` — a command the backend settled without running it in the session: `cls`
     * (`terminal:clear` first, then this for the cls block). Nothing listened, so the cls id stayed
     * pending and mapped. Settles whatever is left of it: the block (if a clear did not take it),
     * the queue entry, the route.
     */
    unsubs.push(
      on<{ sessionId?: string; executionId?: string; exitCode?: number }>('sm:exec:complete', (payload) => {
        const executionId = payload.executionId;
        if (!executionId) return;
        // The turn ends here or was never tracked (a `cls` the GUI answered itself).
        turnIndex.finished(executionId, { exit: payload.exitCode ?? 0, reason: 'complete' });
        launch.settled(executionId);
        stops.onSettled(executionId);
        const processId = ctx.getExecutionProcess(executionId);
        if (!processId) return;
        ctx.updateProcessState(processId, (state) => {
          state.pendingCommandQueue = state.pendingCommandQueue.filter((id) => id !== executionId);
          state.activeExecutionIds = state.activeExecutionIds.filter((id) => id !== executionId);
          const exec = state.executions.find((e) => e.id === executionId);
          if (exec && !exec.endTime) endExecution(exec, { exit: payload.exitCode ?? 0, reason: 'complete' });
        });
        ctx.deleteExecutionProcess(executionId);
        flushSync();
      })
    );

    unsubs.push(
      on<SmCompletePayload>('sm:complete', function onSmComplete(payload) {
        // The turn ends first, whatever becomes of the block. Idempotent: a completion that
        // arrives before its `sm:exec:started` finds the turn still under its pending id, ends
        // nothing, and is held below; the replay after the rename ends it once.
        const reason: EndReason = payload.cancelled ? 'stopped' : 'complete';
        const turn = turnIndex.finished(payload.executionId, { exit: payload.exitCode, reason, outcome: parseRunOutcome(payload.outcome) });
        // A dismissed block stays as the user left it: a late completion neither revives nor
        // re-ends it.
        if (stops.isDismissed(payload.executionId)) return;
        perfCommandComplete(payload.executionId);
        stops.onSettled(payload.executionId);
        // A dropped exec:started (or a backend that answered nothing at all) would
        // otherwise leak the retry entry for good; completion settles the request
        // whatever id it was filed under.
        launch.dropRequest(payload.executionId);
        // A block without a route would never have a held event replayed: the turn knows its process, so it
        // still learns how the command ended. A docked one has neither block nor turn here any more: the
        // console whose shell it held is the one it ends on.
        const processId = ctx.getExecutionProcess(payload.executionId) ?? holderOf(payload.executionId) ?? turn?.processId;
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmComplete(payload));

        // Drain any buffered streamed output before applying completion so the
        // finished block renders all of its output.
        output.flushExecution(payload.executionId);

        // Mutated, then flushed (flush-sync rule: `flushSync(fn)` never runs fn under vitest).
        ctx.updateProcessState(processId, (state) => {
          const exec = state.executions.find((e) => e.id === payload.executionId);
          if (exec) {
            // Keeps an `endTime` backgrounding wrote; sets the exit and clears `backgrounded`.
            endExecution(exec, { exit: payload.exitCode, reason, outcome: parseRunOutcome(payload.outcome) });
            // Distinct outcomes, rendered distinctly: a cancel that stopped it, and one it ignored.
            if (payload.cancelled) exec.cancelled = true;
            if (payload.abandoned) exec.abandoned = true;
          }
          state.activeExecutionIds = state.activeExecutionIds.filter((id) => id !== payload.executionId);
          releaseShell(state, payload.executionId);
        });
        flushSync();

        ctx.deleteExecutionProcess(payload.executionId);

        // No history re-fetch here: submit() already appended the command to the in-memory
        // history. Re-reading it after every completion cost a read of the whole PSReadLine file.

        // Keep the status bar cwd in sync after each command (e.g. `cd`). The
        // session server tracks cwd per command and returns it on sm:complete;
        // it's the authoritative value for the session that actually ran the
        // command. (A getEnvironment refresh is unreliable here — the env
        // context and the sm execution session can diverge by id.) Without this
        // the sm:exec path never updates per-session cwd and the status bar
        // freezes at the value captured when the session was created.
        // Where the shell now is, as a project · branch or folder (the daemon's place for the runspace location
        // the command left): the tab is no daemon process, so this is the only way its row learns it.
        if (payload.place) terminalPlaces.noteShell(processId, payload.place);
        if (payload.cwd) {
          const proc = ctx.getDesktops().flatMap((d) => d.processes).find((p) => p.id === processId);
          const sessionId = proc?.sessionId;
          const cwd = payload.cwd;
          // setCwd mutates environmentStore $state from a WebSocket on() handler, so it is
          // flushed — otherwise the status-bar/prompt cwd doesn't repaint until the next
          // Svelte-driven event (flush-sync rule; mutated outside, so it also runs under vitest).
          // The repository identity rides in the same message, or the git fields are cleared.
          // Not one that ran on another machine of the console: its folder is not a folder here.
          if (sessionId && (!proc?.sessionManagerId || payload.sessionId === proc.sessionManagerId)) {
            environmentStore.setCwd(sessionId, cwd, { repo: payload.repo, repoSeq: payload.repoSeq });
            flushSync();
          }
        }
      })
    );

    return unsubs;
  }

  return {
    execute,
    executeOn,
    addWithdrawn,
    captureTarget,
    resolveTarget,
    reportDroppedCommand,
    createPtyExecutionOn,
    cancel,
    stopExecution: stops.stopExecution,
    dismissExecution: stops.dismissExecution,
    stopAllExecutions: stops.stopAllExecutions,
    queuedExecutions: stops.queuedExecutions,
    registerLocalStop: stops.registerLocalStop,
    isDismissed: stops.isDismissed,
    clear,
    clearFinishedOutput: clearing.clearFinishedOutput,
    removeExecutions,
    setInput,
    markBackgrounded,
    addSystemInfo,
    addSystemError,
    addCommandInfo,
    addCommandError,
    addConnectFailed,
    settleInstallAsked,
    updateExecutionRenderState,
    getExecutionRenderState,
    createPtyExecution,
    createPtyExecutionForProcess: blocks.createPtyExecutionForProcess,
    createDesktopPtyTerminal: blocks.createDesktopPtyTerminal,
    createLostSessionExecution: blocks.createLostSessionExecution,
    dismissLostSession: blocks.dismissLostSession,
    noteReopened: blocks.noteReopened,
    runAgain: blocks.runAgain,
    completePtyExecution: blocks.completePtyExecution,
    createXtermSnapshot: blocks.createXtermSnapshot,
    subscribeTerminalEvents,
    /**
     * An execution was bound to its process by something other than `sm:exec:started` — restore
     * binding a command still running across the reload. Replays the frames held for it.
     */
    releaseEarlyEvents: (executionId: string) => earlyEvents.release(executionId),
    settleUnanswered: launch.settleUnanswered,
    restorePrompts: output.restorePrompts,
    /** Ends the live inline PTY a block holds (kill + forget its record) — see removeExecutions. */
    endInlinePty,
    /** The bar's "Last cd failed. Start … anyway?" answered: Start (see confirmLaunch) or Cancel (cancelLaunch). */
    confirmLaunch: launch.confirmLaunch,
    cancelLaunch: launch.cancelLaunch,
    /** A re-initialize: nothing this module holds per execution survives it. */
    reset: launch.reset,
    /** Test seam: the retry map is private, and its leaks are inert to every public flow
     *  until the map has grown for the page's whole life. Same contract as the daemon's
     *  ClientDisconnectObservedForTest. */
    pendingExecRequestCountForTest: launch.requestCount,
    /** Test seam: the same, for the PTY-route handlers of in-flight `routePty` execs. */
    ptyRouteHandlerCountForTest: launch.routeHandlerCount
  };
}
