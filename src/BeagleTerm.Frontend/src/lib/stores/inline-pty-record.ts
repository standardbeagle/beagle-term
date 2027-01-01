/**
 * The record of a terminal that runs inside a block: which daemon process the block holds and what was started where,
 * told to the backend so that a reload attaches to it again, and forgotten when it ends.
 */
import type { DesktopContext } from './desktop-shared';
import type { DesktopMembership } from './desktop-membership';
import type { ProcessRuntime } from './process-runtime';
import type { DesktopRestore } from './desktop-restore';
import type { ExecutionActions } from './execution-actions.svelte';
import { send } from '$lib/stores/messages';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import type { RepoIdentity } from '$lib/types/terminal';
import { turnIndex } from './turn-index.svelte';
import { sendLayoutCommand } from './layout-commands';
import type { SpawnedLaunch } from './launch';
import { consoleStore } from '$lib/stores/console.svelte';
import { taskStore } from './tasks.svelte';
import { forgetPayload } from './continued-terminals';

export interface InlinePtyRecordDeps {
  ctx: DesktopContext;
  runtime: ProcessRuntime;
  membership: DesktopMembership;
  exec: Pick<ExecutionActions, 'isDismissed'>;
  restore: Pick<DesktopRestore, 'recordedPty' | 'noteInlinePty' | 'dropInlinePty'>;
  /** A tile's terminal is linked on the tile's own row (desktop-process-rows.ts). */
  bindDesktopPtyDaemon(processId: string, daemonProcessId: string, sessionManagerId?: string, spawnedCwd?: string, spawnedRepo?: RepoIdentity): void;
}

