<script lang="ts">
  /** The labels over the lanes of a page: now, and round hours, as many as there is room for. */
  import { time } from '$lib/utils/formats.svelte';
  import { axisMarks, labelledMarks, type PlanAxis } from '$lib/utils/plan-time';

  interface Props { axis: PlanAxis }
  let { axis }: Props = $props();

  const GAP = 8;
  let width = $state(0);
  let nowWidth = $state(0);
  let labelWidth = $state(0);
  const marks = $derived(axisMarks(axis));
  const shown = $derived(width > 0 ? labelledMarks(marks, ((nowWidth + GAP) / width) * 100, ((labelWidth + GAP) / width) * 100) : marks);
  const longest = $derived(marks.reduce((l, m) => (m.label.length > l.length ? m.label : l), ''));
</script>

<div class="axis" bind:clientWidth={width}>
  <span class="at-now" bind:clientWidth={nowWidth}>Now {time(axis.now)}</span>
  {#each shown as m (m.at)}<span class="mark" class:midnight={m.midnight} style:left={`${m.left}%`}>{m.label}</span>{/each}
  <span class="mark midnight sample" aria-hidden="true" bind:clientWidth={labelWidth}>{longest}</span>
</div>

<style>
  .axis { position: relative; height: calc(18 * var(--px)); min-width: 0; font-size: 0.82em; color: var(--text-muted); }
  span { position: absolute; top: 0; white-space: nowrap; }
  .at-now { left: 0; color: var(--text-primary); font-weight: 600; }
  .mark { transform: translateX(-50%); }
  .midnight { font-weight: 600; }
  .sample { visibility: hidden; }
</style>
