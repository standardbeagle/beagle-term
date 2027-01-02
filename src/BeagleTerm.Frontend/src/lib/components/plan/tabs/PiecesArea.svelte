<script lang="ts">
  /** A project's pieces of work with their stage and time, under their goals where it has any. */
  import { count } from '$lib/utils/formats.svelte';
  import { goalProgress, type GoalGroup } from '$lib/utils/plan-goals';
  import { morePieces, shownOf } from '$lib/utils/plan-overview';
  import type { ProjectWork } from '$lib/utils/plan-project';
  import type { PlanAxis } from '$lib/utils/plan-time';
  import { notListed } from '$lib/utils/plan-words';
  import type { PlanPiece, PlanProject } from '$lib/utils/project-plan';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { projectGoalsStore } from '$lib/stores/project-goals.svelte';
  import GoalHead from '../GoalHead.svelte';
  import PieceRow from '../PieceRow.svelte';
  import TimeAxis from '../TimeAxis.svelte';
  import TimeLegend from '../TimeLegend.svelte';

  interface Props {
    project: PlanProject;
    work: ProjectWork | null;
    pieces: PlanPiece[];
    total: number;
    /** Those with a piece here. Without one it is one list, as it is without goals at all. */
    goals: GoalGroup[];
    /** A detail is open beside the page. */
    beside: boolean;
    now: number;
    manyHosts: boolean;
  }
  let { project, work, pieces, total, goals, beside, now, manyHosts }: Props = $props();

  const STAGES = 'task, branch, pull request, checks, merge';
  const MOST = 12;
  const axis = $derived<PlanAxis>({ now, spanMs: 12 * 3_600_000 });
  const anyGoal = $derived(goals.length > 0);
  let all = $state(false);
  const inOrder = $derived(anyGoal ? [...goals.flatMap((g) => g.open.map((x) => x.piece)), ...pieces.filter((x) => !x.goal)] : pieces);
  const list = $derived(shownOf(inOrder, all, MOST));
  const underOf = (id: string | null) => list.shown.filter((x) => (x.goal?.id ?? null) === id);
</script>

{#snippet rowsOf(shown: PlanPiece[])}
  {#each shown as x (x.id)}
    <PieceRow piece={x} {axis} {now} {manyHosts} open={planView.pieceId === x.id} onOpen={() => planView.pick(planView.pieceId === x.id ? null : x.id)} />
  {/each}
{/snippet}

<section class="work" class:beside tabindex="-1" aria-label="Pieces of work" data-plan-section="project-work">
  {#if pieces.length > 0}
    <div class="legend"><TimeLegend /></div>
    <div class="heads" aria-hidden="true"><span>Piece of work</span><span class="stage-head">Stage: {STAGES}</span><TimeAxis {axis} /><span>Done by</span></div>
    <h3 class="narrow">Pieces of work</h3>
    <p class="squares-key">The five squares are the stages: {STAGES}.</p>
    {#if anyGoal}
      {#each goals as g (g.goal.goal.id)}
        {@const shown = underOf(g.goal.goal.id)}
        {#if shown.length > 0}<div class="group" data-testid="goal-group"><GoalHead group={g} progress={goalProgress(g, projectGoalsStore.whole)} {now} />{@render rowsOf(shown)}</div>{/if}
      {/each}
      {@const none = underOf(null)}
      {#if none.length > 0}<div class="group" data-testid="goal-none"><h3>No goal set</h3>{@render rowsOf(none)}</div>{/if}
    {:else}{@render rowsOf(list.shown)}{/if}
    {#if list.hidden.length > 0 || all}
      <button type="button" class="plan-link" aria-expanded={all} onclick={() => { all = !all; }}>{all ? 'Show fewer' : `Show ${count(list.hidden.length)} more`}</button>
    {/if}
    {#if total > pieces.length && list.hidden.length === 0}<p class="plan-caution cut">{notListed(total - pieces.length, (work?.piecesLeast ?? false) || morePieces(project))}</p>{/if}
  {:else}
    <h3>Pieces of work</h3>
    <p class="plan-caution cut">{total > 0 ? 'Its pieces of work are not read yet.' : 'Nothing is open in this project.'}</p>
  {/if}
</section>

<style>
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  /* By its tag too, to come before the shared rule. */
  p.plan-caution.cut { margin-top: 5px; }

  /* The page's columns, as on All projects, without the project's own. */
  .work { --col-gap: 14px; --piece-cols: minmax(13em, 1.5fr) 14.6em minmax(11em, 1.3fr) 13.4em; }
  .heads {
    position: sticky; top: -14px; z-index: 3; display: grid; grid-template-columns: var(--piece-cols); gap: 0 var(--col-gap); align-items: end;
    padding: 6px 0 4px; border-bottom: 1px solid var(--border-strong); background: var(--surface-base); color: var(--text-muted);
  }
  .heads span { font-size: 0.82em; line-height: 1.25; }
  .group { padding: 7px 0 5px; border-bottom: 1px solid var(--border); }
  .squares-key, .narrow { display: none; }
  .squares-key { margin: 0 0 6px; font-size: 0.82em; color: var(--text-muted); }

  @container plan-page (max-width: 88em) {
    .work { --col-gap: 10px; --piece-cols: minmax(9em, 1.4fr) 13.6em minmax(7em, 1fr) 11.4em; }
  }
  /* A detail is open: it says the stage, and the times keep their room beside it. */
  @container plan-page (min-width: 53.01em) and (max-width: 88em) {
    .beside { --piece-cols: minmax(9em, 1.4fr) minmax(9em, 1.3fr) 11.4em; }
    .beside .stage-head, .beside :global(.piece > .stage) { display: none; }
  }
  @container plan-page (max-width: 53em) {
    .heads, .legend { display: none; }
    .squares-key, .narrow { display: block; }
    .narrow { margin-bottom: 4px; }
  }
</style>
