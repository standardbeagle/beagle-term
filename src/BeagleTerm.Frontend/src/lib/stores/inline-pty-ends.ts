/**
 * How a terminal in a block or a tile stops running here, and how it comes back: its program exited, its daemon was
 * replaced, another window holds it, or an attach failed. Each ends, marks or reattaches the blocks that show it; restart
 * and resume start it again.
 */
import { type DesktopContext, successorForegroundProcessId } from './desktop-shared';
import type { DesktopMembership } from './desktop-membership';
import type { ProcessRuntime } from './process-runtime';
import type { DesktopRestore } from './desktop-restore';
import type { ExecutionActions } from './execution-actions.svelte';
import type { InlineSpawns } from './inline-spawns';
import { flushSync } from 'svelte';
import { on } from '$lib/stores/messages';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { hostLinks, hostKeyOfRoute } from '$lib/stores/host-links.svelte';
import type { FailedLaunch } from '$lib/types/terminal';
import { turnIndex, ptyWorkKey } from './turn-index.svelte';
import { tryRequest } from './rpc';
import { processStore } from './process.svelte';
import { processSuspension } from './process-suspension.svelte';
import { createInlinePtyInterruption, type ProcessInterruptedPayload } from './inline-pty-interruption';
import { interruptions } from './interruptions.svelte';
import { createHeldElsewhereWatch, type HolderFact } from './held-elsewhere-watch';
import { DAEMON_RESTARTED_CODE } from '$lib/utils/pty-attach';
import { createInlineAttachFailure } from './inline-attach-failure';
import { ptyReattach } from './pty-reattach';
import { terminalFiles } from './terminal-files.svelte';
import { exitResumeHint } from './exit-resume-hints.svelte';
import { tileArgv } from '$lib/utils/desktop-pty-tile';
import {
  claudeSessionIdIn, recordArgv, type RestartChoice, type RestartRecord, type RestartResult,
  type ResumeCommand
} from '$lib/utils/process-resume';
import { restartInlinePty, resumeInlinePty, RESTART_OWNER_GONE } from './inline-pty-restart';
import { restartNeedsChoice, suggestRestartCwd } from './restart-cwd';
import { createRecoveredTerminals } from './recovered-terminals';
import { settingsStore } from './settings.svelte';
import type { RunOutcome } from '../utils/run-outcome';

export interface InlinePtyEndsDeps {
  ctx: DesktopContext;
  runtime: ProcessRuntime;
  membership: DesktopMembership;
  exec: ExecutionActions;
  restore: DesktopRestore;
  spawns: Pick<InlineSpawns, 'hasPending' | 'failInlineSpawn'>;
  forgetInlinePtySession(sessionId: string): void;
  findDaemonProcessOwner(daemonProcessId: string): { desktopId: string; processId: string } | undefined;
  dockedOn(desktopId: string): (processId: string) => boolean;
  /** Docks the terminal a block runs (inline-pty-dock.ts). */
  dockTerminal(executionId: string): { ok: boolean };
}