export function createInlinePtyRecord(deps: InlinePtyRecordDeps) {
  const { ctx, runtime, membership, exec, restore, bindDesktopPtyDaemon } = deps;

  /**
   * A PTY started from the command line renders inline inside an execution block, so
   * it is not a desktop process and the layout never recorded it. Tell the backend
   * which desktop owns the (server-side, tmux-model) session so a reload can reattach
   * rather than dropping the terminal.
   *
   * `sessionId` here is a `process:*` id — the session-manager process id-space, not
   * the `pty:*` one. `launch` is what the daemon says it started (`process:spawned`); absent for a
   * block that attached rather than spawned, and from a daemon that predates it.
   */
  function recordInlinePtySession(executionId: string, sessionId: string, launch?: SpawnedLaunch) {
    // Idempotent: the spawn-adoption path (inline-spawns.ts) and the component's own process:spawned handler
    // both report the same binding, and the backend needs to hear about it once.
    if (runtime.liveSession(executionId) === sessionId) return;
    // Addressed to the session manager the block spawned on (its pty output names it): the
    // process store may not know the process yet, and a kill without a manager id is routed to
    // the default session — possibly another host.
    const killSpawned = () => {
      let smId: string | undefined;
      for (const [, state] of ctx.processStateEntries()) {
        const pty = state.executions.find((e) => e.id === executionId)?.outputs.find((o) => o.type === 'pty');
        if (pty && pty.type === 'pty') { smId = pty.sessionManagerId; break; }
      }
      send('process:kill', smId ? { processId: sessionId, sessionManagerId: smId } : { processId: sessionId });
    };
    // The user dismissed this block before its spawn was answered: the process that just came up
    // belongs to nothing on screen, so it is ended rather than recorded and left running unseen.
    if (exec.isDismissed(executionId)) {
      killSpawned();
      return;
    }
    // Registered before the ownership checks below: even an execution the layout cannot
    // attribute has a process that must be re-attached on remount and ended on clear.
    runtime.setLiveSession(executionId, sessionId);
    // A task's worker is found again by this process id after a reload, not by its block id.
    taskStore.workerBound(executionId, sessionId);
    // Stopped while the spawn was out (Stop waits on it rather than calling it unreachable): end
    // the process the moment it is ours. Its exit then closes the block like any stopped terminal.
    for (const [, state] of ctx.processStateEntries()) {
      const e = state.executions.find((x) => x.id === executionId);
      if (e && e.stopRequested && !e.endTime) { killSpawned(); break; }
    }

    const processId = ctx.getExecutionProcess(executionId);
    if (!processId) return;
    // The block addresses its process through the manager that answered the spawn, not the one it
    // asked. They differ when a restart was asked of a manager the backend has since retired (the
    // host's daemon was replaced, and the tab reconnected under a new one): the block kept the old
    // id, and its next mount attached through it — routed to nothing, "Process … not found" — while
    // the dock card, which reads the process's current manager, attached fine.
    const answeredBy = launch?.sessionManagerId;
    if (answeredBy) {
      const stale = ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId)
        ?.outputs.some((o) => o.type === 'pty' && o.sessionManagerId !== answeredBy);
      if (stale) {
        ctx.updateProcessState(processId, (s) => {
          for (const o of s.executions.find((e) => e.id === executionId)?.outputs ?? []) {
            if (o.type === 'pty') o.sessionManagerId = answeredBy;
          }
        });
      }
    }
    // Tab OR detached: a spawn answered after the user detached the desktop still belongs to it.
    // A tab-only lookup skipped the record, and a reload then spawned the terminal again.
    const ownership = membership.ownerOf(processId);
    if (!ownership) return;
    const desktopId = ownership.desktopId;
    const owner = ownership.process;
    // The turn moves under `pty:<id>`; a terminal that was never a pending command gets one here.
    const turnBlock = ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId);
    turnIndex.bound(executionId, sessionId, launch, {
      processId, desktopId, command: turnBlock?.command ?? launch?.command ?? '',
      startedAt: turnBlock?.startTime.getTime()
    });

    // A terminal rendered inside a desktop-level PTY tile IS that tile's PTY (restore reattaches
    // it there; a restart respawns it there). Its linkage belongs on the desktop process record,
    // not in a second attachment row that nothing restores — an attachment owned by a PTY tile is
    // never claimed, because only PowerShell processes run the inline-PTY verification.
    //
    // The block is stamped with the process it now runs, exactly as a block restore made to
    // attach is. A spawn block otherwise carried no attachSessionId, so the next verify of this
    // tile (a reconnect's rebind, or a reload) did not recognise it as the process's terminal and
    // appended a second block whose `process:attach` took the pipe. InlinePtyTerminal reads the
    // prop only on mount, so stamping a mounted block does not re-attach it.
    if (owner?.type === 'pty') {
      ctx.updateProcessState(processId, (s) => {
        const pty = s.executions.find((e) => e.id === executionId)?.outputs.find((o) => o.type === 'pty');
        if (pty && pty.type === 'pty' && pty.attachSessionId !== sessionId) pty.attachSessionId = sessionId;
        // Where it started, for the block's header. `cwd` is otherwise only a spawn REQUEST (absent
        // for every typed line); InlinePtyTerminal reads it on mount only, so stamping is inert.
        if (pty && pty.type === 'pty' && launch?.cwd && !pty.cwd) pty.cwd = launch.cwd;
      });
      bindDesktopPtyDaemon(processId, sessionId, launch?.sessionManagerId, launch?.cwd, launch?.repo);
      return;
    }

    const execution = ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId);

    // Stamp the daemon that owns this session. Restore compares it against the daemon it then
    // reaches; without it, a restart is indistinguishable from the process having exited, and the
    // record gets deleted (see reattachPtySessions).
    // In a console, a terminal on another of its machines is that machine's shell's: restore asks that session for it.
    const inShell = execution?.outputs.find((o) => o.type === 'pty')?.sessionManagerId;
    const shell = consoleStore.shellRow(consoleStore.machineShellsOf(processId).find((s) => s.sessionManagerId === inShell)?.processId);
    const holder = shell ?? owner;
    const ownerSmId = holder?.sessionManagerId;
    const daemonInstanceId = ownerSmId
      ? sessionManagerStore.getSessionManager(ownerSmId)?.daemonInstanceId
      : undefined;

    // What was actually spawned — an alias's expansion, not the typed text — so a restart runs a
    // program the host has (see inline-pty-restart). A block that attached rather than spawned
    // names no program; it keeps what the record already held.
    const ptyOut = execution?.outputs.find((o) => o.type === 'pty');
    const recorded = restore.recordedPty(sessionId);

    // What ran and where, recorded so a restart after the daemon went away runs the same program in
    // the same directory (see utils/process-resume). The daemon's own answer when it gave one — it
    // spawned, so it knows; nothing here has to guess. Otherwise (an attach, or an older daemon):
    // the block's own launch, else what the record already held, else the session's directory now,
    // which for a fresh spawn is where it started.
    const cwd = launch?.cwd
      || (ptyOut && ptyOut.type === 'pty' ? ptyOut.cwd : undefined)
      || recorded?.cwd
      || (ownerSmId ? sessionManagerStore.getCwd(ownerSmId) || undefined : undefined);
    const argv = launch?.command
      ? [launch.command, ...(launch.args ?? [])]
      : ptyOut && ptyOut.type === 'pty' && ptyOut.command
        ? [ptyOut.command, ...ptyOut.args]
        : recorded?.argv ?? undefined;

    // The block's header says where the terminal runs (ExecutionBlock); the spawn request named no
    // directory for a typed line, so the answer is stamped on now.
    // With the repository the daemon read there, which a docked tile carries as its `startRepo`.
    const repo = launch?.repo;
    if (ptyOut && ptyOut.type === 'pty' && ((cwd && !ptyOut.cwd) || (repo && !ptyOut.repo))) {
      ctx.updateProcessState(processId, (s) => {
        const pty = s.executions.find((e) => e.id === executionId)?.outputs.find((o) => o.type === 'pty');
        if (pty && pty.type === 'pty' && cwd && !pty.cwd) pty.cwd = cwd;
        if (pty && pty.type === 'pty' && repo && !pty.repo) pty.repo = repo;
      });
    }

    sendLayoutCommand('desktop:recordAttachment', {
      desktopId,
      id: sessionId,
      kind: 'pty',
      ownerProcessId: holder?.id ?? processId,
      command: execution?.command ?? '',
      sourceKind: holder?.source?.kind,
      sourceUri: holder?.source?.uri,
      daemonInstanceId,
      ...(cwd || argv ? { payload: { ...(cwd ? { cwd } : {}), ...(argv ? { argv } : {}) } } : {})
    });
    restore.noteInlinePty(desktopId, {
      sessionId,
      command: execution?.command ?? '',
      ownerProcessId: holder?.id ?? processId,
      daemonInstanceId,
      cwd,
      argv
    });
  }

  /** Drops a recorded inline PTY session once it exits, is killed, or fails to reattach. */
  function forgetInlinePtySession(sessionId: string) {
    runtime.dropLiveSession(sessionId);
    restore.dropInlinePty(sessionId);
    send('desktop:forgetAttachment', forgetPayload(sessionId));
  }

  return { recordInlinePtySession, forgetInlinePtySession };
}
