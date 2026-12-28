/**
 * What a stop or replace cut off on a DETACHED desktop comes back by itself too.
 *
 * Restore verifies a desktop's inline terminals through the processes on its tabs, and a detached
 * desktop is not a tab: nothing connected its processes, so nothing verified its terminals, and the
 * daemon's shutdown ledger said "restart" to nobody. Those terminals stayed down until the user
 * reattached the desktop (within the ledger's 24h) — or for good. This pass does for a detached
 * desktop what the tab path does, without making it a tab: it connects the owner process's session
 * under its own key (the one a reattach uses, so the reattach finds the same manager), asks the
 * daemon about the recorded terminals, and restarts each one the daemon's ledger says comes back —
 * by the same rule (`returnsBy`), the same way (an agent's conversation from its resume record, a shell
 * or a command somebody asked to have run again from the recorded argv), naming the record it continues
 * (`continueOf`) so the daemon takes it once
 * and continues an agent that was working. The desktop's record is then moved to the new process
 * (record the new attachment, then forget the old), so reattaching the desktop attaches to it.
 *
 * Nothing here decides what comes back: the daemon's ledger does. A record the daemon does not say
 * restarts — exited, unverified, not re-runnable, already taken — is left exactly as it is, for the
 * reattach to report.
 */

import type { DesktopAttachmentWire, RecordedPtySession } from './desktop-shared';
import { verdictFor, type RestoreVerdicts } from './restore-verdict';
import {
  parseContinuable, parseResumable, returnsBy,
  type RestartRecord, type RestartResult, type ResumeCommand
} from '$lib/utils/process-resume';

/** A detached desktop as the layout reply carries it (only what this pass reads). */
export interface DetachedDesktopWire {
  id: string;
  detachedAt?: string | null;
  processes?: Array<{
    id: string;
    type?: string;
    command?: string | null;
    sourceKind?: string | null;
    sourceUri?: string | null;
    sessionKey?: string | null;
    connectionProfileId?: string | null;
  }>;
  attachments?: DesktopAttachmentWire[];
}

export type DetachedProcessWire = NonNullable<DetachedDesktopWire['processes']>[number];

/** What a restart spawn reports back: the process it started, and the instance of the daemon that runs it. */
export interface DetachedSpawned {
  processId: string;
  daemonInstanceId?: string;
  command: string;
  args: string[];
  cwd?: string;
}

/** How one restart is spawned with no block: the spawn's info, and a callback once the daemon answers. */
export type DetachedSpawn = (
  info: { command?: string; args: string[]; cwd?: string; continueOf?: string },
  onSpawned: (spawned: DetachedSpawned) => void
) => boolean;

export interface DetachedRestartDeps {
  /** Connects a detached desktop's process under its own session key; its session manager id, or null. */
  connect(desktopId: string, process: DetachedProcessWire): Promise<string | null>;
  /** `sm:list-processes` with `verify` for these records; the reply's verdicts, resumable and continuable. */
  list(sessionManagerId: string, records: RecordedPtySession[]):
    Promise<{ verdicts?: RestoreVerdicts; resumable?: unknown; continuable?: unknown } | null>;
  /** The restart plan (inline-pty-restart's restartInlinePty), spawning through `spawn`. */
  restart(rec: RestartRecord, sessionManagerId: string, spawn: (label: string, info: { command?: string; args: string[]; cwd?: string; continueOf?: string }) => string | null): RestartResult | Promise<RestartResult>;
  /** The resume path (inline-pty-restart's resumeInlinePty), spawning through `spawn`. */
  resume(cmd: ResumeCommand, sessionManagerId: string, continueOf: string, spawn: (label: string, info: { command?: string; args: string[]; cwd?: string; continueOf?: string }) => string | null): RestartResult;
  /** Sends one `process:spawn` for the desktop's owner process, with no block on screen. */
  spawn(desktopId: string, ownerProcessId: string, sessionManagerId: string): DetachedSpawn;
  /** Moves the desktop's record from the lost terminal to its restart: record the new one, then forget the old. */
  moveRecord(desktopId: string, lost: RecordedPtySession, ownerProcessId: string, spawned: DetachedSpawned): void;
  /** The connection key the process's recorded host has (connection.svelte's processConnectionKey). */
  keyOf(process: DetachedProcessWire): string;
  log(message: string): void;
}

/** Records of a detached desktop, grouped by the process that verifies them (its owner, else the desktop's anchor). */
export function detachedRecordsByOwner(d: DetachedDesktopWire): Map<string, RecordedPtySession[]> {
  const shells = (d.processes ?? []).filter((p) => (p.type ?? 'powershell') === 'powershell');
  const anchor = shells[0]?.id;
  const byOwner = new Map<string, RecordedPtySession[]>();
  for (const a of d.attachments ?? []) {
    if ((a.kind ?? 'pty') !== 'pty') continue;
    const owner = a.ownerProcessId && shells.some((p) => p.id === a.ownerProcessId) ? a.ownerProcessId : anchor;
    if (!owner) continue;
    const argv = Array.isArray(a.payload?.argv) && (a.payload!.argv as unknown[]).every((x) => typeof x === 'string')
      ? (a.payload!.argv as string[]) : null;
    const rec: RecordedPtySession = {
      sessionId: a.id,
      command: a.command ?? '',
      ownerProcessId: owner,
      daemonInstanceId: a.daemonInstanceId,
      cwd: typeof a.payload?.cwd === 'string' ? a.payload.cwd : null,
      argv
    };
    byOwner.set(owner, [...(byOwner.get(owner) ?? []), rec]);
  }
  return byOwner;
}

