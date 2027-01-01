/**
 * Brings back what a console's transcript held: the commands that ran there, from the daemon's history, and the inline
 * terminals recorded against it, each verified against the daemon that owns it.
 */
import type { ResumeTarget } from './resume-records';
import { flushSync } from 'svelte';
import { on } from '$lib/stores/messages';
import { withClearedCommands } from '$lib/utils/console-clear';
import { interruptions, lostSessionLine } from '$lib/stores/interruptions.svelte';
import { describeGone } from '$lib/utils/gone-work';
import { pressRunsAgain } from '$lib/utils/run-again';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { hostKeyOfSessionManager } from '$lib/stores/host-recovery.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { taskStore } from '$lib/stores/tasks.svelte';
import { restoreResults } from '$lib/stores/restore-results.svelte';
import { turnIndex, commandWorkKey, ptyWorkKey } from '$lib/stores/turn-index.svelte';
import type { Desktop } from '$lib/types/desktop';
import type { Execution } from '$lib/types';
import { type RecordedPtySession, endExecution, releaseShell, type TabState } from './desktop-shared';
import { unverifiedReason, verdictFor, verifyRecords, type RestoreVerdicts } from './restore-verdict';
import { parseContinuable, parseResumable, recordArgv, returnsBy, type Continuable } from '$lib/utils/process-resume';
import { restartNeedsChoice } from './restart-cwd';
import { consoleStore } from './console.svelte';
import { appendCappedOutputs, totalOf } from './execution-output-cap';
import {
  rebuildExecutionsFromHistory, isStillRunning, clearedCommandsOf, clearedExecutionsOf, clearedThroughOf,
  type HistoryEntryWire, type HistoryRecoveryWire
} from '$lib/utils/transcript-restore';
import type { RestoreDeps, RecordedByDesktop } from './desktop-restore';
import type { RestoreWork } from './restore-work';
import { drawSafely } from './restore-connects';
import type { AgentRestore } from './restore-agents';

/** Where a restart opens: after a restart of the computer the folder the daemon says it was in, else the recorded start. */
export function whereNow(lost: Continuable | undefined, recorded: string | null | undefined): string | undefined {
  return (lost?.gone ? lost.cwd || recorded : recorded || lost?.cwd) || undefined;
}

/** What the block standing in for a lost terminal says. */
export function lostText(lost: Continuable | undefined, sessionManagerId: string, command: string | null | undefined, runsAgain: boolean): string {
  return lost?.gone
    ? `${describeGone(lost.gone, hostKeyOfSessionManager(sessionManagerId))} — ${command || 'session'}`
    : lostSessionLine(command ?? '', runsAgain);
}

export type TranscriptRestore = ReturnType<typeof createTranscriptRestore>;

