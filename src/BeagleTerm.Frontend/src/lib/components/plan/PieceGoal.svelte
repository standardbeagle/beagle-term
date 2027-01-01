<script lang="ts">
  /**
   * The goal of a piece of work, in its detail: which one, another one, none, and what an agent suggests. A suggestion waits
   * here for as long as it likes; nothing counts it and nothing asks for it.
   */
  import { tick } from 'svelte';
  import { dayText, goalPick } from '$lib/utils/plan-goals';
  import { MAY_NOT_GOALS, planAccess } from '$lib/stores/plan-access.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { pieceKey, projectGoalsStore } from '$lib/stores/project-goals.svelte';
  import type { PlanPiece, PlanProject } from '$lib/utils/project-plan';
  import GoalChoice from './GoalChoice.svelte';

  /** `piece` with the goal it is under now (`projectGoalsStore.withGoal`). */
  interface Props { piece: PlanPiece; project: PlanProject; now: number }
  let { piece, project, now }: Props = $props();

  const at = $derived(pieceKey(project, piece));
  const goal = $derived(piece.goal);
  const why = $derived(projectGoalsStore.whyNot(piece.goalHost));
  const fault = $derived(projectGoalsStore.faultAt(at));
  const busy = $derived(projectGoalsStore.busy !== null);
  const says = $derived([dayText(goal?.dueOn, now), goal?.state === 'done' ? 'done' : null].filter(Boolean).join(', '));

  let choosing = $state(false);
  let root: HTMLElement;
  let first = $state<HTMLButtonElement>();

  /** What was pressed may be gone after it; the keyboard then stays with this row. */
  async function after(done: Promise<boolean>) {
    if (await done) choosing = false;
    await tick();
    if (root?.isConnected && document.activeElement === document.body) first?.focus();
  }
  async function putAway() {
    choosing = false;
    await tick();
    first?.focus();
  }
  const whoOf = (s: PlanPiece['suggestions'][number]) => [s.from.name, s.from.agent !== s.from.name ? s.from.agent : null].filter(Boolean).join(', ') || 'An agent';
</script>

<dt>Goal</dt>
<dd data-testid="piece-goal" bind:this={root}>
  {#if goal}<button type="button" class="plan-link" data-testid="piece-goal-name" onclick={() => planView.pick(goalPick(goal.id))}>{goal.title}</button>{says ? `, ${says}` : ''}
  {:else}No goal set{/if}
  {#if !planAccess.mayManage}<small>{MAY_NOT_GOALS}</small>
  {:else if why}<small data-testid="piece-goal-why">{why}</small>
  {:else}
    <div class="acts">
      <button type="button" class="plan-btn" aria-expanded={choosing} data-testid="piece-goal-change" bind:this={first} onclick={() => { choosing = !choosing; }}>{goal ? 'Change' : 'Choose a goal'}</button>
      {#if goal}<button type="button" class="plan-btn" aria-disabled={busy} data-testid="piece-goal-off" onclick={() => after(projectGoalsStore.takeOff(project, piece))}>Take off</button>{/if}
    </div>
    {#if choosing}
      <GoalChoice goals={projectGoalsStore.open} current={goal?.id ?? null} {busy} {now} onPut={(id) => after(projectGoalsStore.put(project, piece, id))}
        onNew={(title, dueOn) => after(projectGoalsStore.createFor(project, piece, title, dueOn))} onCancel={putAway} />
    {/if}
  {/if}
  {#if fault}<p class="fault" role="alert" data-testid="piece-goal-fault">{fault}</p>{/if}
  {#each piece.suggestions as s (`${s.hostKey} ${s.id}`)}
    <div class="idea" data-testid="goal-idea">
      <p>{whoOf(s)} suggests {s.goalId === null ? 'a new goal, ' : ''}“{s.title}”.</p>
      {#if planAccess.mayManage}
        <div class="acts">
          <button type="button" class="plan-btn" aria-disabled={busy} aria-label={`Put it there, under ${s.title}`} onclick={() => after(projectGoalsStore.take(project, piece, s))}>Put it there</button>
          <button type="button" class="plan-btn" aria-disabled={busy} aria-label={`No, not under ${s.title}`} onclick={() => after(projectGoalsStore.refuse(project, piece, s))}>No</button>
        </div>
      {/if}
    </div>
  {/each}
</dd>

<style>
  dt { color: var(--text-muted); }
  dd { margin: 0; min-width: 0; overflow-wrap: anywhere; }
  small { display: block; font-size: 0.86em; color: var(--text-muted); }
  p { margin: 0; }
  .acts { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 5px; }
  .fault { margin-top: 5px; color: var(--tx-trouble); }
  .idea { margin-top: 9px; padding-top: 7px; border-top: 1px solid var(--border); color: var(--text-muted); }
</style>
