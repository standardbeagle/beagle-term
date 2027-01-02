<script lang="ts">
  /** What a project is doing now: what waits for the user, what an agent should pick up, what runs, comes next and ended today. An area with nothing in it is not there. */
  import type { Snippet } from 'svelte';
  import { count, clock } from '$lib/utils/formats.svelte';
  import { blockersOf, finishedToday, waitWords, type TaskNode, type TaskPicture } from '$lib/utils/task-graph';
  import { capitalized } from '$lib/utils/plan-words';
  import { planView } from '$lib/stores/plan-view.svelte';
  import TaskRow from '../graph/TaskRow.svelte';

  interface Props {
    /** The window's key of the project. */
    project: string;
    picture: TaskPicture;
    now: number;
    /** What waits, which is always there. */
    needs: Snippet;
    /** Its terminals, and what was merged: known without a backlog too. */
    terminals: Snippet;
    merged: Snippet;
    onTasks: () => void;
  }
  let { project, picture, now, needs, terminals, merged, onTasks }: Props = $props();

  const MOST = 3;
  const MOST_ENDED = 8;
  const own = $derived(picture.tasks.filter((t) => t.projectKey === project));
  const running = $derived(own.filter((t) => t.state === 'running'));
  const landing = $derived(own.filter((t) => t.state === 'landing'));
  const ended = $derived(finishedToday(own, now));
  const stateOf = $derived(new Map(picture.tasks.map((t) => [t.key, t.state])));
  /** Ready ones, then those that wait only for what runs, then the others. */
  const rank = (t: TaskNode) => (t.state === 'ready' ? 0 : blockersOf(t.key, picture.links).every((l) => stateOf.get(l.from) !== 'waits') ? 1 : 2);
  const next = $derived(own.filter((t) => t.state === 'ready' || t.state === 'waits').map((t, i) => ({ t, i, at: rank(t) })).sort((a, b) => a.at - b.at || b.t.holds - a.t.holds || a.i - b.i).map((x) => x.t));
  const lineOf = (t: TaskNode) => { const w = waitWords(t, picture); return w.length > 0 ? capitalized(w[0]) : undefined; };
  const pick = (t: TaskNode) => planView.pick(planView.pieceId === t.id ? null : t.id);
</script>

{#snippet area(id: string, title: string, list: TaskNode[], total: number, line?: (t: TaskNode) => string | undefined)}
  {#if list.length > 0}
    <section tabindex="-1" aria-labelledby={id} data-testid={id} data-plan-section={id}>
      <div class="plan-sec"><h3 {id}>{title}</h3><span>{count(total)}</span></div>
      {#each list as t (t.key)}<TaskRow task={t} {now} picked={planView.pieceId === t.id} onPick={pick} line={line?.(t)} />{/each}
      {#if total > list.length}<button type="button" class="plan-link all" onclick={onTasks}>All {count(total)} in Tasks</button>{/if}
    </section>
  {/if}
{/snippet}

<div class="columns">
  <div>{@render needs()}{@render area('project-landing', 'In line to merge', landing, landing.length)}</div>
  <div>
    {@render area('project-running', 'Running', running, running.length)}
    {@render area('project-up-next', 'Next', next.slice(0, MOST), next.length, lineOf)}
    {@render terminals()}
  </div>
  <div>
    {@render area('project-today', 'Finished today', ended.slice(0, MOST_ENDED), ended.length, (t) => (t.endedAt ? `${clock(t.endedAt, now)}${t.solved === false ? ', not solved' : ''}` : undefined))}
    {@render merged()}
  </div>
</div>

<style>
  .columns { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 18px 28px; align-items: start; }
  .columns > div { display: grid; gap: 18px; min-width: 0; }
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  section { min-width: 0; }
  .all { margin-top: 6px; font-size: 0.88em; }
  @container plan-page (max-width: 75em) { .columns { grid-template-columns: repeat(2, minmax(0, 1fr)); } }
  @container plan-page (max-width: 46em) { .columns { grid-template-columns: minmax(0, 1fr); } }
</style>
