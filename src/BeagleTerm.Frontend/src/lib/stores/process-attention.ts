/**
 * Raises attention for terminals the way the agent chats raise it for themselves: an agent CLI
 * asking a question, an agent finishing its turn, a program's own notification.
 *
 * `/claude` and `/acp` escalate from their own chat shell, so `claude` typed at the command bar —
 * an ordinary terminal — never lit its tab. The daemon already classified it (`process:activity`);
 * only a docked card listened, so a terminal in a block or a tile on another desktop said nothing.
 * This is the one listener, keyed by daemon process id, wherever that process is on screen.
 *
 * The attention store owns WHEN to show (never for a desktop the user is looking at). This owns WHAT.
 */
import type { ProcessActivity, ProcessActivityListener, ProcessNotification } from './process-activity.svelte';
import type { AttentionOptions } from './attention.svelte';
import { outcomeKindOf, type TurnOutcome } from './turn-outcomes.svelte';
import { attentionReason } from '$lib/utils/attention-message';
import { titleWorthShowing } from '$lib/utils/terminal-context';
import { silenced } from '$lib/utils/ask-attention';

/** Where a daemon process is on screen. */
export interface DaemonProcessLocation {
  desktopId: string;
  desktopName?: string;
  /** What to call it: the tile's name, or the command a block runs. */
  label: string;
}

export interface ProcessAttentionDeps {
  locate(daemonProcessId: string): DaemonProcessLocation | undefined;
  request(desktopId: string, source: string, reason: string, opts: AttentionOptions): void;
  clear(desktopId: string, source: string): void;
  subscribe(listener: ProcessActivityListener): () => void;
  now?: () => number;
  /** The user ignores this terminal (its daemon's record): its own notifications raise nothing either. */
  ignored?(daemonProcessId: string): boolean;
  /** The Inbox's record of an ended turn (`turn-outcomes.svelte.ts`), which outlives the tab's light. */
  outcomes?: {
    has?(daemonProcessId: string, at: number): boolean;
    file(outcome: TurnOutcome): void;
    retract(daemonProcessId: string): void;
    settle?(daemonProcessId: string, outcome: TurnOutcome): void;
  };
}

/**
 * A turn shorter than this is not news. The classifier reports working on ANY output, including
 * the echo of the user's own typing; a few seconds of that ending is not "it finished".
 */
export const MIN_TURN_MS = 5_000;

export const waitingSource = (daemonProcessId: string) => `process:${daemonProcessId}`;

export function createProcessAttention(deps: ProcessAttentionDeps) {
  const now = deps.now ?? Date.now;
  /** Daemon id → the desktop whose tab holds its "waiting for you". Cleared from there, not re-located. */
  const raised = new Map<string, string>();
  const workingSince = new Map<string, number>();
  /** Daemon id → the desktop whose tab says "it finished, waiting for your next prompt". */
  const finished = new Map<string, string>();

  /**
   * The agent is no longer waiting for its next prompt: it started working again (the user sent one from ANY client —
   * this window, another, the phone — or it went on by itself), it asks something, or it is gone. The daemon's
   * activity state is the one fact every window hears, so every window puts its light down on it.
   */
  function settleFinished(id: string) {
    const desktopId = finished.get(id);
    if (!desktopId) return;
    finished.delete(id);
    deps.clear(desktopId, `process-done:${id}`);
  }
  /** Daemon id → its title, for a notification (which carries none of its own). */
  const titles = new Map<string, string>();

  /** What it is working on, when its title says more than its own name. */
  function about(id: string, label: string): string | null {
    return titleWorthShowing(titles.get(id), label);
  }

  function lower(id: string) {
    const desktopId = raised.get(id);
    if (!desktopId) return;
    raised.delete(id);
    deps.clear(desktopId, waitingSource(id));
  }

  function activity(id: string, next: ProcessActivity | undefined) {
    const state = next?.state;
    if (next?.title) titles.set(id, next.title);
    else if (!next) titles.delete(id);
    if (state !== 'needs-input') lower(id);
    if (state !== 'idle') settleFinished(id);

    // The daemon decides when a turn ended and keeps it until it is read (turn-outcomes.svelte.ts): here it
    // is only mirrored. Gone from the report means superseded (a new turn, a question) or the process is gone.
    const o = next?.outcome;
    if (!o) deps.outcomes?.retract(id);
    else if (!deps.outcomes?.has?.(id, o.at)) {
      const outcome: TurnOutcome = {
        daemonProcessId: id,
        ...(o.sessionManagerId ? { sessionManagerId: o.sessionManagerId } : {}),
        kind: o.kind ?? outcomeKindOf(o.said),
        said: o.said,
        at: o.at
      };
      // Whether the user read it by looking (it ended in front of them) is the daemon's call
      // (InboxRule): it settles it before reporting, or soon after, and the report then drops it.
      deps.outcomes?.file(outcome);
    }

    if (state === 'working') {
      if (!workingSince.has(id)) workingSince.set(id, now());
      return;
    }
    const began = workingSince.get(id);
    workingSince.delete(id);

    if (state === 'needs-input') {
      if (raised.has(id)) return;
      const where = deps.locate(id);
      if (!where) return;
      raised.set(id, where.desktopId);
      // Durable: a question stays asked until it is answered, however often the user glances.
      deps.request(where.desktopId, waitingSource(id),
        attentionReason('needs-input', where.label, next?.evidence, about(id, where.label)),
        { desktopName: where.desktopName, kind: 'needs-input', origin: { daemonProcessId: id } });
      return;
    }

    if (state === 'idle' && !silenced(next?.attention) && began !== undefined && now() - began >= MIN_TURN_MS) {
      const where = deps.locate(id);
      if (!where) return;
      // Non-durable: looking at it is the only acknowledgement "it finished" ever gets. The evidence
      // of an idle agent is the first line of its last reply — what it finished WITH.
      deps.request(where.desktopId, `process-done:${id}`,
        attentionReason('finished', where.label, next?.evidence, about(id, where.label)),
        { desktopName: where.desktopName, durable: false, kind: 'finished', origin: { daemonProcessId: id } });
      finished.set(id, where.desktopId);
    }
  }

  function notify(id: string, n: ProcessNotification) {
    if (deps.ignored?.(id)) return;
    const where = deps.locate(id);
    if (!where) return;
    const said = n.title && n.body ? `${n.title}: ${n.body}` : n.title || n.body;
    deps.request(where.desktopId, `process-notify:${id}`,
      attentionReason('notice', where.label, said, about(id, where.label)),
      { desktopName: where.desktopName, durable: false, kind: 'notice', origin: { daemonProcessId: id } });
  }

  let unsubscribe: (() => void) | null = null;
  return {
    start() {
      if (!unsubscribe) unsubscribe = deps.subscribe({ activity, notify });
    },
    stop() {
      unsubscribe?.();
      unsubscribe = null;
      for (const id of [...raised.keys()]) lower(id);
      for (const id of [...finished.keys()]) settleFinished(id);
      workingSince.clear();
      titles.clear();
    }
  };
}
