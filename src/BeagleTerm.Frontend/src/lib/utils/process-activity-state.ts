/**
 * A desktop process's state in the shared vocabulary (activity-state.ts), from the facts the stores
 * hold about it. One rule for every place that shows a process — its dock card and its pane — so a
 * pane and the card of the same process never disagree.
 *
 * Pure: callers read the stores (interruptions, process activity, suspension, chats) and pass facts.
 */
import { resolveActivityState, type ActivityState } from './activity-state';
import { isBlockedBy } from './rail-nodes';
import type { DaemonActivity } from '$lib/stores/process-activity.svelte';
import type { InterruptionReason } from '$lib/stores/interruptions.svelte';

export interface ProcessStateFacts {
  /** An agent process: its state is its chat's (`chat`), or disconnected when no chat is attached. */
  isAgent: boolean;
  /** The attached chat's own state (chatActivityState), when it is an agent process. */
  chat?: ActivityState | null;
  exited: boolean;
  /** interruptions.forOwner(process id). */
  interruption?: InterruptionReason | null;
  /** The daemon's classification of the terminal (process:activity). */
  daemon?: DaemonActivity;
  /** Ctrl+Z stopped it. */
  suspended: boolean;
  /** A command is in flight on it. */
  executing: boolean;
}

/**
 * Never `stalled`: a process carries no per-output timestamp here, and reporting a stall that is not
 * measured would be worse than not reporting one.
 */
export function processActivityState(f: ProcessStateFacts): ActivityState {
  if (f.isAgent) return f.chat ?? 'disconnected';
  // The pane's session is gone; the only act is to dismiss it.
  if (f.interruption === 'daemon-restarted') return 'disconnected';
  const now = Date.now();
  return resolveActivityState({
    connected: !f.exited,
    busy: !f.suspended && f.interruption !== 'unverified' && (f.executing || f.daemon === 'working'),
    blockedOnUser: isBlockedBy({ activity: f.daemon, interruption: f.interruption ?? undefined }),
    lastActivityAt: now,
    now
  });
}
