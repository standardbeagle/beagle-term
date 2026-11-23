/**
 * What a desktop as a whole is doing: the one place its tile's signals are decided.
 *
 * A desktop is an aggregate of everything on it, so its state is not any one surface's. These
 * used to be computed inline — the ring in `DesktopCard.svelte`, the connection indicator in
 * `DesktopSidebar.svelte`'s `{#each}` — which is how two places come to answer one question two
 * ways. Pure, so the ranking is tested without mounting a card.
 *
 * Today's ranking only. The rail's parent aggregate (spec §2.4: needs-you > failed/lost >
 * disconnected > unseen return > working > none) extends THIS function when those facts exist;
 * it is not a second definition beside it.
 */
import type { ActivityState } from '$lib/utils/activity-state';
import type { SessionManagerState } from '$lib/types/session-models';

export interface DesktopAggregateFacts {
  /** Something on the desktop is blocked waiting on the user (`attentionStore.urgencyFor`). */
  needsInput: boolean;
  /** The desktop's connection indicator (`desktopConnectionIndicator`); undefined for local. */
  connection?: SessionManagerState;
  /** `desktopStore.isDesktopExecuting` — permanently the definition of a desktop executing. */
  executing: boolean;
}

/**
 * The ring a desktop wears. It differs from a single surface's order (`resolveActivityState`) on
 * one point: a question anywhere on the desktop outranks a dropped connection, because answering
 * it is the user's next act and the tab is how they get there.
 */
export function desktopActivityState(f: DesktopAggregateFacts): ActivityState {
  if (f.needsInput) return 'needs-input';
  if (f.connection === 'disconnected' || f.connection === 'failed') return 'disconnected';
  if (f.executing) return 'working';
  return 'ready';
}

/**
 * The connection state a desktop shows: none for a desktop with no remote process, otherwise the
 * worst state across its session managers, and `connected` when none of them is known yet.
 */
export function desktopConnectionIndicator(
  hasRemote: boolean,
  worstState: SessionManagerState | undefined
): SessionManagerState | undefined {
  return hasRemote ? (worstState ?? 'connected') : undefined;
}

/**
 * The `.state-indicator` dot's classes. Not mutually exclusive, exactly as the card has always
 * set them: an executing desktop with no processes listed is both `executing` and `none`.
 */
export interface DesktopStateIndicator {
  idle: boolean;
  executing: boolean;
  error: boolean;
  none: boolean;
}

export function desktopStateIndicator(processCount: number, executing: boolean, hasError: boolean): DesktopStateIndicator {
  return {
    idle: processCount > 0 && !executing && !hasError,
    executing,
    error: hasError && !executing,
    none: processCount === 0
  };
}
