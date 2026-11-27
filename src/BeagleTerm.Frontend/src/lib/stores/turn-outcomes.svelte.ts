/**
 * Ended turns waiting to be read: the Inbox's "To review" rows for an agent that finished, or
 * finished on a question.
 *
 * The attention store already hears a turn end (`process-attention.ts`), but it only lights the
 * desktop's tab, and a non-durable light is gone the moment the user looks at that desktop. So an
 * agent that finished while the user was elsewhere left nothing behind to come back to, and the
 * Inbox's To review held only errors. This keeps the outcome until the user opens it from the
 * Inbox, or the agent starts working again (its newer turn supersedes it).
 *
 * Keyed by the daemon process id, so each terminal keeps one row: a second finished turn replaces
 * the first. Pure state, no wiring: `process-attention.ts` files and retracts.
 */
import { SvelteMap } from 'svelte/reactivity';

export type TurnOutcomeKind = 'finished' | 'asked';

export interface TurnOutcome {
  /** The daemon process id whose turn ended. */
  daemonProcessId: string;
  desktopId: string;
  kind: TurnOutcomeKind;
  /** What it is called: the tile's name, or the command a block runs. */
  label: string;
  /** What it is about (Claude Code's window title), when that says more than its name. */
  about: string | null;
  /** The first line of its last reply, or the question it ended on. */
  said: string | null;
  at: number;
}

/**
 * A reply that ends on a question is the agent asking the user something, even though its prompt
 * is idle: "Want me to commit it?" is not "finished".
 */
export function outcomeKindOf(said: string | null | undefined): TurnOutcomeKind {
  return said?.trim().endsWith('?') ? 'asked' : 'finished';
}

const outcomes = new SvelteMap<string, TurnOutcome>();

export const turnOutcomes = {
  get all(): TurnOutcome[] {
    return [...outcomes.values()];
  },
  file(outcome: TurnOutcome): void {
    outcomes.set(outcome.daemonProcessId, outcome);
  },
  /** Its process started another turn, or went away. */
  retract(daemonProcessId: string): void {
    outcomes.delete(daemonProcessId);
  },
  /** The user opened it. */
  settle(daemonProcessId: string): void {
    outcomes.delete(daemonProcessId);
  },
  /** Test seam. */
  reset(): void {
    outcomes.clear();
  }
};
