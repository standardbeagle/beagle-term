/**
 * Pressing a terminal's status badge (activity-badges.ts): the window asks the daemon that holds the
 * terminal to tell its program (`process:press-badge` → `process.pressBadge` → a `process.badgeClicked`
 * event the program waits on). Kept apart from the badge rules so the activity store, which reads
 * badges, does not import the request layer.
 */
import { tryRequest } from './rpc';
import type { OwnedBadge } from '$lib/terminal/activity-badges';

export type { OwnedBadge };

/**
 * The user pressed a badge: ask the daemon to tell its program. Resolves to whether it was delivered;
 * a refusal (the process ended, the badge changed) is logged, never thrown — the badge simply goes on
 * the next activity push.
 */
export async function pressBadge(b: OwnedBadge): Promise<boolean> {
  if (!b.action) return false;
  const outcome = await tryRequest('process:press-badge', {
    processId: b.processId,
    key: b.key,
    ...(b.sessionManagerId ? { sessionManagerId: b.sessionManagerId } : {})
  });
  if (!outcome.ok) console.warn(`[badges] press ${b.key} on ${b.processId} not delivered:`, outcome.error);
  return outcome.ok;
}
