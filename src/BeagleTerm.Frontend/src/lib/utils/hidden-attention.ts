/**
 * Blocks a full-screen terminal hides that need the user.
 *
 * A terminal shown full screen — the user's Fullscreen, or a docked terminal brought to the front,
 * which fills by itself — covers every other block of its pane. A block under it that needs the
 * user (an interruption marker: unverified, lost, held elsewhere — or a tombstone) was then
 * reachable only by guessing to press Standard: a failed reattach sat hidden behind a docked
 * terminal until the user happened to. So the full-screen block's header says how many there
 * are, and pressing it leaves full screen.
 */
import type { Execution } from '$lib/types';

export interface RenderedBlock {
  execution: Execution;
  parked: boolean;
  processId: string;
}

/** The daemon process a terminal block is bound to: its live spawn, else the process it attaches. */
export function blockSessionId(execution: Execution, liveSessionOf: (executionId: string) => string | undefined): string | undefined {
  const live = liveSessionOf(execution.id);
  if (live) return live;
  for (const o of execution.outputs) if (o.type === 'pty' && o.attachSessionId) return o.attachSessionId;
  return undefined;
}

/** How many blocks of the full-screen block's pane, other than it, need the user. 0 when none is full screen. */
export function hiddenNeedingAttention(
  rendered: readonly RenderedBlock[],
  fullscreenExecutionId: string | null,
  needsUser: (sessionId: string) => boolean,
  liveSessionOf: (executionId: string) => string | undefined
): number {
  if (fullscreenExecutionId === null) return 0;
  const full = rendered.find((r) => r.execution.id === fullscreenExecutionId);
  if (!full) return 0;
  let n = 0;
  for (const r of rendered) {
    if (r.parked || r.processId !== full.processId || r.execution.id === fullscreenExecutionId) continue;
    const sid = r.execution.lostSessionId ?? blockSessionId(r.execution, liveSessionOf);
    if (sid && needsUser(sid)) n++;
  }
  return n;
}
