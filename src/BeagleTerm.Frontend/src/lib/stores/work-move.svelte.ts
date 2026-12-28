/**
 * Moving an item of the backlog from a planning page, in two steps: the daemon says what the move does, on screen and with
 * nothing changed, and then the user uses that order. The undo stays until it is used or put away. Made once by the page
 * (its effects belong to that component); the store keeps the move itself.
 */
import { untrack } from 'svelte';
import { moveEffect, type MoveEffect } from '$lib/utils/plan-days';
import { planAccess } from './plan-access.svelte';
import { projectPlanStore } from './project-plan.svelte';
import { projectGoalsStore } from './project-goals.svelte';
import { goalProgress, goalsOfMove, type GoalMoveLine } from '$lib/utils/plan-goals';
import type { BacklogMove } from '$lib/types/project-plan';

export type WorkMove = ReturnType<typeof createWorkMove>;

export function createWorkMove(now: () => number) {
  const move = $derived(projectPlanStore.move);
  const realOf = (hostKey: string | null) => projectPlanStore.hosts.backlog.find((h) => h.hostKey === hostKey)?.result ?? null;
  const looking = $derived(move.phase === 'asking' || move.phase === 'previewed' || move.phase === 'applying');
  const shown = $derived(looking && move.move && move.preview ? moveEffect(move.preview, realOf(move.hostKey), move.move.id, now()) : null);
  const title = $derived(shown?.title ?? realOf(move.hostKey)?.items.find((i) => i.id === move.move?.id)?.title ?? '');

  /** What it does to the days of the goals. Both answers are the daemons'; the other hosts' backlogs stay as they are. */
  const goals = $derived.by((): GoalMoveLine[] => {
    if (!looking || !move.preview) return [];
    const real = projectPlanStore.hosts.backlog.flatMap((h) => (h.result ? [h] : []));
    return goalsOfMove(projectGoalsStore.groupsOf().open, real.map((h) => h.result!), real.map((h) => (h.hostKey === move.hostKey ? move.preview! : h.result!)), now(),
      (g) => goalProgress(g, projectGoalsStore.whole).unsure === 0);
  });

  /** What the move that can be undone did, as it was shown; the store keeps only how to undo it. */
  let made = $state.raw<{ undo: unknown; effect: MoveEffect } | null>(null);
  let used: MoveEffect | null = null;
  $effect(() => {
    const { undo } = move;
    untrack(() => { if (undo && used && made?.undo !== undo) { made = { undo, effect: used }; used = null; } });
  });

  let said = $state('');
  let last = 'idle';
  $effect(() => {
    if (last === 'undoing' && move.phase === 'idle') said = move.told ? '' : 'The move was undone.';
    else if (move.phase !== 'idle') said = '';
    last = move.phase;
  });

  const keyOf = (hostKey: string, id: string) => `${hostKey} ${id}`;
  /** The item whose title gets the keyboard back when what had it is gone: its row went elsewhere, or a button did. */
  let keep: string | null = null;
  $effect(() => {
    void [move, projectPlanStore.lines];
    const at = document.activeElement;
    if (!keep || (at && at !== document.body)) return;
    const row = [...document.querySelectorAll<HTMLElement>('[data-work-key]')].find((b) => b.dataset.workKey === keep);
    if (!row) return;
    keep = null;
    row.focus({ preventScroll: true });
  });

  return {
    get looking() { return looking; },
    get phase() { return move.phase; },
    get effect() { return shown; },
    get goals() { return goals; },
    get title() { return title; },
    get said() { return said; },
    get told() { return move.told; },
    get undoable() { return move.undo; },
    /** Of the move that can be undone; null when it was made before this page was opened. */
    get made() { return move.undo && made?.undo === move.undo ? made.effect : null; },
    isMoving: (key: string) => looking && move.hostKey !== null && move.move !== null && keyOf(move.hostKey, move.move.id) === key,
    look(hostKey: string, to: BacklogMove) {
      if (projectPlanStore.moveBusy) return;
      keep = keyOf(hostKey, to.id);
      projectPlanStore.previewMove(hostKey, to);
    },
    use() {
      if (move.phase !== 'previewed' || !planAccess.mayMove) return;
      if (move.hostKey && move.move) keep = keyOf(move.hostKey, move.move.id);
      used = shown;
      projectPlanStore.applyMove();
    },
    letGo() {
      if (move.hostKey && move.move) keep = keyOf(move.hostKey, move.move.id);
      projectPlanStore.cancelMove();
    },
    undo() {
      if (!planAccess.mayMove) return;
      if (move.undo) keep = keyOf(move.undo.hostKey, move.undo.undo.id);
      projectPlanStore.undoMove();
    },
    forget: () => projectPlanStore.forgetMove()
  };
}