export function createInlinePtyEnds(deps: InlinePtyEndsDeps) {
  const { ctx, runtime, membership, exec, restore, spawns, forgetInlinePtySession, findDaemonProcessOwner, dockedOn } = deps;
  const { updateProcess, setForeground } = ctx;

  // On the owner's CURRENT session manager. The one the loss was reported with is a manager the
  // tab has usually replaced by the time Restart is clicked — the daemon restarted, and the tab
  // reconnected under a new one (the backend retires the old) — so the restart was asked of a
  // manager that no longer exists.
  const restartInline = (ownerProcessId: string, rec: RestartRecord, sessionManagerId?: string, choice?: RestartChoice) =>
    // Said first: with no tab there is no session to ask what the line runs, and none to connect again.
    !membership.ownerOf(ownerProcessId) ? { ok: false as const, message: RESTART_OWNER_GONE } : restartInlinePty({
      rules: () => settingsStore.effectiveResumeRules,
      spawn: (owner, label, info) => exec.createPtyExecutionForProcess(owner, label, info),
      reconnect: (owner) => restore.rebindProcess(owner),
      cwd: { suggest: suggestRestartCwd }
    }, ownerProcessId, rec, membership.ownerOf(ownerProcessId)?.process.sessionManagerId ?? sessionManagerId, choice);
  // Resume (OSC 7577): the program's own command, as its daemon recorded it — same owner, same
  // current-manager rule as Restart.
  const resumeInline = (ownerProcessId: string, cmd: ResumeCommand, sessionManagerId?: string, continueOf?: string) =>
    resumeInlinePty({
      spawn: (owner, label, info) => exec.createPtyExecutionForProcess(owner, label, info)
    }, ownerProcessId, cmd, membership.ownerOf(ownerProcessId)?.process.sessionManagerId ?? sessionManagerId, continueOf);

  /**
   * Ends every still-open block bound to `sessionId` — by its live spawn, or by the process a
   * restore made it attach to — and forgets the session's restore record. True when it found one.
   */
  function settleExitedInlinePty(sessionId: string, exitCode: number | null, outcome?: RunOutcome, failedStart?: { message: string; launch?: FailedLaunch }): boolean {
    const held = openBlocksHolding(sessionId);
    const blocks = held.map((b) => b.executionId);
    const owners = new Set(held.map((b) => b.ownerId));
    const live = runtime.isLiveSession(sessionId);
    if (blocks.length === 0 && !live) {
      // A tile that draws no terminal: placed or restored, its host not connected through yet. Its row says "running" all
      // the same, and nothing else would ever tell it.
      const tiles = ctx.getDesktops().flatMap((d) => d.processes)
        .filter((p) => p.type === 'pty' && p.daemonProcessId === sessionId && p.state !== 'exited' && !holdsRunningTerminal(p.id));
      for (const tile of tiles) retireExitedTile(tile.id, exitCode, outcome);
      return tiles.length > 0;
    }
    // Its program never ran (the daemon says so, in words): the block ends as any failed start, and can ask again.
    if (failedStart) for (const { executionId, ownerId } of held) ctx.updateProcessState(ownerId, (s) => {
      const e = s.executions.find((x) => x.id === executionId);
      if (e) e.outputs = [...e.outputs, { type: 'error', message: failedStart.message },
        { type: 'info', message: 'Not started.', startAgain: { replaces: sessionId, ...(failedStart.launch ? { launch: failedStart.launch } : {}) } }];
    });
    for (const executionId of blocks) exec.completePtyExecution(executionId, exitCode, failedStart ? 'failed-start' : 'pty-exit', outcome);
    forgetInlinePtySession(sessionId);
    // The tile is done only when nothing runs in it any more. A restart puts a new terminal in the
    // same tile, and the replaced process's exit can land after it: a server replace at startup
    // reattached each tile to its process on the old daemon, the replace killed those, and the
    // tiles restarted their `claude` — then the old exits marked all five tiles exited while their
    // new terminals ran. The dock still drew them; the Inbox, which skips an exited process,
    // listed none, until a reload rebuilt the state with no old daemon to report.
    for (const ownerId of owners) if (!holdsRunningTerminal(ownerId)) retireExitedTile(ownerId, exitCode, outcome);
    return true;
  }

  /** An open terminal block in this process: spawning, live, or attached — not ended, not a tombstone. */
  function holdsRunningTerminal(ownerId: string): boolean {
    const state = ctx.getProcessState(ownerId);
    return !!state?.executions.some((e) =>
      !e.endTime && !e.lostSessionId && e.outputs.some((o) => o.type === 'pty'));
  }

  /** Every still-open block bound to daemon process `sessionId`: by its live spawn, or by a restore's attach. */
  function openBlocksHolding(sessionId: string): { executionId: string; ownerId: string }[] {
    const held: { executionId: string; ownerId: string }[] = [];
    for (const [ownerId, state] of ctx.processStateEntries()) {
      for (const e of state.executions) {
        if (e.endTime || e.lostSessionId) continue;
        if (runtime.liveSession(e.id) === sessionId
            || e.outputs.some((o) => o.type === 'pty' && o.attachSessionId === sessionId)) {
          held.push({ executionId: e.id, ownerId });
        }
      }
    }
    return held;
  }

  /**
   * A tile is a process whose whole content is one terminal, so when that program exits the tile
   * is done: it is marked exited (kept, with its output) and, if it was in front, hands the front
   * to the desktop's next live process. A tile has no PowerShell session, so one left in front
   * after its program ended disabled the input on "Connecting..." for good — Ctrl+C out of a
   * tiled `claude` left nothing to type into. A block inside a PowerShell process is not a tile.
   */
  function retireExitedTile(processId: string, exitCode: number | null, outcome?: RunOutcome) {
    for (const d of ctx.getDesktops()) {
      const p = d.processes.find((x) => x.id === processId);
      if (!p || p.type !== 'pty') continue;
      updateProcess(d.id, p.id, (pp) => ({ ...pp, state: 'exited', exitCode: exitCode ?? undefined, exitOutcome: outcome }));
      if (d.foregroundProcessId !== p.id) continue;
      let next = successorForegroundProcessId(d.processes, p.id, dockedOn(d.id));
      // Everything else is docked: an ended terminal takes no typing, so the shell is in front, docked or not.
      if (next === p.id) next = d.processes.find((x) => x.type === 'powershell' && x.state !== 'exited')?.id ?? next;
      if (next !== p.id) setForeground(d.id, next);
    }
  }

  /**
   * How an exited terminal tile would resume its conversation, when it can say exactly which one:
   * the resume line its program printed as it quit (exit-resume-hints), newest block first, else
   * its own argv when that already names the conversation (`claude --resume <id>`). Never a guess —
   * `claude --continue` takes the directory's newest conversation, which may be another tile's.
   * Null for a tile that is not exited, or a loss to a daemon restart (the pane marker's Restart).
   */
  function endedTileResume(desktopId: string, processId: string): { argv: string[]; cwd?: string } | null {
    const p = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((x) => x.id === processId);
    if (!p || p.type !== 'pty' || p.state !== 'exited') return null;
    if (p.daemonProcessId && interruptions.reasonFor(p.daemonProcessId) === 'daemon-restarted') return null;
    const cwd = p.startCwd || undefined;
    const blocks = ctx.getProcessState(processId)?.executions ?? [];
    for (let i = blocks.length - 1; i >= 0; i--) {
      const hint = exitResumeHint(blocks[i].id);
      if (hint) return { argv: [...hint], ...(cwd ? { cwd } : {}) };
    }
    const own = tileArgv(p);
    const argv = own.command ? [own.command, ...own.args] : [];
    return argv.length > 0 && claudeSessionIdIn(argv) ? { argv, ...(cwd ? { cwd } : {}) } : null;
  }

  /**
   * Resume an exited tile in place: its conversation's command, in its directory, on its session
   * manager's host, as a new block in the same tile, brought to the front. False when it has no
   * resume (endedTileResume) or nowhere to run.
   */
  function resumeEndedTile(desktopId: string, processId: string): boolean {
    const plan = endedTileResume(desktopId, processId);
    const p = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((x) => x.id === processId);
    if (!plan || !p?.sessionManagerId) return false;
    updateProcess(desktopId, processId, (pp) => ({ ...pp, state: 'running', exitCode: undefined, exitOutcome: undefined }));
    const executionId = exec.createDesktopPtyTerminal(
      processId,
      { command: plan.argv[0], args: plan.argv.slice(1) },
      { sessionManagerId: p.sessionManagerId, ...(plan.cwd ? { cwd: plan.cwd } : {}) });
    if (!executionId) {
      updateProcess(desktopId, processId, (pp) => ({ ...pp, state: 'exited', exitCode: p.exitCode, exitOutcome: p.exitOutcome }));
      return false;
    }
    setForeground(desktopId, processId);
    flushSync();
    return true;
  }

  const inlinePtyInterruption = createInlinePtyInterruption({
    processStates: () => ctx.processStateEntries(),
    liveSession: (executionId) => runtime.liveSession(executionId),
    // A daemon restart is a loss, not an exit.
    completePtyExecution: (executionId, exitCode) => exec.completePtyExecution(executionId, exitCode, 'lost'),
    dropFromReverify: (sessionId) => restore.dropInlinePty(sessionId),
    forgetRecord: (sessionId) => forgetInlinePtySession(sessionId),
    spawnInline: (ownerProcessId, commandLine, sessionManagerId, sessionId, choice, byItself) => {
      const rec = sessionId ? restore.recordedPty(sessionId) : undefined;
      return restartInline(ownerProcessId, { command: commandLine, argv: rec?.argv, cwd: rec?.cwd,
        ...(sessionId ? { continueOf: sessionId } : {}), ...(byItself ? { byItself } : {}) }, sessionManagerId, choice);
    },
    resumeInline: (ownerProcessId, cmd, sessionManagerId, sessionId) => resumeInline(ownerProcessId, cmd, sessionManagerId, sessionId),
    spawnTerminal: (ownerProcessId, label, info) => exec.createPtyExecutionForProcess(ownerProcessId, label, info),
    restartNeedsCwd: (sessionId, commandLine) => {
      const rec = restore.recordedPty(sessionId);
      return restartNeedsChoice(rec?.cwd, recordArgv({ command: commandLine, argv: rec?.argv }));
    },
    // The lost block lets go of its process WITHOUT a kill: the daemon's restart (or a replace's shutdown) already
    // ended it, and a process.kill is the user's end, which would forget its resume record and its layout row.
    removeBlock: (ownerProcessId, executionId) => {
      runtime.takeLiveSession(executionId);
      exec.removeExecutions(ownerProcessId, (e) => e.id !== executionId);
    }
  });

  const recoveredTerminals = createRecoveredTerminals({
    processStates: () => ctx.processStateEntries(),
    liveSession: (executionId) => runtime.liveSession(executionId),
    removeBlock: (ownerProcessId, executionId) => {
      runtime.takeLiveSession(executionId);
      exec.removeExecutions(ownerProcessId, (e) => e.id !== executionId);
    },
    revive: (sessionId) => processStore.reviveProcess(sessionId),
    verifyTile: (ownerProcessId, sessionId) => {
      const owner = membership.ownerOf(ownerProcessId);
      if (owner?.process.type !== 'pty' || owner.process.daemonProcessId !== sessionId) return false;
      // A detached desktop's is verified when the desktop is opened again.
      if (!owner.detached) void restore.verifyDesktopPty(owner.desktopId, ownerProcessId);
      return true;
    },
    attach: (ownerProcessId, sessionId, lost) => {
      const was = lost.outputs.find((o) => o.type === 'pty');
      const cwd = (was?.type === 'pty' ? was.cwd : undefined) ?? lost.renderState?.cwd;
      // Through the tab's session now: the one it was started under may be gone, and this one is on the same host.
      const owner = membership.ownerOf(ownerProcessId);
      const sessionManagerId = owner?.process.sessionManagerId
        || (was?.type === 'pty' ? was.sessionManagerId : lost.sessionManagerId)
        || processStore.getProcess(sessionId)?.sessionManagerId || '';
      processStore.adoptProcess(sessionId, sessionManagerId, lost.command);
      const executionId = exec.createPtyExecutionForProcess(ownerProcessId, lost.command, {
        args: [], attachSessionId: sessionId, sessionManagerId, ...(cwd ? { cwd } : {})
      });
      if (!executionId || !owner) return;
      turnIndex.hydrate([{
        workKey: ptyWorkKey(sessionId), executionId, processId: ownerProcessId, desktopId: owner.desktopId,
        command: lost.command, startedAt: Date.now(), pty: true
      }]);
      // A later reconnect verifies it again, as it did before the loss was reported. Its saved record was never removed.
      restore.noteInlinePty(owner.desktopId, {
        sessionId, command: lost.command, ownerProcessId, cwd,
        daemonInstanceId: sessionManagerStore.getSessionManager(sessionManagerId)?.daemonInstanceId,
        argv: was?.type === 'pty' && was.command ? [was.command, ...was.args] : undefined
      });
    }
  });

  /**
   * The terminals this page shows under `sessionManagerId` that have not been proven alive under
   * another manager since: the process store's bindings, plus blocks naming it whose process the
   * store does not know. A process the store has REBOUND (a re-verify found it alive elsewhere) is
   * not this manager's any more and is left alone.
   */
  function processesUnder(sessionManagerId: string): string[] {
    const ids = new Set(processStore.getProcessesForSessionManager(sessionManagerId)
      .filter((p) => p.state !== 'exited')
      .map((p) => p.id));
    for (const [, state] of ctx.processStateEntries()) {
      for (const e of state.executions) {
        if (e.endTime || e.lostSessionId) continue;
        for (const o of e.outputs) {
          if (o.type !== 'pty' || !o.attachSessionId || o.sessionManagerId !== sessionManagerId) continue;
          const bound = processStore.getProcess(o.attachSessionId)?.sessionManagerId;
          if (!bound || bound === sessionManagerId) ids.add(o.attachSessionId);
        }
      }
    }
    return [...ids];
  }

  /**
   * Terminals whose daemon was replaced under them — announced for their manager (`sm:retired`) or
   * learned from a refused write or attach (`daemon-restarted`). A restart is not an exit: the
   * process store stops routing to them, and each block becomes its own tombstone with Restart, the
   * record kept (inline-pty-interruption.ts — the same path `process:interrupted` takes). With the
   * host, the casualty joins the host's restart notice, and a replacement the user asked for
   * restarts them at once.
   */
  function reportProcessesLostWithDaemon(processIds: string[], connectionKey?: string): boolean {
    const ids = processIds.filter((id) => !!id);
    if (ids.length === 0) return false;
    processStore.interruptProcesses(ids);
    for (const id of ids) terminalFiles.ended(id);
    const changed = inlinePtyInterruption.handle({ reason: DAEMON_RESTARTED_CODE, processIds: ids, connectionKey });
    flushSync();
    return changed;
  }

  /**
   * The daemon's word on who holds each terminal a `held-elsewhere` card stands for (held-elsewhere-watch.ts):
   * held here, released, another holder, or over. A release reattaches the pane that shows it, exactly as
   * `connection:holderReleased` does; a terminal this page does not show as a pane (a `/claude` chat's pipe,
   * whose attach replays from the top and belongs to its panel) only loses its card.
   */
  const heldElsewhereWatch = createHeldElsewhereWatch({
    standing: () => interruptions.heldElsewhere(),
    clear: (sessionId) => {
      interruptions.dismissSession(sessionId);
      flushSync();
    },
    released: (sessionId) => {
      interruptions.dismissSession(sessionId);
      if (findDaemonProcessOwner(sessionId)) reattachProcess(sessionId);
      flushSync();
    },
    retarget: (sessionId, holderClientId) => {
      interruptions.setHolder(sessionId, holderClientId);
      flushSync();
    },
    listActivity: (sessionManagerId) =>
      tryRequest<{ processes?: HolderFact[] }>('process:listActivity', sessionManagerId ? { sessionManagerId } : {}),
    on: (type, fn) => on<HolderFact>(type, fn),
    setInterval: (fn, ms) => setInterval(fn, ms),
    clearInterval: (handle) => clearInterval(handle as ReturnType<typeof setInterval>)
  });

  /** The sessions standing as `held-elsewhere` whose holder is one of `clientIds`. */
  function heldByOwnPreviousConnection(clientIds: string[]): string[] {
    if (clientIds.length === 0) return [];
    const released = new Set(clientIds);
    return interruptions.interruptions
      .filter((i) => i.reason === 'held-elsewhere' && !!i.holderClientId && released.has(i.holderClientId))
      .flatMap((i) => i.sessionIds);
  }

  /**
   * Attaches a process again: the mounted block resets its terminal and attaches under the process's
   * current manager (pty-reattach.ts); with no block mounted, the store attaches and the next mount paints.
   */
  function reattachProcess(processId: string) {
    ptyReattach.expect([processId]);
    if (!ptyReattach.request(processId)) processStore.attachProcess(processId);
  }

  // An attach that failed without proving the process gone (inline-attach-failure.ts).
  const inlineAttachFailure = createInlineAttachFailure({
    ownerOf: (executionId) => ctx.getExecutionProcess(executionId) ?? undefined,
    sessionManagerOf: (processId) => processStore.getProcess(processId)?.sessionManagerId,
    reattach: (processId) => reattachProcess(processId),
    endBlock: (executionId) => exec.completePtyExecution(executionId, null, 'lost'),
    forgetRecord: (processId) => forgetInlinePtySession(processId)
  });

  /** See ProcessStateDeps.endInlinePtys. */
  function endProcessInlinePtys(processId: string, opts: { spawnsOnly?: boolean } = {}) {
    const state = ctx.getProcessState(processId);
    if (!state) return;
    for (const e of state.executions) {
      if (spawns.hasPending(e.id)) {
        spawns.failInlineSpawn(e.id, 'The terminal was closed with its process before it started.');
      }
      if (!opts.spawnsOnly) exec.endInlinePty(e.id);
    }
  }

  /**
   * Re-runs a recognised check's recorded command (docs/features/checks.md) as a fresh block in the
   * terminal it ran in — the tab whose session manager the daemon recorded, else the one the run arrived
   * through, else the panel's owner — in its recorded directory, through the same spawn path a restart
   * uses. Nothing is re-decided here: the command line, argv and cwd are the daemon's record.
   */
  function rerunCheck(
    run: { command?: string | null; argv?: string[] | null; cwd?: string | null; sessionManagerId?: string | null; hostSessionManagerId?: string | null },
    fallbackOwnerProcessId?: string | null
  ): RestartResult | Promise<RestartResult> {
    const onHost = hostLinks.managerOn(hostKeyOfRoute(run.hostSessionManagerId) ?? '');
    const owner = (run.sessionManagerId && ctx.findProcessBySessionManagerId(run.sessionManagerId)?.processId)
      || (onHost && ctx.findProcessBySessionManagerId(onHost)?.processId)
      || fallbackOwnerProcessId;
    if (!owner) return { ok: false, message: RESTART_OWNER_GONE };
    if (!run.command && !(run.argv && run.argv.length)) return { ok: false, message: 'Nothing recorded to re-run.' };
    return restartInline(owner, {
      command: run.command ?? (run.argv ?? []).join(' '),
      argv: run.argv ?? undefined,
      cwd: run.cwd ?? undefined
    }, run.sessionManagerId ?? onHost);
  }

  function subscribe(): (() => void)[] {
    return [
      ...inlineAttachFailure.subscribe(),
      // "Held in another window" ends when the daemon says it does (held-elsewhere-watch.ts).
      ...heldElsewhereWatch.subscribe(),
      // Ctrl+Z stopped a terminal program (Linux/WSL/SSH: the daemon's job-control parent). It holds
      // its terminal and does nothing, so it goes to the dock — promoted to a tile if it was a block
      // in a prompt's transcript — and the prompt is the user's again. Bringing it back is `fg`.
      processSuspension.subscribe({
        suspended: (processId) => {
          let docked = false;
          for (const { executionId } of openBlocksHolding(processId)) {
            docked = deps.dockTerminal(executionId).ok || docked;
          }
          if (docked) flushSync();
        }
      }),
      // The daemon restarted under these processes: NOT an exit, so not settleExitedInlinePty
      // (which forgets the layout record). See inline-pty-interruption.ts.
      on<ProcessInterruptedPayload>('process:interrupted', (payload) => {
        if (inlinePtyInterruption.handle(payload)) flushSync();
      }),
      // The backend told a host whose link came back that this window's previous connection there is
      // dead (EventBridge: client.supersede), and the host released what it held. A pane refused as
      // "held by another window" was refused by THAT connection — this window's own — so it is
      // reattached now, with no takeover to ask for (heldByOwnPreviousConnection).
      on<{ connectionKey?: string; clientIds?: string[] }>('connection:holderReleased', (payload) => {
        for (const sessionId of heldByOwnPreviousConnection(payload?.clientIds ?? [])) {
          // As a successful Take over does (a held-elsewhere report retires no record). If the
          // attach is refused again, the refusal reports afresh, naming whoever holds it now.
          interruptions.dismissSession(sessionId);
          reattachProcess(sessionId);
        }
        flushSync();
      }),
      // Terminals a crash left that the new server could not reach at first, and holds now: what Retry now does, done for
      // the user. Nobody is displaced (an attach without a takeover is refused when another window has it). One already
      // drawn as lost is live again too (recovered-terminals.ts).
      on<{ processIds?: string[] }>('process:recovered', (payload) => {
        for (const sessionId of payload?.processIds ?? []) {
          if (recoveredTerminals.recover(sessionId)) continue;
          const entry = interruptions.entryFor(sessionId);
          if (entry && entry.reason !== 'unverified') continue;
          if (entry?.retry) void entry.retry();
          else if (findDaemonProcessOwner(sessionId)) {
            interruptions.clearSession(sessionId);
            reattachProcess(sessionId);
          }
        }
        flushSync();
      }),
      // The backend retired a session manager because its daemon was REPLACED (SmConnectHandler.
      // RetireSuperseded). Every terminal this page still has under that id died with the daemon:
      // the same casualty `process:interrupted` reports, said once for the manager.
      on<{ sessionManagerId?: string; reason?: string; connectionKey?: string }>('sm:retired', (payload) => {
        if (!payload?.sessionManagerId || payload.reason !== DAEMON_RESTARTED_CODE) return;
        reportProcessesLostWithDaemon(processesUnder(payload.sessionManagerId), payload.connectionKey);
      })
    ];
  }

  return {
    restartInline, resumeInline, rerunCheck, settleExitedInlinePty, openBlocksHolding, endedTileResume, resumeEndedTile,
    reportProcessesLostWithDaemon, reportInlineAttachFailure: inlineAttachFailure.report, endProcessInlinePtys, subscribe
  };
}
