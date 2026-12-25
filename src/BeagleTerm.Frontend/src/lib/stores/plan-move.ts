/**
 * Moving an item in a host's line of work: looked at first, then done, then undone if the user wants that. Pure: `step` takes
 * what happened and gives the next state, with the one request to send for it. The store (project-plan.svelte.ts) sends it.
 *
 * Two rules (tests/Statewalk/models/checked/plan-move.kdl):
 * - a move goes out with the `order` its preview was made on, so the daemon refuses it once the line is another;
 * - what was read before a move was made never replaces what is shown after it (`isFromBefore`).
 */
import type { BacklogMove, BacklogPlan, BacklogUndo } from '$lib/types/project-plan';

/**
 * `asking`: the daemon is working out what the move does. `previewed`: that is on screen, and nothing has changed yet.
 * `settling`: the move is made; its preview stays until the line is read again, so the old one does not flash by.
 */
export type MovePhase = 'idle' | 'asking' | 'previewed' | 'applying' | 'settling' | 'undoing';

export interface PlanMove {
  readonly phase: MovePhase;
  readonly hostKey: string | null;
  readonly move: BacklogMove | null;
  /** The line to show for `hostKey` instead of its own. */
  readonly preview: BacklogPlan | null;
  readonly undo: { hostKey: string; title: string; undo: BacklogUndo } | null;
  /** Why the last act did not happen, for the user to read. */
  readonly told: string | null;
  /** The number of the last preview asked for: the answer to an earlier one is not looked at. */
  readonly asked: number;
  /** How many changes of a line this page has heard the outcome of. */
  readonly changes: number;
}

export type MoveEvent =
  | { is: 'want'; hostKey: string; move: BacklogMove }
  | { is: 'answered'; asked: number; plan: BacklogPlan }
  | { is: 'unanswered'; asked: number; text: string }
  /** A host's line was read again. Never sent for one that `isFromBefore`. */
  | { is: 'line'; hostKey: string; order: string }
  | { is: 'cancel' }
  | { is: 'apply' }
  | { is: 'applied'; undo: BacklogUndo | null }
  | { is: 'undo' }
  /**
   * `sure`: it was not done. Otherwise nobody knows whether it was. `again`: only because nobody could be asked, or it could not
   * be saved, so the same may be asked for once more.
   */
  | { is: 'refused'; text: string; sure: boolean; again?: boolean }
  | { is: 'forget' };

export type MoveRequest =
  | { do: 'preview'; asked: number; hostKey: string; move: BacklogMove }
  | { do: 'move'; hostKey: string; move: BacklogMove; order: string }
  | { do: 'undo'; hostKey: string; undo: BacklogUndo }
  | { do: 'read' };

export const NO_MOVE: PlanMove = { phase: 'idle', hostKey: null, move: null, preview: null, undo: null, told: null, asked: 0, changes: 0 };

const still = (s: PlanMove): { state: PlanMove; request: MoveRequest | null } => ({ state: s, request: null });
const rest = (s: PlanMove): PlanMove => ({ ...s, phase: 'idle', hostKey: null, move: null, preview: null });

function preview(s: PlanMove, hostKey: string, move: BacklogMove, shown: BacklogPlan | null) {
  const asked = s.asked + 1;
  return { state: { ...s, phase: 'asking' as const, hostKey, move, preview: shown, told: null, asked }, request: { do: 'preview' as const, asked, hostKey, move } };
}

/** The line as it is after a move, without what the move did to it. */
const settled = (p: BacklogPlan): BacklogPlan => ({ ...p, items: p.items.map((i) => ({ ...i, effect: null, was: null })) });

/** What is asked for while a change is on its way waits for nothing and is not done: the buttons are off meanwhile. */
export const isBusy = (s: PlanMove) => s.phase === 'applying' || s.phase === 'undoing';

/** Whether an answer that was asked for at `changes` may be from before a change this page has made since. */
export const isFromBefore = (s: PlanMove, changes: number) => s.changes !== changes;

export function step(s: PlanMove, e: MoveEvent): { state: PlanMove; request: MoveRequest | null } {
  switch (e.is) {
    case 'want': {
      if (isBusy(s)) return still(s);
      // The same item pressed on: what is on screen stays until the next preview is here.
      const goesOn = s.hostKey === e.hostKey && (s.phase === 'settling' || s.move?.id === e.move.id);
      return preview(s, e.hostKey, e.move, goesOn ? s.preview : null);
    }
    case 'answered':
      return s.phase === 'asking' && e.asked === s.asked ? still({ ...s, phase: 'previewed', preview: e.plan }) : still(s);
    case 'unanswered':
      return s.phase === 'asking' && e.asked === s.asked ? { state: { ...rest(s), told: e.text }, request: { do: 'read' } } : still(s);
    case 'line':
      if (e.hostKey !== s.hostKey) return still(s);
      if (s.phase === 'settling') return still(rest(s));
      // The line is another than the one the preview was made on: what it says no longer holds.
      return s.phase === 'previewed' && s.move && s.preview?.order !== e.order ? preview(s, e.hostKey, s.move, s.preview) : still(s);
    case 'cancel':
      return s.phase === 'asking' || s.phase === 'previewed' ? still(rest(s)) : still(s);
    case 'apply':
      if (s.phase !== 'previewed' || !s.hostKey || !s.move || !s.preview) return still(s);
      return { state: { ...s, phase: 'applying', told: null }, request: { do: 'move', hostKey: s.hostKey, move: s.move, order: s.preview.order } };
    case 'applied': {
      const changes = s.changes + 1;
      if (s.phase === 'undoing') return { state: { ...rest(s), undo: null, changes }, request: { do: 'read' } };
      if (s.phase !== 'applying' || !s.hostKey || !s.preview) return still(s);
      const title = s.preview.items.find((i) => i.id === s.move?.id)?.title ?? '';
      return {
        state: { ...s, phase: 'settling', preview: settled(s.preview), undo: e.undo && { hostKey: s.hostKey, title, undo: e.undo }, changes },
        request: { do: 'read' }
      };
    }
    case 'undo':
      if (!s.undo || isBusy(s)) return still(s);
      return { state: { ...rest(s), phase: 'undoing', told: null }, request: { do: 'undo', hostKey: s.undo.hostKey, undo: s.undo.undo } };
    case 'refused':
      if (!isBusy(s)) return still(s);
      return {
        // An undo that was refused stays refused. One that nobody answered, or that reached nobody, may be asked for again: the
        // daemon checks that the item is still where the move put it.
        state: { ...rest(s), told: e.text, undo: s.phase === 'undoing' && e.sure && !e.again ? null : s.undo, changes: s.changes + 1 },
        request: { do: 'read' }
      };
    case 'forget':
      return still(s.phase === 'undoing' ? s : { ...s, undo: null, told: null });
  }
}
