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
import { interruptions } from './interruptions.svelte';
import type { RestartResult } from '$lib/utils/process-resume';

export interface ProcessInterruptedPayload {
  sessionManagerId?: string;
  processIds?: string[];
  reason?: string;
  daemonInstanceId?: string;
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
  /** Starts a fresh inline terminal under `ownerProcessId`, saying whether it did. */
  spawnInline(ownerProcessId: string, commandLine: string, sessionManagerId?: string, sessionId?: string):
    RestartResult | Promise<RestartResult>;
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
    const byOwner = new Map<string, { sessionId: string; command: string }[]>();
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
        list.push({ sessionId, command: e.command });
        byOwner.set(ownerProcessId, list);
      }
    }

    for (const [ownerProcessId, lost] of byOwner) {
      for (const { sessionId } of lost) deps.dropFromReverify(sessionId);
      interruptions.report({
        sessionManagerId: payload.sessionManagerId ?? '',
        sessionIds: [...new Set(lost.map((l) => l.sessionId))],
        reason: 'daemon-restarted',
        what: 'terminal',
        ownerProcessId,
        retire: (sessionId) => deps.forgetRecord(sessionId),
        restart: (sessionId) => {
          const entry = lost.find((l) => l.sessionId === sessionId);
          return deps.spawnInline(ownerProcessId, entry?.command ?? '', payload.sessionManagerId, sessionId);
        }
      });
    }
    return byOwner.size > 0;
  }

  return { handle };
}
