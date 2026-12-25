/**
 * Inline terminals whose daemon restarted underneath them, as the GUI backend's reconcile reports
 * them (`process:interrupted`, reason `daemon-restarted`).
 *
 * A restart is not an exit. The backend used to answer it with a clean `process:exited` per
 * process, which went down the exit path: the block ended as if the command had finished and the
 * session's layout record was FORGOTTEN — so a daemon restart silently erased what the desktop
 * held, with no tombstone and no interruption. Here the block is ended in place (its own pane
 * marker becomes the tombstone, above the last screen it had), the record is KEPT, and the loss is
 * reported to `interruptions` with Dismiss (which retires the record) and Restart.
 *
 * Restore's reconnect re-verify reaches the same verdict for the same sessions through
 * `sm:list-processes`. Whichever lands first wins: a session already reported as a restart is
 * skipped here, and one settled here leaves restore's re-verify set so it is not tombstoned twice.
 */

import type { Execution } from '$lib/types';
import type { ResumeTarget } from './resume-records';
import { interruptions } from './interruptions.svelte';
import { parseContinuable, parseResumable, returnsBy, type RestartChoice, type RestartResult, type ResumeCommand } from '$lib/utils/process-resume';
import { pressRunsAgain } from '$lib/utils/run-again';

export interface ProcessInterruptedPayload {
  sessionManagerId?: string;
  processIds?: string[];
  reason?: string;
  /** What they went with when it was not the daemon (see `Interruption.lostWith`). */
  lostWith?: string;
  daemonInstanceId?: string;
  /** The host whose daemon restarted, when the reporter knows it (`sm:retired`). */
  connectionKey?: string;
  /** OSC 7577: the resume command each casualty's program recorded, as its daemon answered (`resumable`). */
  resumable?: unknown;
  /** What a stop or replace cut off and the daemon decided comes back by itself (`continuable`, its shutdown ledger). */
  continuable?: unknown;
}

export interface InlinePtyInterruptionDeps {
  /** Every desktop process's executions, keyed by the owning process id. */
  processStates(): Iterable<[string, { executions: Execution[] }]>;
  /** The daemon process a block's live spawn is bound to, if any. */
  liveSession(executionId: string): string | undefined | null;
  /** Ends a terminal block without an exit code. */
  completePtyExecution(executionId: string, exitCode: number | null): void;
  /** Removes the session from restore's reconnect re-verify set (NOT its layout record). */
  dropFromReverify(sessionId: string): void;
  /** Retires the session's layout record — the user's Dismiss. */
  forgetRecord(sessionId: string): void;
  /** Starts a fresh inline terminal under `ownerProcessId`, saying whether it did. `byItself`: see `RestartRecord.byItself`. */
  spawnInline(ownerProcessId: string, commandLine: string, sessionManagerId?: string, sessionId?: string,
    choice?: RestartChoice, byItself?: boolean): RestartResult | Promise<RestartResult>;
  /** Runs a recorded OSC 7577 resume command as a fresh inline terminal under `ownerProcessId`. */
  resumeInline?(ownerProcessId: string, cmd: ResumeCommand, sessionManagerId?: string, sessionId?: string): RestartResult | Promise<RestartResult>;
  /**
   * Appends a fresh terminal block under `ownerProcessId` and returns its id (null when the owner is gone): the
   * spawn a resume target runs (`resume-records.ts`), for a replace's Continue.
   */
  spawnTerminal?(ownerProcessId: string, label: string,
    info: { command: string; args: string[]; sessionManagerId?: string; cwd?: string; continueOf?: string }): string | null;
  /** Whether restarting this session will have to ask where (see `Interruption.restartNeedsCwd`). */
  restartNeedsCwd?(sessionId: string, commandLine: string): boolean;
  /**
   * Takes a lost block off its owner once a restart has started its replacement. The restart's
   * block is the terminal now; the dead one above it, still showing its last screen, read as a
   * second terminal that had been appended instead of the first one restarted.
   */
  removeBlock(ownerProcessId: string, executionId: string): void;
}

