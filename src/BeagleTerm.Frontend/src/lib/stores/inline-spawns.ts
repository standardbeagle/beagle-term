/**
 * Spawns of inline terminals that are still out: each one from the request to its answer, whether the block's component
 * is mounted or not. An answer binds the process to its block, a refusal ends the block or is sent again, and what
 * nobody waits for any more is killed when it lands.
 */
import { type DesktopContext, endExecution } from './desktop-shared';
import type { DesktopMembership } from './desktop-membership';
import type { ProcessRuntime } from './process-runtime';
import type { DesktopRestore } from './desktop-restore';
import type { ExecutionActions } from './execution-actions.svelte';
import { flushSync } from 'svelte';
import { send, on, onConnectionChange } from '$lib/stores/messages';
import type { DesktopProcess } from '$lib/types/desktop';
import type { TileStart } from '$lib/types/terminal';
import { tryRequest, silenceDeadline } from './rpc';
import { processStore, type SpawnPlacement } from './process.svelte';
import { HELD_STARTED_NOTE } from '$lib/utils/replace-flow';
import { UNMEASURED_SPAWN } from '$lib/utils/pty-attach';
import { spawnedLaunch, type SpawnedLaunch } from './launch';

/** What an inline terminal spawned — enough to send the same spawn again (see registerInlineSpawn). */
export interface InlineSpawnRequest {
  command: string;
  args?: string[];
  cols: number;
  rows: number;
  cwd?: string;
  /** A "Start again": the daemon's kept request (see the pty output's `respawnOf`). */
  respawnOf?: string;
  /** A restart of a terminal a stop or replace cut off (see the pty output's `continueOf`). */
  continueOf?: string;
  /** A terminal opened beside another (see the pty output's `cwdOf`). */
  cwdOf?: string;
}

/** The `code` the backend puts on a refusal from a daemon that no longer knows the manager. */
const SESSION_MANAGER_GONE = 'session-manager-gone';
/** The `code` on a spawn refusal after the user cancelled its wait for an agent slot. */
const SLOT_CANCELLED = 'slot-cancelled';
/** The `code` on a refusal that asks the user: may the terminal's helper be compiled on the other computer. */
const REMOTE_COMPILE = 'remote-compile';


/** The note on a terminal that another window started, and that was over before this window asked. */
const ENDED_ELSEWHERE_NOTE = 'Another window started this, and it has ended.';

/** The note a block ends with when its agent-slot wait ended without starting, by how it ended. */
export function slotCancelledNote(why: string | undefined, program: string): string {
  switch (why) {
    case 'expired':
      return `The wait for an agent slot ran out; ${program} did not start`;
    default:
      return `Cancelled while waiting for an agent slot; ${program} did not start`;
  }
}

export interface InlineSpawnsDeps {
  ctx: DesktopContext;
  runtime: ProcessRuntime;
  membership: DesktopMembership;
  exec: ExecutionActions;
  restore: Pick<DesktopRestore, 'bringBackDesktopPty'>;
  recordInlinePtySession(executionId: string, sessionId: string, launch?: SpawnedLaunch): void;
  /** Ends the blocks of a process that was over before this page asked for it (inline-pty-ends.ts). */
  settleExitedInlinePty(sessionId: string, exitCode: number | null): boolean;
}

export type InlineSpawns = ReturnType<typeof createInlineSpawns>;

