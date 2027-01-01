/**
 * Execution actions store — execute commands, manage AI/PTY executions,
 * render state, xterm snapshots, and terminal message subscriptions.
 */
import { flushSync } from 'svelte';
import { on, send } from '$lib/stores/messages';
import { closeInlineTerminal } from './agent-close';
import { tryRequest } from '$lib/stores/rpc';
import {
  perfCommandSubmitted,
  perfCommandStarted,
  perfCommandFirstOutput,
  perfCommandComplete,
  perfCommandRouted,
} from '$lib/perf/perf';
import { environmentStore } from '$lib/stores/environment.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { panelKinds } from '$lib/stores/widget-panel-kinds.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { ptyReattach } from '$lib/stores/pty-reattach';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { stopControlFor } from '$lib/utils/execution-stop';
import { createExecutionStops } from './execution-stops.svelte';
import type { DesktopProcess, OutputBlock as DesktopOutputBlock } from '$lib/types/desktop';
import type { Execution, ExecutionRenderState, TerminalClearPayload, TerminalOutput, OutputBlock, ObjectData, RepoIdentity } from '$lib/types';
import type { ConnectFailed, EnhancedRun, TileStart } from '$lib/types/terminal';
import { jumpOf, requestSmartCdJump } from './smart-cd-jumps';
import type { DesktopContext, TabState } from './desktop-shared';
import { createEarlyExecutionEvents } from './early-execution-events';
import { expandObjectsBatch, type SmObjectsPayload } from './object-batch';
import { appendExecution, backgroundExecution, endExecution, endedExecution, endingOf, inlinePtyProcessOf, releaseShell, takeOffActive, type EndReason } from './desktop-shared';
import { turnIndex } from './turn-index.svelte';
import { CAME_BACK_NOTE } from '$lib/utils/replace-flow';
import { notTypedText, type ReopenedNote } from '$lib/utils/gone-work';
import { tileArgv, tileLabel, type TileCommandSource } from '$lib/utils/desktop-pty-tile';
import { coalesceText, textRecord } from './text-coalesce';
import { xrayEnabled } from './object-preferences.svelte';
import { consolePrompts, type ConsolePromptOutcome, type ConsolePromptWire } from './console-prompts.svelte';
import type { SmXrayPayload } from '$lib/types/xray';
import type { PlaceDelivery } from '$lib/types/session-models';
import { terminalPlaces } from './terminal-places.svelte';
import { parseRunOutcome, type RunOutcome } from '../utils/run-outcome';
import { keepsThroughClear, withClearedCommands } from '$lib/utils/console-clear';
import { launchConfirms, parseLaunchConfirm } from './launch-confirm.svelte';
import { paneTabs } from './pane-tabs.svelte';
import { widgetTabKey } from '$lib/utils/pane-tabs';
import { unsentLines } from './unsent-lines';
import { rememberContinued } from './continued-terminals';

interface SmOutputPayload {
  sessionId: string;
  executionId: string;
  output: OutputBlock | string;
}

/** `sm:outputs` — a batch of an execution's lines, in order (the daemon's OutputLineBatch). */
interface SmOutputsPayload {
  sessionId: string;
  executionId: string;
  outputs: OutputBlock[];
}


interface SmObjectPayload {
  sessionId: string;
  executionId: string;
  data: ObjectData;
}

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
 * What asked for a typed line: the submit key, the other key (`command:alternate`), or running an enhanced block again.
 * The session's host decides from it what runs. Absent, the line runs as written: every line nobody typed.
 */
export type EnhanceKey = 'enter' | 'other' | 'enhanced';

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

