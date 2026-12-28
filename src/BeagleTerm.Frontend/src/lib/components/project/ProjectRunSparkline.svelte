<script lang="ts">
  /**
   * A word-sized strip of a project's last builds, tests and lint runs, oldest to newest: one bar per run,
   * coloured by its outcome (passed, failed, running, cancelled) and as tall as its duration against the
   * longest shown. Plain SVG like the fleet's sparkline. The daemon picked the runs; this draws them.
   */
  import { runBars } from '$lib/utils/project-summary';
  import type { ProjectCheckRun } from '$lib/types/project-summary';

  interface Props {
    runs: ProjectCheckRun[];
    width?: number;
    height?: number;
    max?: number;
  }

  let { runs, width = 44, height = 12, max = 10 }: Props = $props();

  const bars = $derived(runBars(runs, max));
  const step = $derived(bars.length > 0 ? width / Math.max(bars.length, max / 2) : width);
  const failed = $derived(bars.filter((b) => b.state === 'failed').length);
  const name = $derived(bars.length === 0
    ? 'No builds or tests yet'
    : `Last ${bars.length} run${bars.length === 1 ? '' : 's'}: ${bars.length - failed} not failed, ${failed} failed; newest ${bars[bars.length - 1].title}`);
</script>

<svg class="runs" {width} {height} viewBox="0 0 {width} {height}" role="img" aria-label={name} data-testid="project-run-sparkline">
  <title>{name}</title>
  {#if bars.length === 0}
    <line class="none" x1="0" x2={width} y1={height - 1} y2={height - 1} />
  {/if}
  {#each bars as b, i (i)}
    {@const h = Math.max(2, Math.round(b.height * (height - 1)))}
    <rect class="bar state-{b.state}" x={Math.round(i * step * 10) / 10} y={height - h} width={Math.max(1.5, step - 1)} height={h}
      data-state={b.state}><title>{b.title}</title></rect>
  {/each}
</svg>

<style>
  .runs {
    flex: none;
    display: block;
    overflow: visible;
  }

  .none {
    stroke: var(--border-strong);
    stroke-width: 1;
    stroke-dasharray: 2 2;
  }

  .bar.state-passed {
    fill: var(--accent-green);
  }

  .bar.state-failed {
    fill: var(--tx-error, var(--accent-red));
  }

  .bar.state-running {
    fill: var(--accent-blue);
  }

  .bar.state-cut-off,
  .bar.state-cancelled {
    fill: var(--text-subtle);
  }
</style>
