<script lang="ts">
  /**
   * One resource of a host as a stacked bar: each surface's bookings in its own colour, the user
   * reserve (the part the user's own load is using solid, the rest hatched), load nobody booked
   * beyond the reserve, and free. The segments are `hostBar`'s; this only draws them. The bar is
   * an image to assistive tech with the same facts in words, and a legend under it says them too,
   * because a hatch and a colour carry nothing to someone who cannot see them.
   */
  import { amountText, barDescription, resourceName, surfaceColor, type Bar } from '$lib/utils/fleet-view';

  interface Props {
    bar: Bar;
  }

  let { bar }: Props = $props();

  const description = $derived(barDescription(bar));
  const used = $derived(bar.segments.filter((s) => s.kind !== 'free').reduce((a, s) => a + s.value, 0));
</script>

<div class="fleet-bar" data-testid="fleet-bar" data-resource={bar.resource}>
  <div class="bar-head">
    <!-- Bookings, not use: 12 of 8 cores booked says nothing of how busy the machine is (the line above it does). -->
    <span class="bar-name">{resourceName(bar.resource)} booked</span>
    <span class="bar-total" class:over={bar.over}>
      {amountText(bar.resource, used)} / {amountText(bar.resource, bar.total)}{bar.capacityKnown ? '' : ' budgeted'}
      {#if bar.over}<span class="over-word">over</span>{/if}
    </span>
  </div>
  <div class="track" role="img" aria-label={description} title={description}>
    {#each bar.segments as s, i (i)}
      <span
        class="seg seg-{s.kind}"
        data-kind={s.kind}
        data-surface={s.surfaceIndex ?? null}
        style:width="{s.percent}%"
        style:--seg-color={s.kind === 'surface' ? surfaceColor(s.surfaceIndex ?? 0) : null}
      ></span>
    {/each}
  </div>
  <ul class="legend" aria-hidden="true">
    {#each bar.segments as s, i (i)}
      <li>
        <span class="swatch seg-{s.kind}"
          style:--seg-color={s.kind === 'surface' ? surfaceColor(s.surfaceIndex ?? 0) : null}></span>
        {s.label} {amountText(bar.resource, s.value)}
      </li>
    {/each}
  </ul>
</div>

<style>
  .fleet-bar {
    display: flex;
    flex-direction: column;
    gap: 3px;
  }

  .bar-head {
    display: flex;
    justify-content: space-between;
    gap: 8px;
    font-size: var(--fs-meta);
  }

  .bar-name {
    color: var(--text-muted);
  }

  .bar-total {
    color: var(--text-primary);
    font-variant-numeric: tabular-nums;
  }

  .bar-total.over,
  .over-word {
    color: var(--tx-error);
    font-weight: 600;
  }

  .track {
    display: flex;
    height: 10px;
    border-radius: 4px;
    overflow: hidden;
    border: 1px solid var(--border);
    background: var(--surface-base);
  }

  .seg {
    height: 100%;
    min-width: 0;
  }

  .seg-surface,
  .swatch.seg-surface {
    background: var(--seg-color, var(--accent));
  }

  .seg-reserve-used,
  .swatch.seg-reserve-used {
    background: var(--text-muted);
  }

  .seg-reserve,
  .swatch.seg-reserve {
    background: repeating-linear-gradient(
      135deg,
      color-mix(in srgb, var(--text-muted) 45%, transparent) 0 3px,
      transparent 3px 6px
    );
  }

  .seg-unattributed,
  .swatch.seg-unattributed {
    background: var(--st-stalled);
  }

  .seg-free {
    background: transparent;
  }

  .swatch.seg-free {
    border: 1px solid var(--border-strong);
  }

  .legend {
    display: flex;
    flex-wrap: wrap;
    gap: 2px 10px;
    margin: 0;
    padding: 0;
    list-style: none;
    font-size: var(--fs-label);
    color: var(--text-subtle);
  }

  .legend li {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    white-space: nowrap;
  }

  .swatch {
    display: inline-block;
    width: 8px;
    height: 8px;
    border-radius: 2px;
  }
</style>
