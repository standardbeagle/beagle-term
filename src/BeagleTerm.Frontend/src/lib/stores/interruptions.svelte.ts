/**
 * Records the moments when live state died underneath the user, so nothing is lost silently.
 *
 * Everything the session daemon owns — PTYs, PowerShell runspaces, agent chats — is in-memory in
 * that process, and a restart takes all of it. What survives is the SQLite record of which
 * desktop held which session. Restore therefore reads records that no longer have anything behind
 * them, and it used to resolve that by DELETING them: the desktop's contents eroded to nothing
 * across restarts, and the user was told nothing at all.
 *
 * The records are kept now, and every casualty lands here. Two surfaces read it: a banner naming
 * how many sessions an interruption took, and an inline marker in each affected pane so the
 * specific ones are visible where the user is already looking.
 */

import { notificationStore } from '$lib/stores/notifications.svelte';

/** Why live state went away. Only one cause so far; the shape leaves room for the others. */
export type InterruptionReason = 'daemon-restarted';

export interface Interruption {
  /** Stable id so a banner can be dismissed and a pane marker can be matched to it. */
  id: string;
  sessionManagerId: string;
  sessionIds: string[];
  reason: InterruptionReason;
  at: Date;
}

const REASON_TEXT: Record<InterruptionReason, string> = {
  'daemon-restarted': 'the session daemon restarted'
};

/**
 * Human-readable summary for a banner. Counts sessions rather than listing ids, because ids are
 * meaningless to the reader — the pane markers say which ones.
 */
export function describeInterruption(i: Interruption): string {
  const n = i.sessionIds.length;
  return `${n} ${n === 1 ? 'session' : 'sessions'} could not be reattached because ${REASON_TEXT[i.reason]}.`;
}

/** The marker written into an affected pane. */
export function describeLostSession(reason: InterruptionReason): string {
  return `session lost: ${REASON_TEXT[reason]}`;
}

function createInterruptionStore() {
  let interruptions = $state<Interruption[]>([]);
  /** Session ids currently marked lost, so a pane can ask about itself in O(1). */
  let lostSessions = $state<Map<string, InterruptionReason>>(new Map());

  return {
    get interruptions() {
      return interruptions;
    },

    /** True when this specific session was a casualty, for the inline pane marker. */
    reasonFor(sessionId: string): InterruptionReason | undefined {
      return lostSessions.get(sessionId);
    },

    /**
     * Records an interruption. A report with no sessions is dropped: an interruption nobody
     * noticed is not worth a banner, and an empty one would still render "0 sessions".
     */
    report(input: { sessionManagerId: string; sessionIds: string[]; reason: InterruptionReason }) {
      if (input.sessionIds.length === 0) return;

      const entry: Interruption = {
        id: crypto.randomUUID(),
        sessionManagerId: input.sessionManagerId,
        sessionIds: [...input.sessionIds],
        reason: input.reason,
        at: new Date()
      };

      const nextLost = new Map(lostSessions);
      for (const id of entry.sessionIds) nextLost.set(id, entry.reason);

      interruptions = [...interruptions, entry];
      lostSessions = nextLost;

      // The banner rides the app's existing notification surface rather than a parallel one, so
      // it lands where the user already looks for things that went wrong. `warning`, not `error`:
      // nothing failed, state was interrupted, and the scrollback is still there.
      notificationStore.showToast(
        'Sessions interrupted',
        describeInterruption(entry),
        'warning',
        // Decide: the panes are dead and only the user can say whether that work should be
        // restarted. A five-second toast for it was how an interruption went unnoticed until
        // someone typed into a terminal that no longer existed.
        { demand: 'Decide', groupKey: 'sessions:interrupted' }
      );
    },

    /** Dismisses one banner. The pane markers stay: the panes are still dead. */
    dismiss(id: string) {
      interruptions = interruptions.filter((i) => i.id !== id);
    },

    /**
     * Clears a session's lost mark, for when it is genuinely revived (relaunched or replaced).
     * Not called on dismissal — hiding the banner does not bring the session back.
     */
    clearSession(sessionId: string) {
      if (!lostSessions.has(sessionId)) return;
      const next = new Map(lostSessions);
      next.delete(sessionId);
      lostSessions = next;
    },

    /** Test seam. */
    reset() {
      interruptions = [];
      lostSessions = new Map();
    }
  };
}

export const interruptions = createInterruptionStore();
