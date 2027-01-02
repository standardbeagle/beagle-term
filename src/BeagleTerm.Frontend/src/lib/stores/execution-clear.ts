import { on } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { notificationStore } from '$lib/stores/notifications.svelte';
import type { Execution, TerminalClearPayload } from '$lib/types';
import type { DesktopContext } from './desktop-shared';
import { endingOf } from './desktop-shared';
import { keepsThroughClear, withClearedCommands } from '$lib/utils/console-clear';
import type { ExecutionActionDeps } from './execution-actions.svelte';

/** Clearing a console: what leaves the page and its hosts, and what stays because it still runs (utils/console-clear.ts). */
export function createExecutionClear(
  ctx: DesktopContext,
  shells: ExecutionActionDeps,
  holdsLiveInlinePty: (executionId: string) => boolean,
  removeExecutions: (processId: string, keep: (execution: Execution) => boolean) => void
) {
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
    if (!shells.dockTerminal || ctx.ownerOf(processId)?.process.type === 'pty') return;
    // Copied: docking takes the block out of the list.
    const live = (ctx.getProcessState(processId)?.executions ?? [])
      .filter((e) => !e.endTime && ctx.getLiveInlinePtySession(e.id) !== undefined)
      .map((e) => e.id);
    for (const id of live) shells.dockTerminal(id);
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
      ...(shells.machineShells?.(processId) ?? []).map((m) => ({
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

  /** A clear the host asks for or reports. Returns unsub functions. */
  function subscribe(): (() => void)[] {
    return [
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
    ];
  }

  return { clearTranscript, clearFinishedOutput, subscribe };
}
