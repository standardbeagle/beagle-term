<script lang="ts">
  /**
   * A word-sized line of one resource's recent use (percent of capacity, one point per minute), for
   * the dock's fleet lines. Plain SVG, no chart library. The line is the de-emphasis ink and the newest
   * point the accent, so the eye lands on "now"; a minute no poll answered breaks the line rather than
   * bridging it. Over capacity, a dashed line marks 100% and the scale widens to fit.
   */
  import { drawnUse, sparklineGeometry, useWords } from '$lib/utils/fleet-dock-lines';

  interface Props {
    values: ReadonlyArray<number | null>;
    /** "CPU", "Memory": the accessible name's first word. */
    label: string;
    now?: number | null;
    /** Over how long `values` run, in words ("30 min"). */
    span?: string;
    /** The figure is bookings alone somewhere on the host: drawn dashed, and said. */
    partial?: boolean;
    /** The figure is this machine's bookings, not its use: an empty one is said to be unmeasured, not 0%. */
    bookedOnly?: boolean;
    width?: number;
    height?: number;
  }

  let { values, label, now = null, span = '30 min', partial = false, bookedOnly = false, width = 36, height = 12 }: Props = $props();

  const g = $derived(sparklineGeometry(drawnUse(values, bookedOnly), width, height));
  const over = $derived(g.max > 100);
  const hundredY = $derived(Math.round((height - 1.5 - (100 / g.max) * (height - 3)) * 10) / 10);
  const name = $derived(`${useWords(label, now, bookedOnly)} now${over ? ', over capacity' : ''}${partial ? ', unbooked load not all counted' : ''}; last ${span}`);
</script>

<svg class="spark" {width} {height} viewBox="0 0 {width} {height}" role="img" aria-label={name} data-testid="fleet-sparkline">
  <title>{name}</title>
  {#if over}<line class="cap" x1="0" x2={width} y1={hundredY} y2={hundredY} />{/if}
  {#if g.path}<path class="line" class:partial d={g.path} />{/if}
  {#each g.dots as [x, y], i (i)}<circle class="lone" cx={x} cy={y} r="1" />{/each}
  {#if g.last}<circle class="end" cx={g.last[0]} cy={g.last[1]} r="1.6" />{/if}
</svg>

<style>
  .spark {
    flex: none;
    overflow: visible;
    display: block;
  }

  .line {
    fill: none;
    stroke: var(--fg-muted);
    stroke-width: 1.25;
    stroke-linejoin: round;
    stroke-linecap: round;
  }

  .line.partial {
    stroke-dasharray: 2.5 1.5;
  }

  .lone {
    fill: var(--fg-muted);
  }

  .end {
    fill: var(--accent);
  }

  .cap {
    stroke: var(--tx-warn);
    stroke-width: 1;
    stroke-dasharray: 2 2;
  }

  @media (forced-colors: active) {
    .line { stroke: CanvasText; }
    .lone, .end { fill: CanvasText; }
    .cap { stroke: CanvasText; }
  }
</style>