interface SmExecErrorPayload {
  sessionId: string;
  executionId: string;
  error: string;
  /** `session-manager-gone`: the daemon no longer knows this manager — it restarted. */
  code?: string;
}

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
    for (const e of state.executions.filter((x) => !keep(x) && launchConfirms.has(x.id))) cancelLaunch(e.id);

    const removed = state.executions.filter((e) => !keep(e));
    for (const execution of removed) {
      // A cleared block is not resent after a rebind, so its retry request goes with it.
      pendingExecRequests.delete(execution.id);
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
        clearedPending.set(execution.id, { processId, command: execution.command, submittedAt: execution.submittedAt ?? execution.startTime });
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

  /**
   * Pending commands whose blocks were cleared before they started, pending id → what they were.
   * The command was sent and still runs; when `sm:exec:started` names it, its block comes back
   * with its command line. Dropped when it starts, completes or fails.
   */
  const clearedPending = new Map<string, { processId: string; command: string; submittedAt: Date }>();
  /** See `settleUnanswered`. */
  let unansweredLost: () => void = () => {};

  // What this module holds per execution, retired with it (process-runtime.ts).
  ctx.onRetireExecution((executionId) => {
    pendingExecRequests.delete(executionId);
    ptyRouteHandlers.delete(executionId);
    earlyEvents.disown(executionId);
    clearedPending.delete(executionId);
  });
  ctx.onRetireProcess((processId) => {
    for (const [id, entry] of clearedPending) if (entry.processId === processId) clearedPending.delete(id);
  });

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
   * The user cleared one process's console: `clear`, `cls`, `Clear-Host` or Ctrl+L. Finished output is removed for good,
   * here and on its hosts (utils/console-clear.ts). A live inline terminal goes to the dock, exactly as Ctrl+Shift+D
   * sends it there, still running — a reflex Ctrl+L must never kill a running claude. What cannot be docked stays where
   * it is: a command running on the shell itself, and a terminal that has not started yet.
   *
   * The visible clear never waits on the hosts. One that could not delete says so (`tellHosts`), because the output may
   * then come back.
   */
  function clearTranscript(processId: string, clearBlockId?: string) {
    if (!ctx.getProcessState(processId)) return;
    dockLiveTerminals(processId);
    removeCleared(processId, (e) => keepsThroughClear(e, { holdsLiveInlinePty: holdsLiveInlinePty(e.id), clearBlockId }));
    // Asked even when no block was left here: a host may still hold output this page never showed, or a failed clear.
    for (const shell of shellsOf(processId)) tellHost(shell, clearBlockId ? { clearing: clearBlockId } : {});
  }

  /** Takes cleared blocks off the page, keeping their commands for recall. Returns the blocks removed. */
  function removeCleared(processId: string, keep: (execution: Execution) => boolean): Execution[] {
    const removed = (ctx.getProcessState(processId)?.executions ?? []).filter((e) => !keep(e));
    if (removed.length === 0) return removed;
    const ids = new Set(removed.map((e) => e.id));
    ctx.updateProcessState(processId, (s) => {
      s.clearedCommands = withClearedCommands(s.clearedCommands ?? [], removed);
    });
    removeExecutions(processId, (e) => !ids.has(e.id));
    return removed;
  }

  /** A shell's live inline terminals go to the dock. A terminal tile's own terminal is the tile: left alone. */
  function dockLiveTerminals(processId: string) {
    if (!deps.dockTerminal || ctx.ownerOf(processId)?.process.type === 'pty') return;
    // Copied: docking takes the block out of the list.
    const live = (ctx.getProcessState(processId)?.executions ?? [])
      .filter((e) => !e.endTime && ctx.getLiveInlinePtySession(e.id) !== undefined)
      .map((e) => e.id);
    for (const id of live) deps.dockTerminal(id);
  }

  /**
   * Clears finished output in shell `processId` and nothing else: the one ended block named (its Clear
   * button, or the dock chord on it), else every ended block (the chord at the prompt, dock-chord.ts).
   * Whatever is still going stays where it is. False, and nothing changed, when that shell has no such
   * block. Each block is removed for good from the host that ran it, as a whole clear removes them.
   */
  function clearFinishedOutput(processId: string, executionId: string | null): boolean {
    if (ctx.ownerOf(processId)?.process.type !== 'powershell') return false;
    const removed = removeCleared(processId, (e) => (executionId !== null && e.id !== executionId)
      || keepsThroughClear(e, { holdsLiveInlinePty: holdsLiveInlinePty(e.id) }));
    if (removed.length === 0) return false;
    for (const shell of shellsOf(processId)) {
      const executionIds = removed.filter((e) => e.hostKey === shell.hostKey).map((e) => e.id);
      if (executionIds.length > 0) tellHost(shell, { executionIds });
    }
    return true;
  }

  interface ClearShell { sessionManagerId: string; ending: ReturnType<typeof endingOf>; hostKey?: string }

  /** The shells whose output a process's list shows: its own, and for the console the shells of its other machines. */
  function shellsOf(processId: string): ClearShell[] {
    const desktop = ctx.getDesktops().find((d) => d.processes.some((p) => p.id === processId));
    const proc = desktop?.processes.find((p) => p.id === processId);
    if (!proc) return [];
    // The timeline is the SHELL's; the daemon clears it only for a caller that names the shell as its own. The page
    // sends only which process asks (`ending` facts); the backend names what that owns by the stop rule's
    // DesktopStopNames, and a tile riding another tab's manager is refused.
    return [
      ...(proc.sessionManagerId ? [{ sessionManagerId: proc.sessionManagerId, ending: endingOf(desktop?.id, proc) }] : []),
      ...(deps.machineShells?.(processId) ?? []).map((m) => ({
        sessionManagerId: m.sessionManagerId, hostKey: m.hostKey,
        ending: endingOf(desktop?.id, { id: m.processId, type: 'powershell' as const })
      }))
    ];
  }

  /** Has a host delete cleared output. A failure is said: the output left the page, and may come back with a reload. */
  function tellHost(shell: ClearShell, what: { executionIds?: string[]; clearing?: string }) {
    void tryRequest('sm:clear-output', { sessionManagerId: shell.sessionManagerId, ending: shell.ending, ...what }).then((outcome) => {
      if (outcome.ok) return;
      console.warn(`[execution-actions] sm:clear-output failed on ${shell.sessionManagerId}: ${outcome.error.message}`);
      notificationStore.showToast('Cleared here only',
        `The saved output could not be deleted and may come back after a reload. ${outcome.error.message}`, 'warning');
    });
  }

  /**
   * A session's finished output was cleared, by this window or another (`sm:output-cleared`): it goes from every list
   * that shows it. The host names what it removed; a whole clear also takes this page's own ended terminal blocks, which
   * the host has no record of. Nothing running goes.
   */
  function outputCleared(p: { sessionId?: string; sessionManagerId?: string; executionIds?: string[]; all?: boolean }) {
    const sm = p.sessionManagerId ?? p.sessionId;
    const ids = new Set(Array.isArray(p.executionIds) ? p.executionIds : []);
    for (const [processId, state] of [...ctx.processStateEntries()]) {
      const wholeList = p.all === true && !!sm && ctx.ownerOf(processId)?.process.sessionManagerId === sm;
      const goes = (e: Execution) => ids.has(e.id) || (wholeList && !e.hostKey && e.outputs.some((o) => o.type === 'pty'));
      if (!state.executions.some(goes)) continue;
      removeCleared(processId, (e) => !goes(e) || keepsThroughClear(e, { holdsLiveInlinePty: holdsLiveInlinePty(e.id) }));
    }
  }

  /**
   * The process a `terminal:clear` is for. The cls block's own execution id names it exactly, and
   * is tried first: a session-manager id is NOT a process — a PTY tile, a tmux pane or a moved
   * terminal rides the manager of the tab it was born in, so "the first process holding this
   * manager" was often a claude tile on another desktop. That tile was cleared (it had nothing),
   * the daemon refused its history clear (it does not own the shell), and the console the user
   * typed `clear` into kept every block. Without an execution id (an older backend), a manager
   * match prefers the foreground process, then a shell (non-PTY) process, then any.
   */
  function processForClear(payload: TerminalClearPayload | undefined): string | undefined {
    const executionId = payload?.executionId;
    const owner = executionId ? ctx.getExecutionProcess(executionId) : undefined;
    if (owner && ctx.getProcessState(owner)) return owner;
    const foreground = ctx.getForegroundProcessId() ?? undefined;
    const sessionId = payload?.sessionId;
    if (!sessionId) return foreground;
    const holders = ctx.getDesktops().flatMap((d) => d.processes).filter((p) => p.sessionManagerId === sessionId);
    if (holders.length > 0) {
      if (foreground && holders.some((p) => p.id === foreground)) return foreground;
      return (holders.find((p) => p.type !== 'pty') ?? holders[0]).id;
    }
    return ctx.findProcessBySessionManagerId(sessionId)?.processId
      ?? ctx.findProcessBySessionId(sessionId)?.processId
      ?? foreground;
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
    pendingExecRequests.set(pendingId, { command: trimmed, bashMode, retried: !!opts?.shell, routePty, ...(enhance ? { enhance } : {}) });
    if (onPtyRoute) ptyRouteHandlers.set(pendingId, onPtyRoute);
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

  /**
   * What each in-flight `sm:exec` asked for, so a request the daemon refused because it no
   * longer knows the session manager can be sent again after the rebind. Removed once the
   * execution starts or fails for good.
   */
  const pendingExecRequests = new Map<string, { command: string; bashMode: boolean; retried: boolean; routePty: boolean; enhance?: EnhanceKey }>();
  /**
   * How each in-flight `routePty` exec is spawned if the backend routes it to a PTY. Kept apart
   * from `pendingExecRequests` because clearing the screen drops the retry request but not the
   * command: a cleared pending block that turns out to need a terminal still opens one. Dropped
   * when the exec starts, routes, fails or completes.
   */
  const ptyRouteHandlers = new Map<string, PtyRouteHandler>();
  /** sm:* frames that beat the `sm:exec:started` naming their execution. */
  const earlyEvents = createEarlyExecutionEvents();
  /** Stop / Dismiss for every running block — see execution-stops.svelte.ts. */
  const stops = createExecutionStops(ctx, {
    cancelLaunch: (executionId) => cancelLaunch(executionId),
    forget: (executionId) => {
      pendingExecRequests.delete(executionId);
      earlyEvents.disown(executionId);
      endInlinePty(executionId);
    }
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
    clearTranscript(foregroundProcessId);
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
    return createPtyExecutionForProcess(foregroundProcessId, command, ptyInfo);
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
    return createPtyExecutionForProcess(target.processId, command, { ...ptyInfo, submittedAt: target.submittedAt });
  }

  /**
   * Same as {@link createPtyExecution} but targets an explicit process rather than
   * the active desktop's foreground one. Restore reattaches PTYs on every desktop,
   * including the ones that are not currently on screen.
   */
  function createPtyExecutionForProcess(
    processId: string,
    command: string,
    ptyInfo: { command?: string; args: string[]; psSessionId?: string; attachSessionId?: string; sessionManagerId?: string; cwd?: string; cwdOf?: string; respawnOf?: string; continueOf?: string; tileStart?: TileStart; submittedAt?: number; untyped?: true }
  ): string | null {
    const foregroundProcessId = processId;
    const ownerState = ctx.getProcessState(foregroundProcessId);
    if (!ownerState) return null;

    // Idempotent on attachSessionId. Restore calls this for every recorded terminal it verifies,
    // and it verifies more than once — a reload, then every reconnect that re-establishes the
    // session. Without this each pass appended a SECOND block bound to the same process, and the
    // newer one took the pipe over from the one the user was looking at.
    //
    // A block that SPAWNED its process carries no attachSessionId of its own until its
    // `process:spawned` stamps one, but it is already that process's terminal from the moment the
    // spawn is bound (the live inline session). Both count: matching only the stamp let a new
    // tile's first reconnect append a second block that stole the pipe from the first.
    if (ptyInfo.attachSessionId) {
      const target = ptyInfo.attachSessionId;
      const existing = ownerState.executions.find((e) =>
        ctx.getLiveInlinePtySession(e.id) === target
        || e.outputs.some((o) => o.type === 'pty' && o.attachSessionId === target));
      if (existing) {
        // Kept, not doubled — but after a reconnect its stream died with the old link, so the
        // block is asked to attach again (a no-op unless a reconnect expected it: pty-reattach.ts).
        ptyReattach.request(target);
        return existing.id;
      }
    }

    const now = new Date();
    const executionId = `pty-${crypto.randomUUID()}`;
    // The OWNER's session, not the active tab's: this is called for explicit processes (restore,
    // a command routed to the tab it was typed into) that need not be the one in front.
    const ownerSessionId = ctx.getDesktops()
      .flatMap((d) => d.processes)
      .find((p) => p.id === processId)?.sessionId;

    const execution: Execution = {
      id: executionId,
      command,
      sessionId: ownerSessionId ?? ctx.getActiveSessionId() ?? '',
      startTime: now,
      ...(ptyInfo.submittedAt !== undefined ? { submittedAt: new Date(ptyInfo.submittedAt) } : {}),
      // Every typed line carries when it was submitted (command-input/submit `submitTarget`).
      ...(ptyInfo.untyped || ptyInfo.submittedAt === undefined ? { untyped: true } : {}),
      outputs: [{
        type: 'pty' as const,
        command: ptyInfo.command,
        args: ptyInfo.args,
        psSessionId: ptyInfo.psSessionId,
        attachSessionId: ptyInfo.attachSessionId,
        sessionManagerId: ptyInfo.sessionManagerId,
        cwd: ptyInfo.cwd,
        ...(ptyInfo.respawnOf ? { respawnOf: ptyInfo.respawnOf } : {}),
        ...(ptyInfo.continueOf ? { continueOf: ptyInfo.continueOf } : {}),
        ...(ptyInfo.cwdOf ? { cwdOf: ptyInfo.cwdOf } : {}),
        ...(ptyInfo.tileStart ? { tileStart: ptyInfo.tileStart } : {})
      }]
    };

    ctx.updateProcessState(foregroundProcessId, (state) => {
      appendExecution(state, execution, holdsLiveInlinePty);
    });

    // Bind the execution to its owning process. Without this the PTY block is
    // unattributable — desktopStore.recordInlinePtySession() cannot tell which
    // desktop owns the terminal, so the session is never recorded for restore.
    ctx.setExecutionProcess(executionId, foregroundProcessId);

    if (ptyInfo.continueOf) rememberContinued(ptyInfo.continueOf);
    // A restart of what a stop or replace cut off runs now, not when the block is first on screen.
    if (ptyInfo.continueOf && !ptyInfo.attachSessionId && ptyInfo.sessionManagerId && ptyInfo.command) {
      ctx.spawnInlineNow?.(executionId, {
        sessionManagerId: ptyInfo.sessionManagerId,
        command: ptyInfo.command,
        args: ptyInfo.args,
        ...(ptyInfo.cwd ? { cwd: ptyInfo.cwd } : {}),
        continueOf: ptyInfo.continueOf
      });
    }

    return executionId;
  }

  /**
   * The terminal of a desktop-level PTY tile: a PTY block on the tile's own process tab.
   *
   * The ONE way a tile's terminal is made, for every path that shows one — creation (`/tile`,
   * createPtyProcess), a restore that finds the PTY alive (attach), and a restart after a daemon
   * restart (spawn). Each used to build its own block with its own idea of the argv, and they
   * drifted: restore attached with `args: []` and restart re-split a joined command line.
   *
   * With `attachSessionId` the block attaches to that daemon process. Without it the block's
   * InlinePtyTerminal spawns the tile's argv on mount — the only spawn a new tile gets — and the
   * spawn's `process:spawned` records the daemon linkage on the tile's desktop process
   * (desktopStore.recordInlinePtySession → bindDesktopPtyDaemon).
   */
  function createDesktopPtyTerminal(
    processId: string,
    tile: TileCommandSource,
    opts: { sessionManagerId: string; attachSessionId?: string; cwd?: string; cwdOf?: string; continueOf?: string; submittedAt?: number; untyped?: true; rerun?: true }
  ): string | null {
    const argv = tileArgv(tile);
    // The tile's process as this window sees it now, when it decides to start one: another window that decided the same
    // is given the one that was started first. Read here, not when the spawn goes out, which can be much later.
    const replaces = ctx.getDesktops().flatMap((d) => d.processes).find((p) => p.id === processId)?.daemonProcessId ?? opts.continueOf;
    return createPtyExecutionForProcess(processId, tileLabel(argv), {
      command: argv.command,
      args: argv.args,
      sessionManagerId: opts.sessionManagerId,
      ...(opts.cwd ? { cwd: opts.cwd } : {}),
      ...(opts.continueOf ? { continueOf: opts.continueOf } : {}),
      ...(opts.cwdOf ? { cwdOf: opts.cwdOf } : {}),
      ...(opts.submittedAt !== undefined ? { submittedAt: opts.submittedAt } : {}),
      ...(opts.untyped ? { untyped: true } : {}),
      ...(opts.attachSessionId
        ? { attachSessionId: opts.attachSessionId }
        : { tileStart: { startOf: processId, ...(replaces ? { replaces } : {}), ...(opts.rerun ? { rerun: true } : {}) } })
    });
  }

  /**
   * Renders a tombstone where a terminal used to be.
   *
   * A session lost to a daemon restart keeps its desktop linkage (see the restore path in
   * desktop.svelte.ts), but there is nothing live to attach to, so without this the pane simply
   * would not appear and the loss would still be invisible in the place the user is looking. The
   * block is closed immediately — it is a record of something that ended, not a running terminal.
   * Its line is information, not an error: nothing failed.
   */
  function createLostSessionExecution(
    processId: string,
    command: string,
    message: string,
    lostSessionId?: string,
    /**
     * Where the lost terminal ran, from its record (a tile's `startCwd`, an inline terminal's
     * attachment `cwd`) and the session manager its host answers under: the tombstone's header
     * shows the directory as the live block's did, home collapsed by that host's rules.
     */
    where?: { cwd?: string; sessionManagerId?: string }
  ): string | null {
    if (!ctx.getProcessState(processId)) return null;

    // One tombstone per lost session. A reconnect that re-verifies the same records — and a
    // retry of a verification that timed out — would otherwise stack a second identical block
    // on top of the first.
    if (lostSessionId) {
      const existing = ctx.getProcessState(processId)!
        .executions.find((e) => e.lostSessionId === lostSessionId);
      if (existing) return existing.id;
    }

    const now = new Date();
    const executionId = `lost-${crypto.randomUUID()}`;

    const execution = endedExecution({
      id: executionId,
      command,
      sessionId: ctx.getActiveSessionId() ?? '',
      startTime: now,
      outputs: [{ type: 'info', message }],
      notice: true,
      lostSessionId,
      ...(where?.sessionManagerId ? { sessionManagerId: where.sessionManagerId } : {}),
      ...(where?.cwd ? { renderState: { cwd: where.cwd } } : {})
    }, { endTime: now, reason: 'lost' });

    ctx.updateProcessState(processId, (state) => {
      appendExecution(state, execution, holdsLiveInlinePty);
    });
    ctx.setExecutionProcess(executionId, processId);

    return executionId;
  }

  /**
   * The user acknowledged a lost session: the tombstone goes, and the interruption store retires
   * the layout record behind it (`desktop:forgetAttachment`) so it is not reported again on the
   * next reload. Removing only the block would leave the record, and the next restore would draw
   * the tombstone straight back.
   */
  function dismissLostSession(lostSessionId: string) {
    for (const [processId] of ctx.processStateEntries()) {
      const state = ctx.getProcessState(processId);
      if (!state) continue;
      const doomed = state.executions.filter((e) => e.lostSessionId === lostSessionId);
      if (doomed.length === 0) continue;
      ctx.updateProcessState(processId, (s) => {
        s.executions = s.executions.filter((e) => e.lostSessionId !== lostSessionId);
      });
      for (const e of doomed) ctx.retireExecution(e.id);
    }
    interruptions.dismissSession(lostSessionId);
  }
  // A replace the user asked for restarts its casualties itself; a restart that started settles
  // its tombstone exactly as the marker's Restart does.
  interruptions.setLostSessionSettler((sessionId, cameBackAs, by, reopened) => {
    dismissLostSession(sessionId);
    if (cameBackAs && reopened) noteReopened(cameBackAs, reopened);
    else if (cameBackAs && by) noteCameBack(cameBackAs, CAME_BACK_NOTE[by]);
  });

  /** What the block of a shell that opened again after a restart of the computer says, with what ran in it. */
  function noteReopened(executionId: string, note: ReopenedNote) {
    const processId = ctx.getExecutionProcess(executionId);
    if (!processId) return;
    ctx.updateProcessState(processId, (s) => {
      const e = s.executions.find((x) => x.id === executionId);
      if (e) e.outputs = [...e.outputs, { type: 'info', message: note.message, ...(note.line ? { runAgain: note.line } : {}) }];
    });
  }

  /** "Run again": runs the line in its shell, once. Resolves what to tell the user when it was not typed. */
  async function runAgain(executionId: string): Promise<string | null> {
    const processId = ctx.getExecutionProcess(executionId);
    const block = processId ? ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId) : undefined;
    const line = block?.outputs.flatMap((o) => (o.type === 'info' && o.runAgain ? [o.runAgain] : []))[0];
    const session = ctx.getLiveInlinePtySession(executionId);
    if (!processId || !line || !session || block?.endTime) return null;
    const typed = await processStore.runCommand(session, line);
    if (!typed.ok) return notTypedText((typed.error.payload as { code?: string } | undefined)?.code, line);
    ctx.updateProcessState(processId, (s) => {
      const e = s.executions.find((x) => x.id === executionId);
      if (e) e.outputs = e.outputs.map((o) => (o.type === 'info' && o.runAgain ? { type: 'info', message: o.message } : o));
    });
    return null;
  }

  /** Says on the block in a stopped terminal's place how it came back: its conversation goes on, or it started again. */
  function noteCameBack(executionId: string, message: string) {
    const processId = ctx.getExecutionProcess(executionId);
    if (!processId) return;
    ctx.updateProcessState(processId, (s) => {
      const e = s.executions.find((x) => x.id === executionId);
      if (!e || e.outputs.some((o) => o.type === 'info' && o.message === message)) return;
      e.outputs = [...e.outputs, { type: 'info', message }];
    });
  }

  /**
   * A terminal block ended: its process exited (`pty-exit`), or the daemon that owned it is gone
   * (`lost` — a restart reported by the reconnect or the interruption path).
   */
  function completePtyExecution(
    executionId: string, exitCode: number | null | undefined, reason: EndReason = 'pty-exit', outcome?: RunOutcome
  ) {
    for (const [processId] of ctx.processStateEntries()) {
      const state = ctx.getProcessState(processId);
      if (!state) continue;
      const exec = state.executions.find(e => e.id === executionId);
      if (exec) {
        ctx.updateProcessState(processId, (s) => {
          const e = s.executions.find(e => e.id === executionId);
          if (e) endExecution(e, { exit: exitCode ?? undefined, reason, outcome });
        });
        return;
      }
    }
  }

  function createXtermSnapshot(
    desktopId: string,
    processId: string,
    command: string,
    duration: number,
    exitCode: number | null,
    ansiBuffer: string
  ) {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;

    const snapshot: DesktopOutputBlock = {
      id: crypto.randomUUID(),
      type: 'xterm-snapshot',
      processId,
      timestamp: new Date().toISOString(),
      snapshot: {
        command,
        duration,
        exitCode,
        ansiBuffer
      }
    };

    ctx.updateDesktop(desktopId, (d) => ({
      ...d,
      outputStream: [...d.outputStream, snapshot]
    }));
  }

  /**
   * Spawn (or refresh) the widget panel for an object the backend marked as widget-renderable.
   *
   * The binding is taken from the object itself: `sessionId` is the session that produced it, and
   * `RepoPath` is the working tree it describes at the moment it was produced. Neither is read from
   * the active desktop or the session's *current* cwd — those move, and a panel that followed them
   * would silently start reporting on a different repository under an unchanged title.
   *
   * So `git status`, `cd ../other`, `git status` yields two panels, not one that changed meaning.
   */
  /**
   * A row as the block shows it. The smart cd's jump to another host (smart-cd-jumps.ts) is handed to the console that
   * owns the process — which retargets it and runs the cd there — and shown as the one line saying where it went.
   */
  function rowOrJump(processId: string, data: ObjectData): TerminalOutput {
    const jump = jumpOf(data);
    if (!jump || !requestSmartCdJump(processId, data)) return { type: 'object', data };
    return { type: 'text', block: { content: `\u2192 ${jump.display}`, stream: 'stdout', timestamp: new Date().toISOString() } };
  }

  function spawnWidgetPanel(sessionId: string, processId: string, object: ObjectData, executionId?: string | null): void {
    const kind = object.widget;
    if (!kind) return;

    const repoPath = object.properties?.RepoPath;
    // Without a repo path there is nothing to pin the panel to, and pinning it to the session's
    // live cwd is exactly the bug this avoids. Render it inline only.
    if (typeof repoPath !== 'string' || repoPath.length === 0) return;

    // Tab or detached: a command still running on a detached desktop keeps its panels.
    const owner = ctx.ownerOf(processId);
    if (!owner) return;

    const target = { sessionManagerId: sessionId, repoPath };
    const data = object.properties ?? {};
    // The durable half of the binding is `processId`: a session manager id is minted per connect, the process
    // id is persisted by the layout, so restore re-derives the session from the process.
    const panel = kind === 'gitHistory'
      // Show-GitHistory names only what to show; the panel fetches it, and one already open keeps its contents meanwhile.
      ? widgetPanelStore.open(owner.desktopId, kind, target, panelKinds.argsOf(kind, data), processId)
      : widgetPanelStore.spawnOrRefresh(owner.desktopId, kind, target, data, processId);
    // The view the user's own line opened: in front also when the pane has shown this panel before.
    const asked = executionId && ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId)?.enhanced;
    if (asked) paneTabs.select(owner.desktopId, processId, widgetTabKey(panel.id));
  }

  /**
   * Draws a command's open prompt in its block: the store learns the question, and the block a record naming it — once,
   * however often the daemon or a reload's list reports it.
   */
  function showPrompt(processId: string, wire: ConsolePromptWire,
      append: (items: TerminalOutput[]) => void = (items) => ctx.appendOutputToExecution(processId, wire.executionId, items)) {
    const known = consolePrompts.get(wire.promptId);
    consolePrompts.opened(wire);
    if (known) return;
    const exec = ctx.getProcessState(processId)?.executions.find((e) => e.id === wire.executionId);
    if (!exec || exec.outputs.some((o) => o.type === 'prompt' && o.promptId === wire.promptId)) return;
    append([{ type: 'prompt', promptId: wire.promptId }]);
    flushSync();
  }

  /**
   * After a reload bound a command still running on `sessionManagerId`, draws the prompts it is still waiting on
   * (`sm:list-prompts`). Nothing open, or a daemon that predates prompts: nothing drawn.
   */
  async function restorePrompts(sessionManagerId: string): Promise<void> {
    const outcome = await tryRequest<{ prompts?: ConsolePromptWire[] }>('sm:list-prompts', { sessionManagerId },
      { resultTypes: ['sm:prompts'] });
    if (!outcome.ok || !Array.isArray(outcome.value.prompts)) return;
    for (const p of outcome.value.prompts) {
      const processId = ctx.getExecutionProcess(p.executionId);
      if (processId) showPrompt(processId, { ...p, sessionId: p.sessionId ?? sessionManagerId });
    }
  }

  /** Subscribe to terminal:* message events. Returns unsub functions. */
  function subscribeTerminalEvents(): (() => void)[] {
    const unsubs: (() => void)[] = [];

    // --- Streamed-output coalescing ----------------------------------------
    // A single command can stream hundreds of output/object messages (e.g. `ls`
    // of a large directory streams one sm:object per entry). Appending each one
    // immediately is O(n²): appendOutputToExecution copies the whole outputs
    // array per item AND triggers a full reactive re-render of the execution
    // list each time — which freezes the tab for big listings. Coalesce items
    // per execution and flush once per animation frame so a burst collapses into
    // a handful of appends. Completion flushes synchronously (see flushExecution).
    const outputBuffers = new Map<string, { processId: string; items: TerminalOutput[] }>();
    let flushScheduled = false;
    let flushHandle: ReturnType<typeof requestAnimationFrame> | null = null;
    let flushTimer: ReturnType<typeof setTimeout> | null = null;

    // A hidden/minimized window never runs requestAnimationFrame, so rAF-only batching let
    // outputBuffers grow unbounded until sm:complete finally flushed it — a long streaming
    // command left running in a backgrounded window accumulated its entire output in memory.
    const HIDDEN_FLUSH_INTERVAL_MS = 250;
    // Independent of visibility: a single burst this large forces an immediate flush rather than
    // waiting for the next frame/timer tick, so a hot loop cannot outrun the batching window.
    const FORCE_FLUSH_ITEM_THRESHOLD = 500;

    function totalBufferedItems(): number {
      let n = 0;
      for (const buf of outputBuffers.values()) n += buf.items.length;
      return n;
    }

    function clearPendingFlush() {
      if (flushHandle !== null) { cancelAnimationFrame(flushHandle); flushHandle = null; }
      if (flushTimer !== null) { clearTimeout(flushTimer); flushTimer = null; }
      flushScheduled = false;
    }

    function flushOutputBuffers() {
      // Whichever of the two arms fired, the sibling is now moot — cancel it so a late
      // timer does not run an empty flush (and a rAF that fires while hidden does not
      // leave the fallback armed).
      clearPendingFlush();
      if (outputBuffers.size === 0) return;
      const buffers = [...outputBuffers.entries()];
      outputBuffers.clear();
      for (const [executionId, buf] of buffers) {
        if (buf.items.length) ctx.appendOutputToExecution(buf.processId, executionId, coalesceText(buf.items));
      }
    }

    function scheduleFlush() {
      if (flushScheduled) return;
      flushScheduled = true;
      // Arm BOTH. A rAF scheduled while visible never fires if the window hides before the
      // frame — and with nothing else armed, output then waited for the 500-item force
      // threshold or completion. The timer is the fallback for exactly that case; the rAF
      // keeps the visible path frame-aligned, and whichever fires first cancels the other.
      flushHandle = requestAnimationFrame(flushOutputBuffers);
      flushTimer = setTimeout(flushOutputBuffers, HIDDEN_FLUSH_INTERVAL_MS);
    }

    function bufferOutput(processId: string, executionId: string, items: TerminalOutput[]) {
      const buf = outputBuffers.get(executionId);
      if (buf) { for (const it of items) buf.items.push(it); }
      else outputBuffers.set(executionId, { processId, items: [...items] });
      if (totalBufferedItems() >= FORCE_FLUSH_ITEM_THRESHOLD) {
        clearPendingFlush();
        flushOutputBuffers();
        return;
      }
      scheduleFlush();
    }

    // Flush one execution's buffered output immediately, preserving order before
    // its completion is applied so the finished block shows all its output.
    function flushExecution(executionId: string) {
      const buf = outputBuffers.get(executionId);
      if (!buf) return;
      outputBuffers.delete(executionId);
      if (buf.items.length) ctx.appendOutputToExecution(buf.processId, executionId, coalesceText(buf.items));
    }

    unsubs.push(() => {
      clearPendingFlush();
      outputBuffers.clear();
    });

    unsubs.push(
      on<Parameters<typeof outputCleared>[0]>('sm:output-cleared', outputCleared),

      on<TerminalClearPayload>('terminal:clear', (payload) => {
        // Through clearTranscript, which owns the flushSync (see .claude/rules/flush-sync.md —
        // without it `cls` looked like it did nothing). It folds the view and ends nothing: the
        // `cls` block itself (named by executionId) folds with the rest.
        //
        // `sessionId` here is a SESSION-MANAGER id: SmHandler answers `cls` with the manager the
        // `sm:exec` named. Looking it up only as a terminal session id never matched, so every
        // `cls` fell through to the foreground process — the wrong tab whenever the user had
        // switched away before the reply. The session-id lookup is kept for a legacy sender.
        // A clear we still cannot map must clear the terminal the user is looking at rather
        // than silently do nothing, so an unmapped or absent id falls back to the foreground.
        const processId = processForClear(payload);
        if (!processId) return;
        clearTranscript(processId, payload?.executionId);
      })
    );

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

    // sm:* handlers — route session-manager execution output to the same pipeline
    unsubs.push(
      on<SmOutputPayload>('sm:output', function onSmOutput(payload) {
        // A dismissed block's late frames are not applied — see dismissExecution.
        if (stops.isDismissed(payload.executionId)) return;
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmOutput(payload));
        bufferOutput(processId, payload.executionId, [textRecord(payload.output)]);
      })
    );

    // sm:outputs — the same lines in batches: one frame is one place in the execution's order, held or buffered whole,
    // as sm:objects is. `1..10000 | % { "line $_" }` used to be 10,000 sm:output frames on every hop.
    unsubs.push(
      on<SmOutputsPayload>('sm:outputs', function onSmOutputs(payload) {
        if (!payload.executionId || !Array.isArray(payload.outputs) || payload.outputs.length === 0) return;
        if (stops.isDismissed(payload.executionId)) return;
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmOutputs(payload));
        bufferOutput(processId, payload.executionId, payload.outputs.map((block) => ({ type: 'text' as const, block })));
      })
    );

    unsubs.push(
      on<SmObjectPayload>('sm:object', function onSmObject(payload) {
        if (stops.isDismissed(payload.executionId)) return;
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmObject(payload));
        bufferOutput(processId, payload.executionId, [rowOrJump(processId, payload.data)]);
        spawnWidgetPanel(payload.sessionId, processId, payload.data, payload.executionId);
      })
    );

    // sm:objects — a batch of an execution's rows, in order (the daemon's ObjectRowBatch: a 10,000-entry `ls` used to
    // be 10,000 sm:object frames on every hop). One frame is one place in the execution's order, so it is held or
    // buffered whole, exactly as a single row is. Its shared column/action lists are put back on each row first
    // (expandObjectsBatch), so nothing past this line sees the wire's shape.
    unsubs.push(
      on<SmObjectsPayload>('sm:objects', function onSmObjects(payload) {
        if (!payload.executionId || !Array.isArray(payload.data) || payload.data.length === 0) return;
        if (stops.isDismissed(payload.executionId)) return;
        perfCommandFirstOutput(payload.executionId);
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmObjects(payload));
        const rows = expandObjectsBatch(payload);
        bufferOutput(processId, payload.executionId, rows.map((data) => rowOrJump(processId, data)));
        for (const data of rows) spawnWidgetPanel(payload.sessionId, processId, data, payload.executionId);
      })
    );

    /**
     * `sm:xray` — what each stage of the command's pipeline emitted, sent once before its `sm:complete`. Kept on
     * the execution (the strip above the result reads it), held like any frame that beats its exec:started.
     */
    unsubs.push(
      on<SmXrayPayload>('sm:xray', function onSmXray(payload) {
        if (!payload.executionId || !Array.isArray(payload.stages)) return;
        if (stops.isDismissed(payload.executionId)) return;
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmXray(payload));
        ctx.updateProcessState(processId, (state) => {
          const exec = state.executions.find((e) => e.id === payload.executionId);
          if (exec) exec.xray = { stages: payload.stages, limits: payload.limits };
        });
        flushSync();
      })
    );

    /**
     * `sm:terminal` — a program of a running command needs a terminal (`htop`, `vim`, the `htop` of
     * `clear && htop`). The daemon opened one for the command as a process of its session and runs every
     * such program of the command on it; the block shows it inline, in order with the command's other
     * output, attached rather than spawned. Its process exits when the command ends.
     */
    unsubs.push(
      on<{ sessionId: string; executionId: string; processId: string }>('sm:terminal', function onSmTerminal(payload) {
        if (!payload.executionId || !payload.processId) return;
        if (stops.isDismissed(payload.executionId)) return;
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmTerminal(payload));
        // Adopt before rendering: this page never spawned it, so without an entry its input, resize
        // and kill would route to the default session manager rather than the command's host.
        const command = ctx.getProcessState(processId)?.executions
          .find((e) => e.id === payload.executionId)?.command ?? '';
        processStore.adoptProcess(payload.processId, payload.sessionId, command);
        // Where the command ran: the session's directory now, while the command holds it. A terminal
        // born this way (an alias like `cdsp` for claude) had no recorded directory, so its tile and
        // its Desktops row had no project to name and fell back to the raw command line.
        const env = environmentStore.getSessionInfo(payload.sessionId);
        bufferOutput(processId, payload.executionId, [{
          type: 'pty',
          command,
          args: [],
          ...(env?.cwd ? { cwd: env.cwd } : {}),
          ...(env?.cwd && env.repo ? { repo: env.repo } : {}),
          attachSessionId: payload.processId,
          sessionManagerId: payload.sessionId,
          // The user's command started it: it may take the keyboard, as a spawned TUI does.
          fromCommand: true
        }]);
      })
    );

    /**
     * `sm:prompt-opened` — the running command asked the user something (Read-Host, Get-Credential, -Confirm). The
     * question goes into the store, and the block gets a record naming it, in order with the command's other output,
     * where it is answered inline. Held like any frame that beats its exec:started.
     */
    unsubs.push(
      on<{ sessionId: string; executionId: string; prompt: ConsolePromptWire }>('sm:prompt-opened', function onPromptOpened(payload) {
        if (!payload?.executionId || !payload.prompt?.promptId) return;
        if (stops.isDismissed(payload.executionId)) return;
        const processId = ctx.getExecutionProcess(payload.executionId);
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onPromptOpened(payload));
        // Behind the output the command wrote before it asked (Write-Host "…"; Read-Host): buffered, then flushed now,
        // so the question is on screen at once and in its place.
        showPrompt(processId, { ...payload.prompt, sessionId: payload.prompt.sessionId ?? payload.sessionId }, (items) => {
          bufferOutput(processId, payload.executionId, items);
          flushExecution(payload.executionId);
        });
      })
    );

    /** `sm:prompt-closed` — answered (here or elsewhere), cancelled, timed out, or the command stopped. */
    unsubs.push(
      on<{ promptId: string; outcome: ConsolePromptOutcome; display?: string }>('sm:prompt-closed', (payload) => {
        if (!payload?.promptId) return;
        consolePrompts.closed(payload.promptId, payload.outcome, payload.display);
      })
    );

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
        clearedPending.delete(executionId);
        pendingExecRequests.delete(executionId);
        ptyRouteHandlers.delete(executionId);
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
    unsubs.push(() => clearedPending.clear());
    unsubs.push(() => ptyRouteHandlers.clear());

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

    /**
     * An error on a RUNNING command is one more line of its output, and `sm:complete` closes the
     * block. An error on a command that never started — the GUI could not reach the bridge, or
     * the rebind failed — is the whole outcome: nothing else will arrive. Left open, the block
     * showed the error with no result for good, and its id stayed at the head of the pending
     * queue, where the next id-less `started` would have renamed it into another command.
     */
    function reportExecError(processId: string, executionId: string, message: string) {
      bufferOutput(processId, executionId, [{ type: 'error', message }]);
      if (!ctx.getProcessState(processId)?.pendingCommandQueue.includes(executionId)) return;
      // Settled by the failure: a Stop pressed while it was pending has nothing left to cancel.
      stops.onSettled(executionId);
      flushExecution(executionId);
      ctx.updateProcessState(processId, (state) => {
        state.pendingCommandQueue = state.pendingCommandQueue.filter((id) => id !== executionId);
        const exec = state.executions.find((e) => e.id === executionId);
        if (exec && !exec.endTime) endExecution(exec, { exit: 1, reason: 'failed-start' });
      });
      ctx.deleteExecutionProcess(executionId);
      flushSync();
    }

    unansweredLost = () => {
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
    };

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
        pendingExecRequests.delete(payload.executionId);
        // A block without a route would never have a held event replayed: the turn knows its process, so it
        // still learns how the command ended. A docked one has neither block nor turn here any more: the
        // console whose shell it held is the one it ends on.
        const processId = ctx.getExecutionProcess(payload.executionId) ?? holderOf(payload.executionId) ?? turn?.processId;
        if (!processId) return void earlyEvents.hold(payload.executionId, () => onSmComplete(payload));

        // Drain any buffered streamed output before applying completion so the
        // finished block renders all of its output.
        flushExecution(payload.executionId);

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
    clearFinishedOutput,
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
    createPtyExecutionForProcess,
    createDesktopPtyTerminal,
    createLostSessionExecution,
    dismissLostSession,
    noteReopened,
    runAgain,
    completePtyExecution,
    createXtermSnapshot,
    subscribeTerminalEvents,
    /**
     * An execution was bound to its process by something other than `sm:exec:started` — restore
     * binding a command still running across the reload. Replays the frames held for it.
     */
    releaseEarlyEvents: (executionId: string) => earlyEvents.release(executionId),
    /** The page's link to the backend dropped: no answer comes for a command sent on it and not named yet, so its block ends. */
    settleUnanswered: () => unansweredLost(),
    restorePrompts,
    /** Ends the live inline PTY a block holds (kill + forget its record) — see removeExecutions. */
    endInlinePty,
    /** The bar's "Last cd failed. Start … anyway?" answered: Start (see confirmLaunch) or Cancel (cancelLaunch). */
    confirmLaunch,
    cancelLaunch,
    /** A re-initialize: nothing this module holds per execution survives it. */
    reset() {
      launchConfirms.reset();
      pendingExecRequests.clear();
      ptyRouteHandlers.clear();
      clearedPending.clear();
    },
    /** Test seam: the retry map is private, and its leaks are inert to every public flow
     *  until the map has grown for the page's whole life. Same contract as the daemon's
     *  ClientDisconnectObservedForTest. */
    pendingExecRequestCountForTest: () => pendingExecRequests.size,
    /** Test seam: the same, for the PTY-route handlers of in-flight `routePty` execs. */
    ptyRouteHandlerCountForTest: () => ptyRouteHandlers.size
  };
}
