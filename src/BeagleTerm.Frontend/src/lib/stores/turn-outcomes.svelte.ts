/**
 * Ended turns waiting to be read: the Inbox's "To review" rows for an agent that finished, or
 * finished on a question.
 *
 * The DAEMON keeps them (`ActivityPublisher.TurnOutcome`), and reports each with the process's activity
 * (`process:activity {outcome}`). They used to live only here, so a reload — and every app update, which
 * restarts the window — came back to an empty Inbox while the agents it was waiting on had finished on
 * their hosts. Now a reconnecting window hears them again with the replayed activity, and this is the
 * page's copy of them. Reading one settles it on the daemon too (`process:settle-outcome`), so it does not
 * come back after the next reload either.
 *
 * Keyed by the daemon process id, so each terminal keeps one row: a second finished turn replaces the
 * first. Where it is on screen (its desktop, its name) is looked up when the Inbox is built, not stored:
 * after a reload the outcome can arrive before the desktop that holds its terminal is restored.
 */
import { SvelteMap } from 'svelte/reactivity';

export type TurnOutcomeKind = 'finished' | 'asked';

export interface TurnOutcome {
  /** The daemon process id whose turn ended. */
  daemonProcessId: string;
  /** The session manager its daemon serves: where the settle is sent. */
  sessionManagerId?: string;
  kind: TurnOutcomeKind;
  /** The first line of its last reply, or the question it ended on. */
  said: string | null;
  /** When the turn ended, by the daemon's clock (epoch ms). */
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
/** Tells the daemon an outcome was read. Wired by the app; absent in tests. */
let settler: ((outcome: TurnOutcome) => void) | null = null;

export const turnOutcomes = {
  get all(): TurnOutcome[] {
    return [...outcomes.values()];
  },
  /** This exact outcome is already here (the daemon re-reports an unread one on every change of the process). */
  has(daemonProcessId: string, at: number): boolean {
    return outcomes.get(daemonProcessId)?.at === at;
  },
  file(outcome: TurnOutcome): void {
    outcomes.set(outcome.daemonProcessId, outcome);
  },
  /** Its process started another turn, asked a question, or went away: the daemon dropped it too. */
  retract(daemonProcessId: string): void {
    outcomes.delete(daemonProcessId);
  },
  /** The user read it: opened it from the Inbox, or watched it end. */
  settle(daemonProcessId: string, outcome: TurnOutcome | undefined = outcomes.get(daemonProcessId)): void {
    outcomes.delete(daemonProcessId);
    if (outcome) settler?.(outcome);
  },
  setSettler(fn: ((outcome: TurnOutcome) => void) | null): void {
    settler = fn;
  },
  /** Test seam. */
  reset(): void {
    outcomes.clear();
    settler = null;
  }
};