export function createTranscriptRestore(deps: RestoreDeps, { work, recordedByDesktop, agents, tidySpares }: {
  work: RestoreWork; recordedByDesktop: RecordedByDesktop; agents: AgentRestore; tidySpares(cliId: string): void;
}) {
  const { ctx, exec, trackUntilFired } = deps;
  const { listRequest } = work;
  const { shellOfRecord, queueAgentRestores } = agents;

  /**
   * Execution ids of the inline PTY blocks restore itself rendered (reattached terminals). Like a
   * tombstone, such a block is restore's own doing, not something the user put in the transcript,
   * so the history fill must not read it as "the user has already typed here" — the pane that
   * still holds a live terminal is exactly the one whose history matters.
   */
  const restoredPtyExecutionIds = new Set<string>();
  ctx.onRetireExecution((executionId) => { restoredPtyExecutionIds.delete(executionId); });

  /**
   * A CLI machine shell's history joins the CLI's list (docs/features/cli.md): each command keeps its machine and the
   * CLI order its daemon stored with it. Only commands the CLI does not already show are added; nothing is replaced.
   * One still running is bound as a restored tab's is, and the terminals and chats recorded as the shell's come back in
   * the CLI, attached through the shell's session.
   */
  consoleStore.onShellSettled((shellId) => {
    const info = consoleStore.shellInfo(shellId);
    if (!info?.sessionManagerId) return;
    const sessionManagerId = info.sessionManagerId;
    const desktopId = ctx.ownerOf(info.cliId)?.desktopId;
    if (desktopId) {
      // The panels and tasks of this shell, as for a tab that connected (connectProcess).
      drawSafely(() => widgetPanelStore.bindSession(desktopId, shellId, sessionManagerId));
      drawSafely(() => taskStore.bindOwner(desktopId, shellId, sessionManagerId));
    }
    bringBackShellWork(shellId, info.cliId, sessionManagerId);
    const seen = noteCompletions(sessionManagerId);
    listRequest<{ entries: HistoryEntryWire[] | null; recovered?: HistoryRecoveryWire | null; clearedThroughSeq?: number | null; clearedExecutionIds?: string[] | null; clearedCommands?: string[] | null }>(
      'sm:get-history', 'sm:history', ['sm:error'], { sessionManagerId }, sessionManagerId, (outcome) => {
        seen.stop();
        tidySpares(info.cliId);
        if (!outcome.ok) return;
        recallCleared(info.cliId, clearedCommandsOf(outcome.value), info.hostKey);
        if (!Array.isArray(outcome.value.entries) || outcome.value.entries.length === 0) return;
        const rebuilt = rebuildExecutionsFromHistory(outcome.value.entries, sessionManagerId, sessionManagerId,
          outcome.value.recovered, clearedThroughOf(outcome.value), clearedExecutionsOf(outcome.value));
        let bound: string[] = [];
        let standIns: string[] = [];
        ctx.updateProcessState(info.cliId, (state) => {
          endCutOffCommands(state, rebuilt);
          const have = new Set(state.executions.map((e) => e.id));
          const added = rebuilt.filter((e) => !have.has(e.id)).map((e): Execution =>
            ({ ...e, hostKey: info.hostKey, ...(e.consoleSeq ? {} : { orderApproximate: true }) }));
          bound = bindStillRunning(state, info.cliId, sessionManagerId, added, seen.completed);
          for (const e of added) joinedExecutionIds.add(e.id);
          standIns = dropStandIns(state, added, bound);
          state.executions.push(...added);
        });
        for (const id of standIns) ctx.retireExecution(id);
        enterBound(info.cliId, sessionManagerId, rebuilt, bound);
        flushSync();
      });
  });

  /** Executions that came from a machine shell's history: not the user's in this page, so the CLI's own still fills in. */
  const joinedExecutionIds = new Set<string>();
  /** Machine shells whose recorded chats were asked for: once per page, as for a tab. */
  const shellAgentsQueued = new Set<string>();

  function bringBackShellWork(shellId: string, cliId: string, sessionManagerId: string) {
    const desktopId = ctx.ownerOf(cliId)?.desktopId;
    const recorded = desktopId ? recordedByDesktop.get(desktopId) : undefined;
    if (!desktopId || !recorded) return;
    const inCli = <T extends { ownerProcessId?: string | null }>(records: T[]): T[] =>
      records.filter((r) => shellOfRecord(r) === shellId).map((r) => ({ ...r, ownerProcessId: cliId }));
    const ptys = inCli(recorded.ptys);
    if (ptys.length > 0) reattachPtySessions(cliId, sessionManagerId, ptys, false, desktopId);
    if (shellAgentsQueued.has(shellId)) return;
    shellAgentsQueued.add(shellId);
    queueAgentRestores(desktopId, cliId, inCli(recorded.agents), sessionManagerId);
  }

  /** Completions of a session's commands while its history is on its way: they reach a page that has no block for them yet. */
  function noteCompletions(sessionManagerId: string): { completed: Map<string, number>; stop: () => void } {
    const completed = new Map<string, number>();
    const stop = trackUntilFired(on<{ sessionId?: string; executionId?: string; exitCode?: number }>('sm:complete', (p) => {
      if (p.sessionId === sessionManagerId && p.executionId) completed.set(p.executionId, p.exitCode ?? 0);
    }));
    return { completed, stop };
  }

  /**
   * The commands of a history that are still running, bound as the live executions they are — routed, so the rest of
   * their output and their completion land on their blocks, and active, so Ctrl+C has an execution id to cancel. One
   * that ended meanwhile is ended. Answers the ids bound.
   */
  function bindStillRunning(state: Pick<TabState, 'activeExecutionIds' | 'heldShells'>, processId: string, sessionManagerId: string,
    executions: readonly Execution[], completed: ReadonlyMap<string, number>): string[] {
    const bound: string[] = [];
    for (const e of executions) {
      if (!isStillRunning(e)) continue;
      const exitCode = completed.get(e.id);
      if (exitCode !== undefined) {
        // Ended while the page was reloading: a hydration, not a live transition.
        endExecution(e, { exit: exitCode, reason: 'complete', hydrating: true });
        continue;
      }
      ctx.setExecutionProcess(e.id, processId);
      if (!state.activeExecutionIds.includes(e.id)) state.activeExecutionIds.push(e.id);
      releaseShell(state, e.id);
      bound.push(e.id);
      // Its terminal, as `sm:terminal` adopts it live: this page never spawned it, so without
      // an entry its input, resize and kill would route to the default session manager.
      for (const o of e.outputs) {
        if (o.type === 'pty' && o.attachSessionId) processStore.adoptProcess(o.attachSessionId, sessionManagerId, e.command);
      }
    }
    return bound;
  }

  /**
   * A command's terminal (`sm:terminal`) is recorded twice: as an inline-PTY attachment, which reattach may already have
   * drawn as a block of its own, and in the history, inside the command that opened it. The command's block is the real
   * one — its completion lands on it — so restore's stand-in goes, and the terminal shows once. Dropping the stand-in only
   * detaches its view; the rebuilt block attaches the same process. (History first, reattach finds the command's block
   * by the process id and draws nothing.) Answers the blocks dropped, for the caller to retire.
   */
  function dropStandIns(state: { executions: Execution[]; activeExecutionIds: string[] }, rebuilt: readonly Execution[],
    bound: readonly string[]): string[] {
    const held = new Set(rebuilt.filter((e) => bound.includes(e.id)).flatMap((e) =>
      e.outputs.flatMap((o) => (o.type === 'pty' && o.attachSessionId ? [o.attachSessionId] : []))));
    const gone = new Set(state.executions.filter((e) => restoredPtyExecutionIds.has(e.id)
      && e.outputs.some((o) => o.type === 'pty' && !!o.attachSessionId && held.has(o.attachSessionId))).map((e) => e.id));
    if (gone.size > 0) {
      state.executions = state.executions.filter((e) => !gone.has(e.id));
      state.activeExecutionIds = state.activeExecutionIds.filter((id) => !gone.has(id));
    }
    return [...gone];
  }

  /** What follows once the blocks of {@link bindStillRunning} exist: their turns, the output held for them, their questions. */
  function enterBound(processId: string, sessionManagerId: string, executions: readonly Execution[], bound: readonly string[]) {
    // Live turns again — entered, not started: nothing ends or begins on a restore.
    const desktopId = ctx.ownerOf(processId)?.desktopId;
    if (desktopId && bound.length > 0) {
      turnIndex.hydrate(executions.filter((e) => bound.includes(e.id)).map((e) => ({
        workKey: commandWorkKey(processId, e.id), executionId: e.id, processId, desktopId,
        command: e.command, startedAt: e.startTime.getTime(), pty: false
      })));
    }
    // Output produced while the reply was in flight had no route and was held; the start that normally releases held
    // frames (`sm:exec:started`) never comes for a restored command. Released after the block exists, in order.
    for (const id of bound) exec.releaseEarlyEvents(id);
    // It may be waiting on a question (Read-Host), asked of the page that went: ask the daemon which are open.
    if (bound.length > 0) void exec.restorePrompts?.(sessionManagerId);
  }

  /** Commands whose output was cleared come back for recall only, ahead of what the page has cleared since. */
  function recallCleared(processId: string, commands: string[], hostKey?: string) {
    if (commands.length === 0) return;
    ctx.updateProcessState(processId, (state) => {
      const here = state.clearedCommands ?? [];
      const mine = here.filter((c) => c.hostKey === hostKey);
      const known = new Set(mine.map((c) => c.command));
      state.clearedCommands = withClearedCommands(commands.filter((c) => !known.has(c)).map((command) => ({ command, ...(hostKey ? { hostKey } : {}) })), here);
    });
  }

  /**
   * Refills a restored PowerShell tab's transcript from the daemon's console history.
   *
   * The runspace reattach brings back the session's variables and cwd; this brings back the
   * visible record of what ran there — commands, their rich output, exit codes — which
   * previously existed only server-side, so every reload opened onto a blank scrollback.
   *
   * Fills only a transcript the USER has not written to: by the time a slow reply lands the user
   * may have run something, and history must never clobber the present. Blocks restore rendered
   * itself — a tombstone, a reattached terminal — are not the user's (see `isRestoreOwnBlock`).
   *
   * A correlated request with a silence deadline, through the same `listRequest` the liveness
   * lists use. `SmHandler.HandleSmGetHistoryAsync` echoes the request's ids on `sm:history` and on
   * `sm:error`, so the correlated half settles on either and on silence; the uncorrelated half is
   * only the fallback for a host that predates the echo (it accepts a reply carrying no id at
   * all). A failure leaves the tab as it already was — history is a record of the past, and not
   * getting it deletes nothing.
   */
  function restoreTranscript(processId: string, sessionManagerId: string) {
    // A command still running when the history was read comes back open (see `isStillRunning`).
    // If it finishes while the reply is in flight, its `sm:complete` reaches a page that has no
    // block for it yet and is dropped — and the block would then wait for a completion that has
    // already gone by. Remember the completions seen meanwhile and apply them with the history.
    // Dropped by the settle below (the request ends on a reply, an error, silence or a dropped
    // link), or by a cleanup, which ends the request without one.
    const seen = noteCompletions(sessionManagerId);
    restoreResults.begin(processId);

    listRequest<{
      sessionManagerId?: string | null;
      entries: HistoryEntryWire[] | null;
      recovered?: HistoryRecoveryWire | null;
      clearedThroughSeq?: number | null;
      clearedExecutionIds?: string[] | null;
    }>('sm:get-history', 'sm:history', ['sm:error'], { sessionManagerId }, sessionManagerId,
    (outcome) => {
      seen.stop();
      if (!outcome.ok) {
        console.warn('[desktop] could not restore console history:', outcome.message);
        // What restore could not learn is said, never guessed (restore-results.svelte.ts).
        restoreResults.settle(processId, { kind: 'unresolved', reason: 'history-failed' });
        return;
      }
      /** Still-running executions the fill bound to this process. */
      const bound: string[] = [];
      /** Restore's own terminal blocks the history showed inside their command (below). */
      const supersededStandIns: string[] = [];
      const payload = outcome.value;
      const settleHistory = (executions: readonly Execution[]) => {
        const ended = new Map<string, { exit?: number }>();
        const running: string[] = [];
        for (const e of executions) {
          const key = commandWorkKey(processId, e.id);
          if (isStillRunning(e)) running.push(key);
          else ended.set(key, { exit: e.exitCode });
        }
        restoreResults.settle(processId, { kind: 'history-hydrated', ended, running });
      };
      if (!Array.isArray(payload.entries) || payload.entries.length === 0) {
        settleHistory([]);
        return;
      }

      // `recovered` names the entries a previous daemon persisted; the executions rebuilt from
      // those are marked so the transcript shows where the restart fell. What an older window or
      // daemon only marked as cleared is left out here (console-clear.ts).
      const rebuilt = rebuildExecutionsFromHistory(
        payload.entries, sessionManagerId, sessionManagerId, payload.recovered, clearedThroughOf(payload),
        clearedExecutionsOf(payload));
      if (rebuilt.length === 0) {
        settleHistory([]);
        return;
      }

      ctx.updateProcessState(processId, (state) => {
        endCutOffCommands(state, rebuilt);
        // "Empty" means nothing the USER put here. A tombstone for a session the daemon restart
        // took, and a terminal restore reattached, are restore's own doing, and both land before
        // this reply — the list is asked first. Counting them refused history to exactly the
        // panes that most need it: after a restart (the daemon persisted it for this), and on
        // any desktop still running a terminal. History goes ahead of them: what ran, then
        // what is still running or was lost.
        if (state.executions.some((e) => !isRestoreOwnBlock(e) && !joinedExecutionIds.has(e.id))) return;

        // The command that was running across the reload is still running: the manager kept its
        // id through the reattach and its notifications follow this client. Bind it as the live
        // execution it is — routed, so the rest of its output and its completion land on this
        // block, and active, so Ctrl+C has an execution id to cancel. Bound here, inside the
        // fill, so a refused fill never leaves a route to a block that does not exist.
        bound.push(...bindStillRunning(state, processId, sessionManagerId, rebuilt, seen.completed));
        supersededStandIns.push(...dropStandIns(state, rebuilt, bound));
        state.executions = [...rebuilt, ...state.executions];
      });
      // Their routes, live-session entries and turns go with them (a turn is re-entered below,
      // under the command, as it was live). Retiring never kills: the process is the daemon's.
      for (const id of supersededStandIns) ctx.retireExecution(id);
      settleHistory(rebuilt);
      enterBound(processId, sessionManagerId, rebuilt, bound);
      // This settles from a WS reply: paint now, not on the next interaction. Flushed after the
      // write so the mutation also happens under vitest's no-op `flushSync(fn)`.
      flushSync();
    });
  }

  /**
   * The server went and came back while this page stayed up, so its blocks are still here — among them the command
   * that was running, which nobody will ever complete: the daemon that ran it is gone, and the one that answers has
   * it in its history as cut off. It kept saying "Running..." (and the prompt "type to queue") for good. Ended here as
   * that history has it, with what the history says about the cut; its output stays as the page has it.
   *
   * The link can also go alone, with the server and the command untouched. A command that ended meanwhile told no page,
   * so its block said "Running..." for good as well. It ends as the history has it, with the history's output: the page
   * missed what was printed while the link was down. The history keeps a command's first rows only, so where the page has
   * more it keeps its own and says that some is missing. Only on a recorded end: no end recorded is a command still running.
   */
  function endCutOffCommands(state: Pick<TabState, 'executions' | 'activeExecutionIds' | 'heldShells'>, rebuilt: readonly Execution[]) {
    const ended = new Map(rebuilt.filter((e) => (e.recovered ? !isStillRunning(e) : e.endTime !== undefined)).map((e) => [e.id, e]));
    // A docked one has no block here, and a cleared one neither: its shell is free all the same.
    for (const id of ended.keys()) releaseShell(state, id);
    for (const e of state.executions) {
      const past = ended.get(e.id);
      // One sent to the background has an end time already, and still says "(backgrounded)" until it ends.
      if (!past || !(isStillRunning(e) || (e.backgrounded && !past.recovered)) || isRestoreOwnBlock(e)) continue;
      if (!past.recovered) {
        if (totalOf(past.outputs) >= totalOf(e.outputs)) {
          if (past.outputs.length > 0) e.outputs = past.outputs;
        } else {
          e.outputs = appendCappedOutputs(e.outputs, [{
            type: 'info', message: 'The connection dropped while this ran. What it printed meanwhile may be missing here.'
          }]);
        }
        endExecution(e, { exit: past.exitCode, endTime: past.endTime, reason: 'complete' });
        state.activeExecutionIds = state.activeExecutionIds.filter((id) => id !== e.id);
        // Its output is whole: a frame still under way is not added a second time.
        ctx.deleteExecutionProcess(e.id);
        continue;
      }
      // Its own terminal, if it had one, is the process id-space's to verify.
      if (e.outputs.some((o) => o.type === 'pty')) continue;
      const last = past.outputs.at(-1);
      if (last && (past.cutOff || last.type === 'error')) e.outputs = [...e.outputs, last];
      e.recovered = past.recovered;
      if (past.cutOff) e.cutOff = true;
      if (past.exitCode === undefined) e.cancelled = true;
      endExecution(e, { exit: past.exitCode, endTime: past.endTime, reason: 'lost' });
      state.activeExecutionIds = state.activeExecutionIds.filter((id) => id !== e.id);
    }
  }

  /** A block restore itself rendered — a restart tombstone or a reattached terminal. */
  function isRestoreOwnBlock(e: { id: string; lostSessionId?: string }): boolean {
    return !!e.lostSessionId || restoredPtyExecutionIds.has(e.id);
  }

  /**
   * Reattaches the inline PTYs a desktop had before the reload.
   *
   * Liveness is confirmed against the session manager first: a recorded session whose
   * process died while the GUI was away must be forgotten, not rendered as a terminal
   * that never produces output. Uniform across local/WSL/SSH — `sm:listProcesses` goes
   * through the bridge, so there is no per-transport branch here.
   */
  function reattachPtySessions(
    ownerProcessId: string,
    sessionManagerId: string,
    recorded: RecordedPtySession[],
    isDesktopFallbackOwner: boolean,
    desktopId?: string
  ) {
    // Claim this process's records, and — for the desktop's anchor — every record no process on
    // the desktop can claim for itself: one with no owner (written before the owner was known),
    // one whose owner is no longer on the desktop (`LayoutService.RemoveProcess` keeps attachment
    // rows, so closing the PowerShell process a terminal came from left it naming nothing), and
    // one owned by a PTY tile (only PowerShell processes verify inline terminals). The same
    // adoption agent chats get (agentsForProcess). Exactly one process is the anchor, so two
    // processes on one desktop can never both resurrect the same terminal; an adopted record is
    // re-owned here, and re-recorded under its new owner when its block binds.
    const desktop = desktopId ? ctx.getDesktops().find((d) => d.id === desktopId) : undefined;
    const isAnchor = desktop
      ? ptyAnchorOf(desktop) === ownerProcessId
      : isDesktopFallbackOwner;
    const mine = recorded
      .filter((r) => {
        // A terminal a tile already holds (docked out of this transcript) is the tile's to verify.
        // Reattaching it here as well made a second block whose attach took the tile's stream.
        if (heldByTile(r.sessionId)) return false;
        if (r.ownerProcessId === ownerProcessId) return true;
        if (!isAnchor || shellOfRecord(r)) return false;
        if (!r.ownerProcessId) return true;
        const owner = desktop?.processes.find((p) => p.id === r.ownerProcessId);
        return !owner || owner.type === 'pty';
      })
      .map((r) => (r.ownerProcessId === ownerProcessId ? r : { ...r, ownerProcessId }));
    if (mine.length === 0) return;

    listRequest<{
      processes: Array<{ id: string; kind?: string; state: string; name?: string }> | null;
      verdicts?: RestoreVerdicts;
      /** OSC 7577: recorded terminals whose program left a resume command on the host (`resumeFor`). */
      resumable?: unknown;
      /** What a stop or replace cut off and the daemon decided comes back by itself (its shutdown ledger). */
      continuable?: unknown;
    }>('sm:list-processes', 'sm:processes', ['sm:error'],
      { sessionManagerId, verify: verifyRecords(mine.map((r) => ({ id: r.sessionId, daemonInstanceId: r.daemonInstanceId }))) },
      sessionManagerId,
    (outcome) => {
    if (!outcome.ok) {
      restoreResults.settle(ownerProcessId, { kind: 'unresolved', reason: 'unverified' });
      // A failure means we could not VERIFY, which is not the same as "dead". Keep every record
      // — a slow reconnect must not delete the user's terminals from the layout permanently —
      // and say so, with a retry. Giving up silently is what made this indistinguishable from a
      // successful list that reported nothing alive.
      restoreStatus.reportVerifyFailure({
        desktopId,
        sessionManagerId,
        what: 'terminals',
        message: outcome.message,
        retry: () => reattachPtySessions(
          ownerProcessId, sessionManagerId, recorded, isDesktopFallbackOwner, desktopId)
      });
      flushSync();
      return;
    }
    restoreStatus.clearVerifyFailures(sessionManagerId);

    const continuable = parseContinuable(outcome.value.continuable);
    const processes = outcome.value.processes ?? [];
    const alive = new Set(
      processes.filter((p) => p.state !== 'exited' && p.state !== 'stopped').map((p) => p.id)
    );

    // A recorded session that is not alive means one of three things, and the backend's verdict
    // (restore-verdict.ts — SessionReconciler, the one owner of the rule) says which:
    //   - exited           -> the daemon that owned it says it is gone. Forget it, or dead tiles
    //                         accumulate forever.
    //   - daemon-restarted -> a different daemon answered, and it took EVERY session with it.
    //                         Casualties, not exits. Keeping them is the whole point: the previous
    //                         behaviour deleted the linkage row for each one, so a restart silently
    //                         erased the desktop's contents and they eroded to nothing over time.
    //   - unverified       -> nothing proves either. Kept and reported, never ended.
    const lost: string[] = [];
    const unverified: RecordedPtySession[] = [];
    const settled = new Set<string>();

    // Written directly, flushed once at the end (flush-sync rule: `flushSync(fn)` never runs fn
    // under vitest's server build, so the wrapped form hid these writes from every unit test).
    for (const rec of mine) {
      if (!alive.has(rec.sessionId)) {
        const verdict = verdictFor(outcome.value.verdicts, rec.sessionId).verdict;
        const restarted = verdict === 'daemon-restarted';
        // A terminal started in this page that is not proven a restart casualty is left to its
        // own `process:exited`: the block on screen is the live view, and only a proven restart
        // is evidence enough to end it from here.
        if (rec.inPage && !restarted) continue;
        if (verdict === 'unverified' || verdict === 'alive') {
          // Not settled: the record stays, and a reconnect verifies it again.
          unverified.push(rec);
          continue;
        }
        // A verdict at last: whatever "could not verify" was said (or is being retried quietly)
        // about this record is over. Cleared before any restart casualty below re-marks it.
        interruptions.clearSession(rec.sessionId);
        settled.add(rec.sessionId);
        if (restarted) {
          lost.push(rec.sessionId);
          // A terminal this page was showing for it (a reconnect's re-verify, not a cold boot) is
          // ended in place, and IS the tombstone: its own pane marker shows the loss with Restart
          // and Dismiss, above the last screen it had. A second tombstone block beside it said the
          // same loss twice — two "session lost" panes, two Dismiss buttons, for one terminal.
          if (endLiveTerminalBlock(ownerProcessId, rec.sessionId)) continue;
          // Nothing on screen for it (a cold boot): render the loss where the terminal was.
          // Keeping the record without showing anything would leave the pane silently missing,
          // which is the behaviour this whole change exists to remove. The tombstone names the
          // session it stands for, so the block can carry a Dismiss that retires the record (F8).
          exec.createLostSessionExecution(
            ownerProcessId,
            rec.command || '(session)',
            lostText(continuable[rec.sessionId], sessionManagerId, rec.command, pressRunsAgain(continuable[rec.sessionId], rec)),
            rec.sessionId,
            // Where it ran, from its record: the tombstone says so as the live block did.
            { cwd: rec.cwd ?? undefined, sessionManagerId }
          );
          continue;
        }
        deps.forgetInlinePtySession(rec.sessionId);
        continue;
      }
      // Proven alive: an earlier "could not verify" for it is over (quiet recovery's evidence).
      interruptions.clearSession(rec.sessionId);
      // Adopt before rendering: this page never spawned the process, so without
      // an entry the terminal's foreground/input/resize calls no-op and route to
      // the default session manager instead of this desktop's host.
      processStore.adoptProcess(rec.sessionId, sessionManagerId, rec.command || '');
      // Idempotent on attachSessionId: a block already bound to this process is kept, not
      // doubled (see createPtyExecutionForProcess) — the command's own block when the history
      // fill rebuilt it with its terminal inside. A block made here is remembered as restore's
      // own, so a history fill does not mistake it for something the user ran (restoreTranscript);
      // a block that was already there keeps whatever it was.
      const had = new Set(ctx.getProcessState(ownerProcessId)?.executions.map((e) => e.id) ?? []);
      const executionId = exec.createPtyExecutionForProcess(
        ownerProcessId, rec.command || '(reattached)', {
          args: [],
          attachSessionId: rec.sessionId,
          sessionManagerId,
          // Where it started, recorded with it: the block's header shows it (an attach spawns nothing).
          ...(rec.cwd ? { cwd: rec.cwd } : {})
        });
      if (executionId) {
        if (!had.has(executionId)) restoredPtyExecutionIds.add(executionId);
        // A terminal found alive is a live turn again, under the key that survived the reload.
        const turnDesktopId = desktopId ?? ctx.ownerOf(ownerProcessId)?.desktopId;
        if (turnDesktopId) {
          turnIndex.hydrate([{
            workKey: ptyWorkKey(rec.sessionId), executionId, processId: ownerProcessId,
            desktopId: turnDesktopId, command: rec.command || '', startedAt: Date.now(), pty: true
          }]);
        }
      }
    }

    // What this pass learned, for the Inbox's reconcile (restore-results.svelte.ts): a restart
    // casualty or an unverified record proves neither alive nor exited.
    if (lost.length > 0 || unverified.length > 0) {
      restoreResults.settle(ownerProcessId, { kind: 'unresolved', reason: 'unverified' });
    } else {
      restoreResults.settle(ownerProcessId, {
        kind: 'live-verified',
        alive: mine.filter((r) => alive.has(r.sessionId)).map((r) => ptyWorkKey(r.sessionId)),
        exited: mine.filter((r) => settled.has(r.sessionId)).map((r) => ptyWorkKey(r.sessionId))
      });
    }

    // A record this pass settled — reported lost, or forgotten as exited — leaves the set a
    // reconnect re-verifies. Otherwise every reconnect re-ran the same verdict on the same stale
    // record and raised the same interruption again: one more banner per reconnect for a loss
    // the user had already been told about. The layout row is untouched (a casualty's row is
    // still retired only by the user's dismiss); the next reload starts from the backend's
    // records as always.
    if (desktopId && settled.size > 0) {
      const entry = recordedByDesktop.get(desktopId);
      if (entry) {
        recordedByDesktop.set(desktopId, {
          ...entry,
          ptys: entry.ptys.filter((r) => !settled.has(r.sessionId))
        });
      }
    }

    if (lost.length > 0) {
      // The daemon's answer, not ours: what each casualty's own program said it resumes with.
      const resumable = parseResumable(outcome.value.resumable);
      const resumeInline = deps.resumeInlinePty;
      interruptions.report({
        sessionManagerId,
        sessionIds: lost,
        reason: 'daemon-restarted',
        // The pane these tombstones sit in, so the process's dock card can show the loss too.
        ownerProcessId,
        // Dismissing retires the layout record, so the tombstone does not come back on the next
        // reload against a daemon id that is still different. Before this it was permanent:
        // every reload re-rendered every tombstone, one per lost session, forever.
        retire: (sessionId) => deps.forgetInlinePtySession(sessionId),
        // Restart: the record holds the command as typed (`/x pwsh -NoLogo`, or a bare command);
        // a fresh inline PTY under the same owner, on the same host, is spawned from it. The record itself is retired by the marker's dismiss that follows.
        // A record with no directory is proven one from its claude conversation where it names
        // one, else asked of the user ("Restart in…", `choice`); never placed by itself.
        restart: (sessionId, choice, byItself) => {
          const rec = mine.find((r) => r.sessionId === sessionId);
          return deps.restartInlinePty(ownerProcessId, {
            command: rec?.command ?? '', argv: rec?.argv, cwd: whereNow(continuable[sessionId], rec?.cwd), continueOf: sessionId,
            ...(byItself ? { byItself } : {})
          }, sessionManagerId, choice);
        },
        restartNeedsCwd: (sessionId) => {
          const rec = mine.find((r) => r.sessionId === sessionId);
          // The daemon's record of where its work was counts as recorded (its restart starts there in any case).
          return restartNeedsChoice(whereNow(continuable[sessionId], rec?.cwd), recordArgv({ command: rec?.command ?? '', argv: rec?.argv }));
        },
        runsAgain: (sessionId) => {
          const rec = mine.find((r) => r.sessionId === sessionId);
          return pressRunsAgain(continuable[sessionId], { command: rec?.command ?? '', argv: rec?.argv });
        },
        // Resume, when the program recorded how (OSC 7577): offered by the marker in place of
        // Restart, run as given; by itself only when the daemon says its conversation comes back.
        resumeCommand: (sessionId) => resumable[sessionId],
        resume: resumeInline
          ? (sessionId) => {
            const cmd = resumable[sessionId];
            return cmd
              ? resumeInline(ownerProcessId, cmd, sessionManagerId, sessionId)
              : { ok: false, message: 'Not resumed: no resume command was recorded for this terminal.' };
          }
          : undefined,
        // Continue's target (a replace's last phase): a fresh block under the same owner.
        resumeTarget: deps.spawnInlineTerminal
          ? (sessionId): ResumeTarget => ({
            surface: 'terminal',
            spawn: (label, info) => deps.spawnInlineTerminal!(ownerProcessId, label, { ...info, sessionManagerId, continueOf: sessionId })
          })
          : undefined,
        // Whether it comes back by itself, and how, is the daemon's decision.
        autoRestart: (sessionId) => returnsBy(continuable[sessionId]),
        gone: (sessionId) => continuable[sessionId]?.gone
      });
    }

    if (unverified.length > 0) {
      // Could not VERIFY is not dead (AGENTS.md: never make a failed reattach delete state). The
      // records stay; the user is told, and can retry or retire them.
      interruptions.report({
        sessionManagerId,
        sessionIds: unverified.map((r) => r.sessionId),
        reason: 'unverified',
        what: 'terminal',
        ownerProcessId,
        detail: unverifiedReason(outcome.value.verdicts, unverified.map((r) => r.sessionId)),
        retry: () => reattachPtySessions(
          ownerProcessId, sessionManagerId, unverified, isDesktopFallbackOwner, desktopId),
        retire: (sessionId) => deps.forgetInlinePtySession(sessionId),
        // Usually a host still coming up: re-verified quietly first, shown only if it stays so.
        recoverQuietly: true
      });
    }

    // Settled from a WS reply: the terminals, tombstones and banner paint now, not on the next
    // user interaction.
    flushSync();
    });
  }

  /** True when a desktop-level PTY tile on any desktop is bound to this daemon process. */
  function heldByTile(daemonProcessId: string): boolean {
    return ctx.getDesktops().some((d) =>
      d.processes.some((p) => p.type === 'pty' && p.daemonProcessId === daemonProcessId));
  }

  /**
   * The process that adopts a desktop's unclaimable inline-terminal records: its foreground
   * process when that verifies inline terminals (a PowerShell process), else its first one that
   * does. A PTY tile in front must not strand them.
   */
  function ptyAnchorOf(desktop: Desktop): string | null {
    const fg = desktop.processes.find((p) => p.id === desktop.foregroundProcessId);
    if (fg && fg.type === 'powershell') return fg.id;
    return desktop.processes.find((p) => p.type === 'powershell')?.id ?? null;
  }

  /**
   * Closes the still-open terminal block bound to `sessionId`, if this page holds one. True when it
   * did: that block now shows the loss itself (InlinePtyTerminal's pane marker).
   */
  function endLiveTerminalBlock(ownerProcessId: string, sessionId: string): boolean {
    const block = ctx.getProcessState(ownerProcessId)?.executions.find((e) =>
      !e.endTime && !e.lostSessionId
      && (ctx.getLiveInlinePtySession(e.id) === sessionId
        || e.outputs.some((o) => o.type === 'pty' && o.attachSessionId === sessionId)));
    if (!block) return false;
    exec.completePtyExecution(block.id, null, 'lost');
    return true;
  }

  /**
   * An inline terminal started in THIS page joins the set a reconnect re-verifies. The set was
   * filled from the wire at boot only, so `/x htop` followed by a daemon restart left the block
   * looking live — no tombstone, no interruption, no Restart — until the next reload reported it.
   */
  function noteInlinePty(desktopId: string, rec: RecordedPtySession) {
    const entry = recordedByDesktop.get(desktopId) ?? { ptys: [], agents: [] };
    if (entry.ptys.some((r) => r.sessionId === rec.sessionId)) return;
    recordedByDesktop.set(desktopId, { ...entry, ptys: [...entry.ptys, { ...rec, inPage: true }] });
  }

  /** The recorded inline PTY with this session id, from any desktop (its command, cwd, host). */
  function recordedPty(sessionId: string): RecordedPtySession | undefined {
    for (const entry of recordedByDesktop.values()) {
      const rec = entry.ptys.find((r) => r.sessionId === sessionId);
      if (rec) return rec;
    }
    return undefined;
  }

  /** The session exited, was killed, or its record was retired: nothing left to re-verify. */
  function dropInlinePty(sessionId: string) {
    for (const [desktopId, entry] of recordedByDesktop) {
      if (!entry.ptys.some((r) => r.sessionId === sessionId)) continue;
      recordedByDesktop.set(desktopId, { ...entry, ptys: entry.ptys.filter((r) => r.sessionId !== sessionId) });
    }
  }

  return {
    restoreTranscript,
    reattachPtySessions,
    /** A terminal tile's block that restore rendered: its own doing, like an inline terminal's. */
    noteRestoredTerminal: (executionId: string) => { restoredPtyExecutionIds.add(executionId); },
    noteInlinePty,
    recordedPty,
    dropInlinePty,
    reset() {
      restoredPtyExecutionIds.clear();
      joinedExecutionIds.clear();
      shellAgentsQueued.clear();
    }
  };
}
