<script lang="ts">
  /** A goal over its pieces of work: its name, which opens it, its day, how far it is, and when the last of it is expected. */
  import { dayText, goalPick, goalRisk, goalWhen, progressWords, type GoalGroup, type GoalProgress } from '$lib/utils/plan-goals';
  import { uncapitalized } from '$lib/utils/plan-words';
  import { planView } from '$lib/stores/plan-view.svelte';
  import WhenDone from './WhenDone.svelte';

  interface Props {
    group: GoalGroup;
    progress: GoalProgress;
    now: number;
    /** Also when it is all done; not where only a part of its pieces is listed. */
    when?: boolean;
  }
  let { group, progress, now, when = false }: Props = $props();

  const id = $derived(goalPick(group.goal.goal.id));
  const day = $derived(dayText(group.goal.goal.dueOn, now));
  const risk = $derived(goalRisk(group, now));
</script>

<div class="goal" data-testid="goal-head" data-goal={group.goal.goal.id}>
  <h3><button type="button" class="plan-row" aria-pressed={planView.pieceId === id} title={group.goal.goal.title} onclick={() => planView.pick(planView.pieceId === id ? null : id)}>{group.goal.goal.title}</button></h3>
  <p>{day ?? 'No day set'}, {uncapitalized(progressWords(progress))}{#if risk},{' '}<b data-tone="trouble">{uncapitalized(risk)}</b>{/if}</p>
  {#if when && group.open.length > 0}<WhenDone words={goalWhen(group, progress, now)} keepBasis />{/if}
</div>

<style>
  .goal { min-width: 0; align-self: start; }
  h3 { margin: 0; font-size: 1em; font-weight: 700; }
  h3 button { font-weight: inherit; line-height: 1.25; overflow-wrap: anywhere; }
  p { margin: 0 0 3px; font-size: 0.86em; line-height: 1.35; color: var(--text-muted); overflow-wrap: anywhere; }
</style>