export function createInlineSpawns(deps: InlineSpawnsDeps) {
  const { ctx, runtime, membership, exec, restore, recordInlinePtySession, settleExitedInlinePty } = deps;
  const { updateProcess, setForeground } = ctx;

  /**
   * Inline PTY spawns still in flight, execution id → the spawn's correlation id.
   *
   * The spawn is a component's act, but the component can be unmounted before the reply lands
   * (a desktop switch during spawn latency). Its `process:spawned` listener dies with it, and a
   * replacement mounted for the same execution would spawn AGAIN — the first process then runs
   * unseen, with nothing holding its id to kill it. So the store, which outlives the component,
   * carries the pending spawn: a remount adopts it instead of spawning, and the store binds the
   * process to the execution itself when the reply arrives, mounted component or not.
   */
  const pendingInlineSpawns = new Map<string, string>();
  /** The silence deadline of each pending inline spawn, by execution id. */
  const inlineSpawnDeadlines = new Map<string, () => void>();
  /**
   * Spawns this page gave up on, correlation id → execution id. A reply that still lands for one
   * is a process nothing on screen holds, so it is killed rather than bound. Bounded: only the
   * most recent are kept, which is all a late reply can belong to.
   */
  const abandonedInlineSpawns = new Map<string, string>();
  const ABANDONED_INLINE_SPAWNS_MAX = 64;
  /** Mounted terminals waiting on a spawn, told when the store ends it. */
  const inlineSpawnFailureListeners = new Map<string, Set<(message: string) => void>>();
  /** Mounted terminals waiting on a spawn, told the correlation id the store resent it under. */
  const inlineSpawnResendListeners = new Map<string, Set<(correlationId: string) => void>>();
  /**
   * What each pending inline spawn asked for, so a spawn the daemon refused because it no longer
   * knows the session manager can be sent again after the rebind — once (`retried`).
   */
  const inlineSpawnRequests = new Map<string, InlineSpawnRequest & { retried: boolean }>();

  /**
   * Silence budget for an inline spawn. `rpc:progress` heartbeats restart it, so a slow spawn (a
   * cold session resolving its command) is never mistaken for a dead one.
   */
  const INLINE_SPAWN_SILENCE_MS = 30_000;

  /** The program an inline spawn names, for saying what did not start. */
  function inlineSpawnProgram(executionId: string): string {
    const command = inlineSpawnRequests.get(executionId)?.command;
    return command?.split(/[\\/]/).pop()?.replace(/\.(exe|cmd|bat)$/i, '') || 'the program';
  }

  /**
   * @param request What was spawned. Given, a refusal coded `session-manager-gone` is recovered
   *   (see {@link respawnAfterSessionManagerGone}); without it there is nothing to resend.
   */
  function registerInlineSpawn(executionId: string, correlationId: string, request?: InlineSpawnRequest) {
    const previous = inlineSpawnRequests.get(executionId);
    clearInlineSpawn(executionId);
    pendingInlineSpawns.set(executionId, correlationId);
    // A re-registration for the same block (the resend) keeps its retry spent.
    if (request) inlineSpawnRequests.set(executionId, { ...request, retried: previous?.retried ?? false });
    inlineSpawnDeadlines.set(executionId, silenceDeadline(correlationId, INLINE_SPAWN_SILENCE_MS, () =>
      failInlineSpawn(executionId, 'The terminal did not start — the backend stopped answering the spawn.')));
  }

  /** See DesktopContext.spawnInlineNow. A block that already has a spawn pending or a process bound is left alone. */
  function spawnInlineNow(executionId: string,
    request: { sessionManagerId: string; command: string; args: string[]; cwd?: string; continueOf: string }) {
    if (pendingInlineSpawns.has(executionId) || runtime.liveSession(executionId) !== undefined) return;
    const spawn: InlineSpawnRequest = {
      command: request.command, args: request.args, cols: UNMEASURED_SPAWN.cols, rows: UNMEASURED_SPAWN.rows,
      ...(request.cwd ? { cwd: request.cwd } : {}), continueOf: request.continueOf
    };
    const correlationId = processStore.spawnProcess(request.sessionManagerId, spawn.command, spawn.cols, spawn.rows,
      spawn.args, true, spawn.cwd, undefined, inlineSpawnPlacement(executionId), spawn.continueOf, undefined, undefined, undefined,
      tileStartOf(executionId));
    registerInlineSpawn(executionId, correlationId, spawn);
  }

  function getPendingInlineSpawn(executionId: string): string | undefined {
    return pendingInlineSpawns.get(executionId);
  }

  /** Forgets a pending spawn and its deadline. */
  function clearInlineSpawn(executionId: string) {
    pendingInlineSpawns.delete(executionId);
    inlineSpawnRequests.delete(executionId);
    inlineSpawnDeadlines.get(executionId)?.();
    inlineSpawnDeadlines.delete(executionId);
  }

  /**
   * Gives up on a pending spawn: forgets it, and remembers its correlation id (bounded) so a reply
   * that still lands is killed instead of bound. False when nothing was pending for the block.
   */
  function abandonInlineSpawn(executionId: string): boolean {
    const correlationId = pendingInlineSpawns.get(executionId);
    if (correlationId === undefined) return false;
    clearInlineSpawn(executionId);
    abandonedInlineSpawns.set(correlationId, executionId);
    if (abandonedInlineSpawns.size > ABANDONED_INLINE_SPAWNS_MAX) {
      abandonedInlineSpawns.delete(abandonedInlineSpawns.keys().next().value!);
    }
    return true;
  }

  /**
   * Ends a pending inline spawn that will never be answered — the link dropped, or the backend
   * went silent. The block ends with the error ON it (so a remount shows the failure instead of
   * reusing a dead request or spawning again), its Stop goes straight to Dismiss, and a mounted
   * terminal is told so it stops waiting.
   */
  function failInlineSpawn(executionId: string, message: string, cancelled = false, startAgain?: { respawnId?: string; remoteCompile?: true }) {
    if (!abandonInlineSpawn(executionId)) return;

    const processId = ctx.getExecutionProcess(executionId);
    if (processId) {
      ctx.updateProcessState(processId, (s) => {
        const e = s.executions.find((x) => x.id === executionId);
        if (!e || e.endTime) return;
        // A spawn the user cancelled (its agent-slot wait) is not a fault: a note, and an ending
        // they caused, so nothing is filed to come back to.
        // A cancelled agent-slot wait carries the id the daemon kept its request under: "Start again".
        e.outputs = [...e.outputs, cancelled
          ? { type: 'info', message, ...(startAgain ? { startAgain } : {}) }
          : { type: 'error', message },
          // A tile can be started again whatever went wrong: if it did start after all, the daemon gives that process.
          ...(!cancelled && tileStartOf(executionId) ? [{ type: 'info' as const, message: 'Not started in this window.', startAgain: {} }] : [])];
        endExecution(e, { exit: -1, reason: cancelled ? 'stopped' : 'failed-start' });
      });
    }
    for (const listener of [...(inlineSpawnFailureListeners.get(executionId) ?? [])]) listener(message);
    flushSync();
  }

  function listen<T>(listeners: Map<string, Set<(value: T) => void>>, executionId: string,
    listener: (value: T) => void): () => void {
    let set = listeners.get(executionId);
    if (!set) listeners.set(executionId, set = new Set());
    set.add(listener);
    return () => {
      set!.delete(listener);
      if (set!.size === 0 && listeners.get(executionId) === set) listeners.delete(executionId);
    };
  }

  /** A mounted terminal's subscription to its spawn being ended by the store. */
  function onInlineSpawnFailed(executionId: string, listener: (message: string) => void): () => void {
    return listen(inlineSpawnFailureListeners, executionId, listener);
  }

  /**
   * A mounted terminal's subscription to its spawn being sent again under a new correlation id
   * (after a `session-manager-gone` refusal) — the id its `process:spawned` will now carry.
   */
  function onInlineSpawnResent(executionId: string, listener: (correlationId: string) => void): () => void {
    return listen(inlineSpawnResendListeners, executionId, listener);
  }

  /**
   * The daemon refused the spawn because it no longer knows the session manager: it restarted
   * while this page stayed up. Nothing was started, so resending is safe — once, exactly as
   * `sm:exec`'s retry (execution-launch.ts `retryAfterSessionManagerGone`): rebind the owning
   * process under its own key, then spawn again under the new id with a fresh correlation id. A
   * second refusal, a failed rebind, or nothing to resend ends the block with the refusal.
   *
   * The spawn stays pending through the rebind, so a dropped link still ends it; its silence
   * deadline is paused, because the rebind is a connect with its own deadline (a cold remote one
   * runs well past 30s) and its heartbeats carry the connect's id, not the spawn's. The resend is
   * registered afresh, so it has the full deadline again. A block the user stopped, dismissed or
   * cleared while the rebind was out is not spawned again behind their back.
   */
  function respawnAfterSessionManagerGone(executionId: string, refusal: string) {
    const refused = pendingInlineSpawns.get(executionId);
    const request = inlineSpawnRequests.get(executionId);
    const processId = ctx.getExecutionProcess(executionId);
    if (refused === undefined || !request || request.retried || !processId || !ctx.rebindProcess) {
      failInlineSpawn(executionId, refusal);
      return;
    }
    request.retried = true;
    inlineSpawnDeadlines.get(executionId)?.();
    inlineSpawnDeadlines.delete(executionId);

    void ctx.rebindProcess(processId).then((sessionManagerId) => {
      // Ended while the rebind was out (link dropped, page cleaned up): nothing left to resend.
      if (pendingInlineSpawns.get(executionId) !== refused) return;
      const block = ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId);
      if (exec.isDismissed(executionId) || !block || block.endTime) {
        failInlineSpawn(executionId, refusal);
        return;
      }
      if (block.stopRequested) {
        failInlineSpawn(executionId, 'The terminal was stopped before it started.');
        return;
      }
      if (!sessionManagerId) {
        failInlineSpawn(executionId, refusal);
        return;
      }
      // The block names its process's manager (kill, input and restore address it by that), so
      // it moves to the new one before the spawn goes out.
      ctx.updateProcessState(processId, (s) => {
        const e = s.executions.find((x) => x.id === executionId);
        if (!e) return;
        e.sessionManagerId = sessionManagerId;
        for (const o of e.outputs) if (o.type === 'pty') o.sessionManagerId = sessionManagerId;
      });
      const correlationId = processStore.spawnProcess(
        sessionManagerId, request.command, request.cols, request.rows, request.args, true, request.cwd, request.respawnOf,
        inlineSpawnPlacement(executionId), request.continueOf, undefined, request.cwdOf, undefined, tileStartOf(executionId));
      registerInlineSpawn(executionId, correlationId, request);
      for (const listener of [...(inlineSpawnResendListeners.get(executionId) ?? [])]) listener(correlationId);
      flushSync();
    });
  }

  /**
   * A tile whose command did run, on a server that has stopped since: it is brought back as any tile a restart cut off
   * (the daemon's verdict, a tombstone, Restart), not started by this window and not called finished.
   */
  function bringBackLostTile(executionId: string, daemonProcessId: string, daemonInstanceId: string): boolean {
    const tileId = tileStartOf(executionId)?.startOf;
    const owner = tileId ? membership.ownerOf(tileId) : undefined;
    if (!tileId || !owner) return false;
    const sessionKey = owner.process.sessionKey ?? tileId;
    const bind = (p: DesktopProcess) => ({ ...p, daemonProcessId, daemonInstanceId, sessionKey });
    // A detached desktop's tile is verified when it is reattached.
    if (owner.detached) membership.updateDetached(owner.desktopId, tileId, bind);
    else updateProcess(owner.desktopId, tileId, bind);
    send('desktop:updateProcess', { processId: tileId, daemonProcessId, daemonInstanceId, sessionKey });
    exec.removeExecutions(tileId, (e) => e.id !== executionId);
    if (!owner.detached) void restore.bringBackDesktopPty(owner.desktopId, tileId);
    return true;
  }

  /** A tile whose spawn was answered after its block gave up on it: a block on that process takes the failed one's place. */
  function showLateTile(executionId: string, p: { processId: string; sessionManagerId?: string; command?: string; args?: string[]; cwd?: string;
    ended?: { lostWith?: string | null } }): boolean {
    const tileId = tileStartOf(executionId)?.startOf;
    const tile = tileId && membership.ownerOf(tileId)?.process;
    const sessionManagerId = p.sessionManagerId ?? (tile ? tile.sessionManagerId : undefined);
    if (!tile || !sessionManagerId) return false;
    if (p.ended?.lostWith) return bringBackLostTile(executionId, p.processId, p.ended.lostWith);
    if (p.ended) return true;
    processStore.adoptProcess(p.processId, sessionManagerId, p.command ?? tile.command ?? '');
    const shown = exec.createDesktopPtyTerminal(tile.id, { command: tile.command, args: tile.args }, { sessionManagerId, attachSessionId: p.processId });
    if (!shown) return false;
    recordInlinePtySession(shown, p.processId, spawnedLaunch(p));
    exec.removeExecutions(tile.id, (e) => e.id !== executionId);
    flushSync();
    return true;
  }

  /** The tile a block's spawn starts (terminal-blocks.ts createDesktopPtyTerminal); undefined for a block in a shell's console. */
  function tileStartOf(executionId: string): TileStart | undefined {
    const processId = ctx.getExecutionProcess(executionId);
    const pty = processId && ctx.getProcessState(processId)?.executions.find((e) => e.id === executionId)?.outputs.find((o) => o.type === 'pty');
    return pty && pty.type === 'pty' && pty.tileStart ? { ...pty.tileStart } : undefined;
  }

  /**
   * Where an inline terminal block lives, for its spawn: the desktop, the console process that holds it, and the block.
   * Only for a block in a shell's console — a desktop-level PTY tile is brought back by its own restore.
   */
  function inlineSpawnPlacement(executionId: string): SpawnPlacement | undefined {
    const ownerProcessId = ctx.getExecutionProcess(executionId);
    if (!ownerProcessId) return undefined;
    const owner = membership.ownerOf(ownerProcessId);
    if (!owner || owner.process.type === 'pty') return undefined;
    return { desktopId: owner.desktopId, ownerProcessId, executionId };
  }

  /** The note a held terminal carries once the server update's Continue has started it. */
  function noteHeldStarted(executionId: string): boolean {
    const processId = ctx.getExecutionProcess(executionId);
    if (!processId) return false;
    let noted = false;
    ctx.updateProcessState(processId, (s) => {
      const e = s.executions.find((x) => x.id === executionId);
      if (!e || e.outputs.some((o) => o.type === 'info' && o.message === HELD_STARTED_NOTE)) return;
      e.outputs = [...e.outputs, { type: 'info', message: HELD_STARTED_NOTE }];
      noted = true;
    });
    return noted;
  }

  /**
   * A held spawn started on the new server (Continue). The block that asked for it — still here — bound it from
   * `process:spawned`; a page that no longer has it (a reload while it was held) renders it in place now, the way restore
   * renders a terminal it did not spawn. Either way the block says it started after the update.
   */
  function adoptContinuedSpawn(p: {
    processId?: string; sessionManagerId?: string; ownerProcessId?: string; executionId?: string;
    command?: string; args?: string[]; cwd?: string;
  }): boolean {
    if (!p.processId || !p.ownerProcessId) return false;
    const own = processStore.getProcess(p.processId);
    if (own) {
      const executionId = p.executionId && ctx.getExecutionProcess(p.executionId) ? p.executionId : undefined;
      return executionId ? noteHeldStarted(executionId) : false;
    }
    if (!membership.ownerOf(p.ownerProcessId) || !p.sessionManagerId) return false;
    processStore.adoptProcess(p.processId, p.sessionManagerId, p.command ?? '');
    const executionId = exec.createPtyExecutionForProcess(p.ownerProcessId, p.command || '(continued)', {
      args: p.args ?? [],
      attachSessionId: p.processId,
      sessionManagerId: p.sessionManagerId,
      ...(p.cwd ? { cwd: p.cwd } : {})
    });
    return executionId ? noteHeldStarted(executionId) : false;
  }

  /**
   * "Start again" on a block whose agent-slot wait ended without starting: a fresh block under the
   * same owner, spawning the request the DAEMON kept (`respawnOf` — command, args, directory and
   * environment as first asked, never rebuilt from this page); the block's own command line only
   * labels it. It is an ordinary spawn, so it waits for a slot again. The ended block goes once the
   * new one is on screen. A daemon that no longer has the request answers `respawn-gone`, which the
   * new block shows.
   */
  function startAgainAfterSlotWait(executionId: string): { ok: boolean; message?: string } {
    const owner = ctx.getExecutionProcess(executionId);
    const block = owner ? ctx.getProcessState(owner)?.executions.find((e) => e.id === executionId) : undefined;
    if (!owner || !block) return { ok: false, message: 'Not started: the tab this terminal belonged to is no longer open.' };
    const note = block.outputs.find((o): o is Extract<typeof o, { type: 'info' }> => o.type === 'info' && !!o.startAgain);
    const pty = block.outputs.find((o): o is Extract<typeof o, { type: 'pty' }> => o.type === 'pty');
    if (!note?.startAgain) return { ok: false, message: 'Nothing to start again.' };
    const { replaces, launch } = note.startAgain;
    const held = membership.ownerOf(owner);
    const tile = replaces && held?.process.type === 'pty' ? held : undefined;
    const sessionManagerId = held?.process.sessionManagerId ?? pty?.sessionManagerId ?? block.sessionManagerId;
    const id = exec.createPtyExecutionForProcess(owner, block.command, {
      ...(pty?.command || !launch ? { command: pty?.command, args: pty?.args ?? [] } : { command: launch.command, args: launch.args ?? [] }),
      sessionManagerId,
      cwd: pty?.cwd ?? launch?.cwd ?? undefined,
      // What the process that never ran was to continue is taken by it: the daemon would answer with that one's end.
      ...(note.startAgain.respawnId ? { respawnOf: note.startAgain.respawnId }
        : { cwdOf: pty?.cwdOf, ...(replaces ? {} : { continueOf: pty?.continueOf }) }),
      ...(tile ? { tileStart: { startOf: tile.process.id, replaces } } : pty?.tileStart ? { tileStart: pty.tileStart } : {})
    });
    if (!id) return { ok: false, message: 'Not started: the tab this terminal belonged to is no longer open.' };
    if (tile) {
      updateProcess(tile.desktopId, owner, (p) => ({ ...p, state: 'running', exitCode: undefined, exitOutcome: undefined }));
      setForeground(tile.desktopId, owner);
    }
    exec.removeExecutions(owner, (e) => e.id !== executionId);
    flushSync();
    return { ok: true };
  }

  /** "Allow and start": saves the yes for the computer of the block's session, then starts again. Not saved: nothing starts. */
  async function allowRemoteCompileAndStart(executionId: string): Promise<{ ok: boolean; message?: string }> {
    const owner = ctx.getExecutionProcess(executionId);
    const block = owner ? ctx.getProcessState(owner)?.executions.find((e) => e.id === executionId) : undefined;
    const sessionManagerId = (owner && membership.ownerOf(owner)?.process.sessionManagerId) ?? block?.sessionManagerId;
    const saved = await tryRequest('process:allow-remote-compile', { sessionManagerId });
    return saved.ok ? startAgainAfterSlotWait(executionId) : { ok: false, message: saved.error.message };
  }

  /**
   * A block retired while its spawn was out (cleared, its process closed, its desktop shut down):
   * the spawn is abandoned, so the process it brings up is killed when its reply lands instead of
   * being bound to a block that no longer exists and left running unseen.
   */
  runtime.onRetireExecution((executionId) => {
    abandonInlineSpawn(executionId);
  });

  /** Binds a pending inline spawn to its process, or drops it when the spawn failed. */
  function subscribe(): (() => void)[] {
    return [
      // Nothing answers a spawn this page sent once the link is down: the backend that held the
      // request is gone. Waiting on it is what left a block "running" with nothing behind it.
      onConnectionChange((change) => {
        if (change.status !== 'disconnected') return;
        for (const executionId of [...pendingInlineSpawns.keys()]) {
          failInlineSpawn(executionId, 'The terminal did not start — the link to the backend dropped.');
        }
        exec.settleUnanswered();
      }),
      on<{ processId?: string; sessionManagerId?: string; ownerProcessId?: string; executionId?: string; command?: string; args?: string[]; cwd?: string }>('process:drainContinued', (payload) => {
        if (adoptContinuedSpawn(payload ?? {})) flushSync();
      }),
      on<{ correlationId?: string; processId: string; sessionManagerId?: string; command?: string; args?: string[]; cwd?: string;
        existing?: boolean; ended?: { exitCode?: number | null; lostWith?: string | null } }>('process:spawned', (payload) => {
        if (!payload.correlationId) return;
        const abandoned = abandonedInlineSpawns.get(payload.correlationId);
        if (abandoned !== undefined) {
          abandonedInlineSpawns.delete(payload.correlationId);
          // A tile that is still here started after all: it is shown, not killed. Another window may show it by now.
          if (showLateTile(abandoned, payload) || payload.existing) return;
          send('process:kill', payload.sessionManagerId
            ? { processId: payload.processId, sessionManagerId: payload.sessionManagerId }
            : { processId: payload.processId });
          return;
        }
        for (const [executionId, correlationId] of pendingInlineSpawns) {
          if (correlationId !== payload.correlationId) continue;
          clearInlineSpawn(executionId);
          if (payload.ended?.lostWith && bringBackLostTile(executionId, payload.processId, payload.ended.lostWith)) {
            flushSync();
            return;
          }
          // A desktop-level PTY tile's terminal is one of these blocks too (createPtyProcess →
          // createDesktopPtyTerminal), so this is also how a new tile learns its daemon process:
          // recordInlinePtySession binds it onto the tile's desktop process record.
          recordInlinePtySession(executionId, payload.processId, spawnedLaunch(payload));
          if (payload.ended) {
            const owner = ctx.getExecutionProcess(executionId);
            if (owner) ctx.updateProcessState(owner, (s) => {
              const e = s.executions.find((x) => x.id === executionId);
              if (e) e.outputs = [...e.outputs, { type: 'info', message: ENDED_ELSEWHERE_NOTE }];
            });
            settleExitedInlinePty(payload.processId, payload.ended.exitCode ?? null);
          }
          flushSync();
          return;
        }
      }),
      on<{ correlationId?: string; code?: string; error?: string; respawnId?: string; why?: string }>('process:error', (payload) => {
        if (!payload.correlationId) return;
        for (const [executionId, correlationId] of [...pendingInlineSpawns]) {
          if (correlationId !== payload.correlationId) continue;
          // The store owns this refusal whatever the mounted terminal does (InlinePtyTerminal
          // leaves it alone), so the outcome never depends on which listener runs first.
          if (payload.code === SESSION_MANAGER_GONE) {
            respawnAfterSessionManagerGone(executionId, payload.error ?? 'Session manager not found');
          } else if (payload.code === SLOT_CANCELLED) {
            // The user cancelled its wait for an agent slot (fleet-allocation.md): nothing started.
            failInlineSpawn(executionId, slotCancelledNote(payload.why, inlineSpawnProgram(executionId)), true,
              typeof payload.respawnId === 'string' && payload.respawnId ? { respawnId: payload.respawnId } : undefined);
          } else if (payload.code === REMOTE_COMPILE) {
            // Nothing started: the block ends with the question, and its button is the yes. No answer is a no.
            failInlineSpawn(executionId, payload.error ?? 'A helper has to be compiled on the other computer first.', true, { remoteCompile: true });
          } else {
            // A refusal is the spawn's outcome: the block ends with it. Merely forgetting the
            // spawn left the block open with nothing pending, so its next mount (a tab switch)
            // spawned the same failing command again — on every switch.
            failInlineSpawn(executionId, payload.error ?? 'The terminal could not be started.');
          }
        }
      })
    ];
  }

  /** The page's layout is dropped: nobody waits for what was still out. */
  function reset() {
    for (const executionId of [...pendingInlineSpawns.keys()]) clearInlineSpawn(executionId);
    abandonedInlineSpawns.clear();
  }

  return {
    hasPending: (executionId: string) => pendingInlineSpawns.has(executionId),
    registerInlineSpawn, spawnInlineNow, getPendingInlineSpawn, failInlineSpawn, onInlineSpawnFailed, onInlineSpawnResent,
    tileStartOf, inlineSpawnPlacement, startAgainAfterSlotWait, allowRemoteCompileAndStart, subscribe, reset
  };
}