export function createInlinePtyInterruption(deps: InlinePtyInterruptionDeps) {
  /** True when anything changed (the caller flushes). */
  function handle(payload: ProcessInterruptedPayload): boolean {
    if (payload.reason !== 'daemon-restarted') return false;
    const ids = (payload.processIds ?? []).filter(
      (id) => !!id && interruptions.reasonFor(id) !== 'daemon-restarted'
    );
    if (ids.length === 0) return false;
    const wanted = new Set(ids);

    // owner process -> sessions lost under it, with the command line each block ran.
    const byOwner = new Map<string, { sessionId: string; command: string; executionId: string }[]>();
    for (const [ownerProcessId, state] of deps.processStates()) {
      for (const e of state.executions) {
        if (e.endTime || e.lostSessionId) continue;
        const live = deps.liveSession(e.id);
        const sessionId = live && wanted.has(live)
          ? live
          : e.outputs.flatMap((o) =>
            o.type === 'pty' && o.attachSessionId && wanted.has(o.attachSessionId) ? [o.attachSessionId] : [])[0];
        if (!sessionId) continue;
        deps.completePtyExecution(e.id, null);
        const list = byOwner.get(ownerProcessId) ?? [];
        list.push({ sessionId, command: e.command, executionId: e.id });
        byOwner.set(ownerProcessId, list);
      }
    }

    const resumable = parseResumable(payload.resumable);
    const continuable = parseContinuable(payload.continuable);
    for (const [ownerProcessId, lost] of byOwner) {
      for (const { sessionId } of lost) deps.dropFromReverify(sessionId);
      // Replaced only once the new one started: a refused restart or resume leaves the lost block,
      // and its marker says why.
      const replaced = (sessionId: string) => (result: RestartResult): RestartResult => {
        if (result.ok) {
          for (const l of lost) if (l.sessionId === sessionId) deps.removeBlock(ownerProcessId, l.executionId);
        }
        return result;
      };
      interruptions.report({
        sessionManagerId: payload.sessionManagerId ?? '',
        ...(payload.connectionKey ? { connectionKey: payload.connectionKey } : {}),
        sessionIds: [...new Set(lost.map((l) => l.sessionId))],
        reason: 'daemon-restarted',
        what: 'terminal',
        ...(payload.lostWith === 'terminal-host' ? { lostWith: 'terminal-host' as const } : {}),
        ownerProcessId,
        retire: (sessionId) => deps.forgetRecord(sessionId),
        restartNeedsCwd: deps.restartNeedsCwd
          ? (sessionId) => deps.restartNeedsCwd!(sessionId, lost.find((l) => l.sessionId === sessionId)?.command ?? '')
          : undefined,
        runsAgain: (sessionId) => pressRunsAgain(continuable[sessionId], {
          command: lost.find((l) => l.sessionId === sessionId)?.command ?? ''
        }),
        restart: (sessionId, choice, byItself) => {
          const command = lost.find((l) => l.sessionId === sessionId)?.command ?? '';
          const result = deps.spawnInline(ownerProcessId, command, payload.sessionManagerId, sessionId, choice, byItself);
          return result instanceof Promise ? result.then(replaced(sessionId)) : replaced(sessionId)(result);
        },
        resumeCommand: (sessionId) => resumable[sessionId],
        resume: deps.resumeInline
          ? (sessionId) => {
            const cmd = resumable[sessionId];
            if (!cmd) return { ok: false, message: 'Not resumed: no resume command was recorded for this terminal.' };
            const result = deps.resumeInline!(ownerProcessId, cmd, payload.sessionManagerId, sessionId);
            return result instanceof Promise ? result.then(replaced(sessionId)) : replaced(sessionId)(result);
          }
          : undefined,
        // Continue's target: a fresh block under the same owner, on the session as it is now; the lost block goes
        // once the new one is there, as for a resume from the marker.
        resumeTarget: deps.spawnTerminal
          ? (sessionId): ResumeTarget => ({
            surface: 'terminal',
            spawn: (label, info) => {
              const id = deps.spawnTerminal!(ownerProcessId, label, { ...info, sessionManagerId: payload.sessionManagerId, continueOf: sessionId });
              if (id) replaced(sessionId)({ ok: true });
              return id;
            }
          })
          : undefined,
        // Whether it comes back by itself, and how, is the daemon's decision.
        autoRestart: (sessionId) => returnsBy(continuable[sessionId]),
        gone: (sessionId) => continuable[sessionId]?.gone
      });
    }
    return byOwner.size > 0;
  }

  return { handle };
}
