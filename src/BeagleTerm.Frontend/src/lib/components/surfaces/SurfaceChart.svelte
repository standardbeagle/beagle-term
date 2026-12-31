<script lang="ts">
  /** A `chart` surface, drawn as SVG from utils/surface-chart.ts. No chart library, no script. */
  import { parseChart, layoutChart, layoutPie } from '$lib/utils/surface-chart';

  interface Props {
    data: Record<string, unknown>;
  }

  let { data }: Props = $props();

  const input = $derived(parseChart(data));
  const layout = $derived(input && input.type !== 'pie' ? layoutChart(input) : null);
  const pie = $derived(input && input.type === 'pie' ? layoutPie(input) : null);
  // The accent is green in the default themes and blue in Classic: what looks like it (green, cyan) comes last.
  const palette = ['var(--accent)', 'var(--accent-yellow, #cc6)', 'var(--accent-purple, #a7d)', 'var(--accent-red, #d66)',
    'var(--accent-cyan, #6cc)', 'var(--accent-green, #6c6)'];
  const color = (i: number) => palette[i % palette.length];
</script>

{#if input && pie}
  <figure class="chart">
    <svg viewBox="0 0 {pie.width} {pie.height}" role="img"
      aria-label={`pie chart: ${pie.slices.map((p) => `${p.label} ${Math.round(p.share * 100)}%`).join(', ')}`}>
      {#each pie.slices as p (p.index)}
        <path class="slice" d={p.path} fill={color(p.index)}><title>{p.label}: {p.value} ({Math.round(p.share * 100)}%)</title></path>
      {/each}
    </svg>
    <figcaption>
      {#each pie.slices as p (p.index)}
        <span class="key"><span class="swatch square" style:background={color(p.index)}></span>{p.label} {Math.round(p.share * 100)}%</span>
      {/each}
    </figcaption>
  </figure>
{:else if input && layout}
  <figure class="chart">
    <svg viewBox="0 0 {layout.width} {layout.height}" role="img"
      aria-label={`${input.type} chart: ${input.series.map((s) => s.name).join(', ')}`}>
      {#each layout.yTicks as t (t.value)}
        <line class="grid" x1={layout.plot.left} x2={layout.plot.right} y1={t.pos} y2={t.pos} />
        <text class="tick" x={layout.plot.left - 4} y={t.pos} text-anchor="end" dominant-baseline="middle">{t.label}</text>
      {/each}
      {#each layout.xTicks as t (t.value)}
        <text class="tick" x={t.pos} y={layout.plot.bottom + 12} text-anchor="middle">{t.label}</text>
      {/each}
      <line class="axis" x1={layout.plot.left} x2={layout.plot.right} y1={layout.plot.bottom} y2={layout.plot.bottom} />
      {#each layout.series as s (s.index)}
        {#if s.area}<path d={s.area} fill={color(s.index)} opacity="0.18" />{/if}
        {#if s.path}<path d={s.path} fill="none" stroke={color(s.index)} stroke-width="1.5" />{/if}
        {#if input.type === 'scatter'}
          {#each s.points as p, i (i)}
            <circle cx={p.x} cy={p.y} r="2.5" fill={color(s.index)}><title>{s.name}: {p.at}, {p.value}</title></circle>
          {/each}
        {/if}
        {#each s.bars as b, i (i)}
          <rect x={b.x} y={b.y} width={b.w} height={b.h} fill={color(s.index)}><title>{s.name}: {b.value}</title></rect>
        {/each}
      {/each}
      {#if input.xLabel}
        <text class="label" x={(layout.plot.left + layout.plot.right) / 2} y={layout.height - 4} text-anchor="middle">{input.xLabel}</text>
      {/if}
      {#if input.yLabel}
        <text class="label" x="10" y={(layout.plot.top + layout.plot.bottom) / 2} text-anchor="middle"
          transform="rotate(-90 10 {(layout.plot.top + layout.plot.bottom) / 2})">{input.yLabel}</text>
      {/if}
    </svg>
    {#if input.series.length > 1}
      <figcaption>
        {#each input.series as s, i (i)}
          <span class="key"><span class="swatch" style:background={color(i)}></span>{s.name}</span>
        {/each}
      </figcaption>
    {/if}
  </figure>
{:else}
  <div class="empty">Nothing to chart.</div>
{/if}

<style>
  .chart {
    margin: 0;
  }
  svg {
    width: 100%;
    max-width: 720px;
    height: auto;
    display: block;
  }
  .grid {
    stroke: var(--border-color);
    stroke-width: 0.5;
  }
  .axis {
    stroke: var(--fg-muted);
    stroke-width: 0.75;
  }
  .tick,
  .label {
    fill: var(--fg-muted);
    font-size: 9px;
    font-family: var(--font-mono);
  }
  figcaption {
    display: flex;
    flex-wrap: wrap;
    gap: 10px;
    font-size: calc(11 * var(--px));
    color: var(--fg-muted);
  }
  .key {
    display: inline-flex;
    align-items: center;
    gap: 4px;
  }
  .swatch {
    width: 10px;
    height: 3px;
    border-radius: 1px;
  }
  .slice {
    stroke: var(--surface-base);
    stroke-width: 1;
  }
  .swatch.square {
    height: 10px;
  }
  .empty {
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
  }
</style>
