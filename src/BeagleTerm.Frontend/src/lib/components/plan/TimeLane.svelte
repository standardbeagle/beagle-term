<script lang="ts">
  /** One row's strip of time on the page's axis: now at the left edge, its bars, and in words what no bar can show. */
  import { axisMarks, placeOf, placedBars, type Lane, type PlanAxis } from '$lib/utils/plan-time';
  import TimeBar from './TimeBar.svelte';

  interface Props { /** `pieceLane`, `plannedLane`, `accountLane` or `runLane`. */ lane: Lane; axis: PlanAxis }
  let { lane, axis }: Props = $props();

  const bars = $derived(placedBars(lane.bars, axis));
  const marks = $derived(axisMarks(axis));
  const noteAt = $derived(lane.note ? placeOf(lane.note.at, axis) : 0);
  const said = $derived([...new Set([...bars.map((b) => b.label), ...(lane.note ? [lane.note.text] : [])])].join(', '));
</script>

<div class="lane" role="img" aria-label={said || 'Nothing planned in this time'}>
  {#each marks as m (m.at)}<span class="tick" class:midnight={m.midnight} style:left={`${m.left}%`}></span>{/each}
  <span class="now"></span>
  {#each bars as b, i (i)}<TimeBar kind={b.kind} left={b.left} width={b.width} goesOn={b.goesOn} label={b.label} />{/each}
  {#if lane.note}
    <span class="note" style:left={noteAt > 62 ? undefined : `calc(${noteAt}% + 8px)`} style:right={noteAt > 62 ? `${100 - noteAt}%` : undefined}>{lane.note.text}</span>
  {/if}
</div>

<style>
  .lane { position: relative; height: 22px; min-width: 0; }
  .tick, .now { position: absolute; top: -4px; bottom: -4px; }
  .tick { width: 1px; background: var(--border); }
  .tick.midnight { background: var(--border-strong); }
  .now { left: 0; width: 2px; background: var(--accent); }
  .note { position: absolute; top: 2px; max-width: calc(100% - 8px); padding: 0 3px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: 0.82em; color: var(--text-muted); background: var(--lane-ground, var(--surface-base)); }
</style>
