import { processStore } from '$lib/stores/process.svelte';
import { ptyReattach } from '$lib/stores/pty-reattach';
import { interruptions } from '$lib/stores/interruptions.svelte';
import type { OutputBlock as DesktopOutputBlock } from '$lib/types/desktop';
import type { Execution } from '$lib/types';
import type { TileStart } from '$lib/types/terminal';
import type { DesktopContext } from './desktop-shared';
import { appendExecution, endExecution, endedExecution, type EndReason } from './desktop-shared';
import { CAME_BACK_NOTE } from '$lib/utils/replace-flow';
import { notTypedText, type ReopenedNote } from '$lib/utils/gone-work';
import { tileArgv, tileLabel, type TileCommandSource } from '$lib/utils/desktop-pty-tile';
import type { RunOutcome } from '../utils/run-outcome';
import { rememberContinued } from './continued-terminals';

/** The blocks that show a terminal: made, brought back after a loss, and ended. */
export function createTerminalBlocks(ctx: DesktopContext, holdsLiveInlinePty: (executionId: string) => boolean) {
  /**
   * Same as `createPtyExecution` (execution-actions.svelte.ts) but targets an explicit process rather than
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

  return {
    createPtyExecutionForProcess, createDesktopPtyTerminal, createLostSessionExecution, dismissLostSession, noteReopened, runAgain,
    completePtyExecution, createXtermSnapshot
  };
}
