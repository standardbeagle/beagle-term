<script lang="ts">
  /**
   * "All projects" by goal: each open goal with its open pieces, by day; then what is under no goal, and the goals that are done.
   * Nothing is guessed: a piece is under the goal the user put it under.
   */
  import { count } from '$lib/utils/formats.svelte';
  import { morePieces, shownOf } from '$lib/utils/plan-overview';
  import { goalProgress, NEW_GOAL_PICK, type GoalGroup, type PieceOf } from '$lib/utils/plan-goals';
  import { notListed } from '$lib/utils/plan-words';
  import type { PlanAxis } from '$lib/utils/plan-time';
  import { MAY_NOT_GOALS, planAccess } from '$lib/stores/plan-access.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { projectGoalsStore } from '$lib/stores/project-goals.svelte';
  import { hostInText } from '$lib/utils/host-name';
  import GoalHead from './GoalHead.svelte';
  import PieceRow from './PieceRow.svelte';
  import TimeAxis from './TimeAxis.svelte';
  import TimeLegend from './TimeLegend.svelte';

  interface Props { axis: PlanAxis; now: number; manyHosts: boolean; pickOf: (p: PieceOf) => string }
  let { axis, now, manyHosts, pickOf }: Props = $props();

  const STAGES = 'task, branch, pull request, checks, merge';
  const groups = $derived(projectGoalsStore.groupsOf());
  const cut = $derived(projectGoalsStore.projects.filter((p) => p.piecesTotal > p.pieces.length));
  const any = $derived(groups.open.length + groups.done.length > 0);
  let allNone = $state(false);
  let showDone = $state(false);
  const none = $derived(shownOf(groups.none, allNone));
  const pick = (id: string) => planView.pick(planView.pieceId === id ? null : id);
</script>

{#snippet rows(list: PieceOf[])}
  {#each list as p (pickOf(p))}
    <PieceRow piece={p.piece} under={p.project.name} {axis} {now} {manyHosts} open={planView.pieceId === pickOf(p)} onOpen={() => pick(pickOf(p))} />
  {/each}
{/snippet}

{#snippet goal(g: GoalGroup)}
  <section class="cols group" aria-label={g.goal.goal.title} data-testid="goal-group">
    <GoalHead group={g} progress={goalProgress(g, projectGoalsStore.whole)} {now} when />
    <div class="pieces">{#if g.open.length > 0}{@render rows(g.open)}{:else}<p class="quiet">No open piece of work is under it.</p>{/if}</div>
  </section>
{/snippet}

{#each projectGoalsStore.unread as h (h.hostKey)}<p class="quiet" data-testid="goals-unread">The goals on {hostInText(h.hostLabel)} are not known. {h.text}</p>{/each}
{#if projectGoalsStore.error}<p class="quiet" role="status">Your goals could not be read{projectGoalsStore.loaded ? ' again' : ''}: {projectGoalsStore.error}</p>{/if}
{#if any}
  {#if !planAccess.mayManage}<p class="quiet">{MAY_NOT_GOALS}</p>{/if}
  <div class="legend"><TimeLegend /></div>
  <div class="cols heads" aria-hidden="true">
    <span>Goal</span>
    <div class="subcols"><span>Piece of work and project</span><span>Stage: {STAGES}</span><TimeAxis {axis} /><span>Done, and what that is based on</span></div>
  </div>
  <p class="squares-key">The five squares are the stages: {STAGES}.</p>
  {#each groups.open as g (g.goal.goal.id)}{@render goal(g)}{/each}
  {#if groups.none.length > 0}
    <section class="cols group" aria-label="No goal set" data-testid="goal-none">
      <div><h3>No goal set</h3><p class="quiet">{count(groups.none.length)} open.</p></div>
      <div class="pieces">
        {@render rows(none.shown)}
        {#if none.hidden.length > 0 || allNone}<button type="button" class="plan-link more" aria-expanded={allNone} onclick={() => { allNone = !allNone; }}>{allNone ? 'Show fewer' : `Show ${count(none.hidden.length)} more`}</button>{/if}
      </div>
    </section>
  {/if}
  {#each cut as p (p.key)}<p class="quiet">{p.name}: {notListed(p.piecesTotal - p.pieces.length, morePieces(p))}</p>{/each}
  {#if groups.done.length > 0}
    <button type="button" class="plan-link more" aria-expanded={showDone} data-testid="goals-done" onclick={() => { showDone = !showDone; }}>{showDone ? 'Hide the goals that are done' : `Done goals (${count(groups.done.length)})`}</button>
    {#if showDone}{#each groups.done as g (g.goal.goal.id)}{@render goal(g)}{/each}{/if}
  {/if}
{:else if projectGoalsStore.readable}
  <div class="empty" data-testid="goals-empty">
    <h3>No goals set yet</h3>
    <p>Name what you are working towards, for example a release or a deadline, and put pieces under it. This view then shows how far each goal is and when it is done. Nothing is guessed: a piece without a goal stays without one.</p>
    {#if planAccess.mayManage}<button type="button" class="plan-btn primary" data-testid="goals-set-first" onclick={() => planView.pick(NEW_GOAL_PICK)}>Set a goal</button>{:else}<p class="quiet">{MAY_NOT_GOALS}</p>{/if}
  </div>
{:else if !projectGoalsStore.loaded && !projectGoalsStore.error}
  <p class="quiet" role="status">Reading your goals</p>
{/if}

<style>
  h3 { margin: 0; font-size: 1em; font-weight: 700; }
  .quiet { margin: 3px 0 8px; font-size: 0.88em; color: var(--text-muted); overflow-wrap: anywhere; }
  .empty { max-width: 60ch; margin: 18px 0; line-height: 1.6; }
  .empty h3 { font-size: 1.1em; }
  .empty p { margin: 4px 0 12px; }

  /* The columns of All projects, with more room for the first. */
  .cols {
    --col-gap: 14px;
    --name-col: 14em;
    --piece-cols: minmax(11em, 1.2fr) 14.6em minmax(9em, 1fr) 13.4em;
    display: grid; grid-template-columns: var(--name-col) minmax(0, 1fr); gap: 0 var(--col-gap);
  }
  .heads {
    position: sticky; top: -14px; z-index: 3; padding: 6px 0 4px; border-bottom: 1px solid var(--border-strong); background: var(--surface-base);
    color: var(--text-muted); align-items: end;
  }
  .heads span { font-size: 0.82em; line-height: 1.25; }
  .subcols { display: grid; grid-template-columns: var(--piece-cols); gap: 0 var(--col-gap); align-items: end; }
  .group { padding: 5px 0; border-bottom: 1px solid var(--border); }
  .group > div { min-width: 0; }
  .more { font-size: 0.88em; padding: 3px 0; }
  .squares-key { display: none; margin: 0 0 6px; font-size: 0.82em; color: var(--text-muted); }

  @container plan-page (max-width: 88em) {
    .cols { --col-gap: 10px; --name-col: 11.4em; --piece-cols: minmax(9em, 1.4fr) 13.6em minmax(5em, 0.7fr) 11.4em; }
  }
  @container plan-page (max-width: 53em) {
    .cols { grid-template-columns: minmax(0, 1fr); }
    .heads, .legend { display: none; }
    .squares-key { display: block; }
    .group { padding: 10px 0 4px; }
  }
</style>
