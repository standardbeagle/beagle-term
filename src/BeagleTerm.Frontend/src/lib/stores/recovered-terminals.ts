/**
 * A terminal this page reported as lost with its daemon, which the new daemon now holds (`process:recovered`).
 *
 * After a crash the new daemon serves before it has reconnected to every terminal, and one it could not vouch for yet may
 * have been drawn as lost: its block ended, its process marked exited, a marker offering Restart. It ran all the time. So
 * the marker goes, its record stays, and the dead block gives way to a live one that attaches; nobody presses anything.
 * One the user restarted or dismissed meanwhile has no marker any more, and is left as the user left it.
 */
import type { Execution } from '$lib/types';
import { interruptions } from './interruptions.svelte';

export interface RecoveredTerminalsDeps {
  /** Every desktop process's executions, keyed by the owning process id. */
  processStates(): Iterable<[string, { executions: Execution[] }]>;
  /** The daemon process a block's own spawn is bound to, if any. */
  liveSession(executionId: string): string | undefined | null;
  /** Takes a lost block off its owner, ending no process. */
  removeBlock(ownerProcessId: string, executionId: string): void;
  /** The process store counts it as running again. */
  revive(sessionId: string): void;
  /** A tile whose terminal this is: verified again on its host, which draws and attaches it. False: not a tile's. */
  verifyTile(ownerProcessId: string, sessionId: string): boolean;
  /** Draws a terminal under its owner that attaches to the running process. */
  attach(ownerProcessId: string, sessionId: string, lost: Execution): void;
}

export function createRecoveredTerminals(deps: RecoveredTerminalsDeps) {
  /** True when the terminal was shown as lost and is live again. */
  function recover(sessionId: string): boolean {
    if (interruptions.reasonFor(sessionId) !== 'daemon-restarted') return false;
    const shows = (e: Execution) => (!!e.endTime || !!e.lostSessionId) && (e.lostSessionId === sessionId
      || deps.liveSession(e.id) === sessionId
      || e.outputs.some((o) => o.type === 'pty' && o.attachSessionId === sessionId));
    for (const [ownerProcessId, state] of deps.processStates()) {
      const lost = state.executions.filter(shows);
      if (lost.length === 0) continue;
      interruptions.recovered(sessionId);
      // Before the live one is drawn: a block already bound to the process is kept instead of a new one.
      for (const e of lost) deps.removeBlock(ownerProcessId, e.id);
      deps.revive(sessionId);
      if (!deps.verifyTile(ownerProcessId, sessionId)) deps.attach(ownerProcessId, sessionId, lost[lost.length - 1]);
      return true;
    }
    return false;
  }

  return { recover };
}