export function createDetachedRestart(deps: DetachedRestartDeps) {
  /** Records this page already restarted (or is restarting): never twice, whatever reconnects in between. */
  const handled = new Set<string>();

  async function restartOwner(desktopId: string, owner: DetachedProcessWire, records: RecordedPtySession[]): Promise<number> {
    const pending = records.filter((r) => !handled.has(r.sessionId));
    if (pending.length === 0) return 0;
    const sessionManagerId = await deps.connect(desktopId, owner).catch(() => null);
    if (!sessionManagerId) {
      deps.log(`[detached-restart] desktop ${desktopId}: ${owner.id} did not connect; its ${pending.length} terminal(s) wait for a reattach`);
      return 0;
    }
    const reply = await deps.list(sessionManagerId, pending).catch(() => null);
    if (!reply) {
      deps.log(`[detached-restart] desktop ${desktopId}: could not verify its terminals; they wait for a reattach`);
      return 0;
    }
    const continuable = parseContinuable(reply.continuable);
    const resumable = parseResumable(reply.resumable);
    let restarted = 0;
    for (const rec of pending) {
      if (handled.has(rec.sessionId)) continue;
      const verdict = verdictFor(reply.verdicts, rec.sessionId).verdict;
      if (verdict !== 'daemon-restarted') continue;
      const decision = continuable[rec.sessionId];
      // Ended with the computer: the reattach opens it, with the note of what ran in it. Nobody would see that here.
      if (decision?.gone) continue;
      const by = returnsBy(decision);
      const cmd = by === 'conversation' ? resumable[rec.sessionId] : undefined;
      // A conversation with no resume record is not started from its command line: that may hold its first prompt.
      if (!decision || !by || (by === 'conversation' && !cmd)) {
        if (decision) {
          deps.log(`[detached-restart] ${rec.sessionId} not restarted by itself: ${by ? 'its conversation has no resume record' : decision.why}`);
        }
        continue;
      }
      handled.add(rec.sessionId);
      const sendSpawn = deps.spawn(desktopId, owner.id, sessionManagerId);
      const spawnFor = (_label: string, info: { command?: string; args: string[]; cwd?: string; continueOf?: string }) =>
        sendSpawn({ ...info, continueOf: rec.sessionId }, (spawned) => deps.moveRecord(desktopId, rec, owner.id, spawned))
          ? `detached-restart:${rec.sessionId}` : null;
      try {
        const result = await (cmd
          ? deps.resume(cmd, sessionManagerId, rec.sessionId, spawnFor)
          : deps.restart({ command: rec.command, argv: rec.argv, cwd: rec.cwd, continueOf: rec.sessionId, byItself: true }, sessionManagerId, spawnFor));
        if (result.ok) {
          restarted++;
          deps.log(`[detached-restart] ${rec.sessionId} on detached desktop ${desktopId} restarted by itself (${decision.why})`);
        } else {
          // Left as it is: the reattach shows its tombstone, with Restart.
          handled.delete(rec.sessionId);
          deps.log(`[detached-restart] ${rec.sessionId} not restarted by itself: ${result.message}`);
        }
      } catch (err) {
        handled.delete(rec.sessionId);
        deps.log(`[detached-restart] ${rec.sessionId} restart failed: ${err instanceof Error ? err.message : String(err)}`);
      }
    }
    return restarted;
  }

  /** The detached desktops the last layout named (what a host coming up is checked against). */
  let detached: readonly DetachedDesktopWire[] = [];

  /** The layout's detached desktops, replacing the previous set (a reattached desktop is no longer here). */
  function setDetached(desktops: readonly DetachedDesktopWire[]) {
    detached = desktops.filter((d) => !!d.detachedAt);
  }

  /**
   * A host's session came up for this page (a tab connected there), on daemon `daemonInstanceId`. Every detached
   * desktop's terminal on that host recorded under a DIFFERENT daemon is a casualty candidate, and is verified and
   * restarted by the ledger's rule. A record under this same daemon is alive or exited, never cut off, so a reload
   * with no restart connects nothing; a host no tab connects to is never woken by this. Resolves with how many
   * terminals it restarted.
   */
  async function hostUp(connectionKey: string, daemonInstanceId: string | undefined): Promise<number> {
    if (!daemonInstanceId) return 0;
    const work: Promise<number>[] = [];
    for (const d of detached) {
      for (const [ownerId, records] of detachedRecordsByOwner(d)) {
        const owner = d.processes?.find((p) => p.id === ownerId);
        if (!owner || deps.keyOf(owner) !== connectionKey) continue;
        const cut = records.filter((r) => r.daemonInstanceId && r.daemonInstanceId !== daemonInstanceId && !handled.has(r.sessionId));
        if (cut.length > 0) work.push(restartOwner(d.id, owner, cut));
      }
    }
    const counts = await Promise.all(work);
    return counts.reduce((a, b) => a + b, 0);
  }

  return { setDetached, hostUp };
}
