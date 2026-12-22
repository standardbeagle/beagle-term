<script lang="ts">
  /**
   * A status item's structured tooltip (docs/features/status-items.md, "Rich items"): the item's own line as the
   * heading, then the sections its terminal sent — a heading, rows of label / value / meter, a muted note — and what a
   * click does. Text only: every string is rendered as text, never markup, so a terminal cannot inject anything.
   *
   * It is a tooltip, not a dialog: nothing in it takes focus and the pointer passes through it. It is moved to
   * `document.body` so the status bar cannot clip it, and placed above its item (the bar is at the bottom), kept inside
   * the window horizontally.
   */
  import { portal } from '$lib/actions/portal';
  import { meterFraction, type StatusCard } from '$lib/utils/status-items';

  interface Props {
    id: string;
    card: StatusCard;
    /** The item's box in viewport coordinates, measured when the card opened. */
    anchor: { top: number; left: number; right: number; bottom: number };
  }

  let { id, card, anchor }: Props = $props();

  const GAP = 6;
  const MAX_WIDTH = 360;
  let width = $state(0);

  const viewW = typeof window !== 'undefined' ? window.innerWidth : 1024;
  const viewH = typeof window !== 'undefined' ? window.innerHeight : 768;

  // Right edges aligned with the item when it fits, else kept inside the window.
  const left = $derived(Math.max(GAP, Math.min(anchor.right - (width || MAX_WIDTH), viewW - (width || MAX_WIDTH) - GAP)));
  const bottom = $derived(Math.max(GAP, viewH - anchor.top + GAP));
</script>

<div
  use:portal
  {id}
  class="status-card"
  role="tooltip"
  data-testid="status-card"
  style:left="{left}px"
  style:bottom="{bottom}px"
  style:max-width="{MAX_WIDTH}px"
  bind:offsetWidth={width}
>
  <div class="lead" data-testid="status-card-lead">{card.lead}</div>
  {#each card.sections as section, i (i)}
    <section class="section" data-testid="status-card-section">
      {#if section.heading}<h3 class="heading">{section.heading}</h3>{/if}
      {#if section.rows.length > 0}
        <dl class="rows">
          {#each section.rows as row, j (j)}
            <div class="row tone-{row.tone ?? 'none'}" data-testid="status-card-row">
              <dt>{row.label}</dt>
              <dd>
                {#if row.meter}
                  <span class="meter" role="meter" aria-valuemin="0" aria-valuemax={row.meter.max} aria-valuenow={row.meter.value}
                    aria-label={row.label}><span class="fill" style:width="{meterFraction(row.meter) * 100}%"></span></span>
                {/if}
                {#if row.tone}<span class="dot" aria-hidden="true"></span>{/if}
                {#if row.value}<span class="value">{row.value}</span>{/if}
              </dd>
            </div>
          {/each}
        </dl>
      {/if}
      {#if section.note}<p class="note">{section.note}</p>{/if}
    </section>
  {/each}
  {#if card.running}<p class="note">Running…</p>{/if}
  <p class="click">{card.click}</p>
</div>

<style>
  .status-card {
    position: fixed;
    z-index: 10000;
    box-sizing: border-box;
    min-width: 200px;
    padding: 8px 10px 7px;
    border-radius: 6px;
    border: 1px solid var(--border-strong, var(--border-color));
    background: var(--surface-overlay, var(--bg-secondary));
    color: var(--text-primary, var(--fg-primary));
    box-shadow: 0 6px 24px -6px rgba(0, 0, 0, 0.45);
    font-size: calc(11 * var(--px));
    line-height: 1.4;
    pointer-events: none;
    overflow-wrap: anywhere;
    animation: status-card-in 0.12s ease-out;
  }

  @keyframes status-card-in {
    from { opacity: 0; transform: translateY(2px); }
    to { opacity: 1; transform: none; }
  }

  @media (prefers-reduced-motion: reduce) {
    .status-card { animation: none; }
  }

  .lead {
    font-size: calc(12 * var(--px));
    font-weight: 600;
    margin-bottom: 2px;
  }

  .section {
    margin-top: 7px;
  }

  .section + .section {
    padding-top: 6px;
    border-top: 1px solid color-mix(in srgb, var(--border-color) 60%, transparent);
  }

  .heading {
    margin: 0 0 3px;
    font-size: calc(11 * var(--px));
    font-weight: 600;
  }

  .rows {
    margin: 0;
    display: grid;
    grid-template-columns: max-content 1fr;
    column-gap: 10px;
    row-gap: 2px;
  }

  .row {
    display: contents;
  }

  dt {
    color: var(--fg-muted);
  }

  dd {
    margin: 0;
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
    /* Numbers line up down the column. */
    font-variant-numeric: tabular-nums;
  }

  .meter {
    flex: none;
    width: 48px;
    height: 5px;
    border-radius: 3px;
    background: color-mix(in srgb, var(--fg-muted) 30%, transparent);
    overflow: hidden;
  }

  .fill {
    display: block;
    height: 100%;
    background: var(--dot, var(--fg-secondary));
  }

  /* The tone is a dot and the meter's fill, never the text's colour (Decision 4). */
  .dot {
    flex: none;
    width: 6px;
    height: 6px;
    border-radius: 50%;
    background: var(--dot, currentColor);
  }

  .tone-ok { --dot: var(--intent-success); }
  .tone-warn { --dot: var(--intent-warning); }
  .tone-bad { --dot: var(--intent-error); }
  .tone-info { --dot: var(--intent-info); }

  .note {
    margin: 3px 0 0;
    font-size: calc(10 * var(--px));
    color: var(--fg-muted);
    white-space: pre-line;
  }

  .click {
    margin: 7px 0 0;
    padding-top: 5px;
    border-top: 1px solid color-mix(in srgb, var(--border-color) 60%, transparent);
    font-size: calc(10 * var(--px));
    color: var(--fg-muted);
  }
</style>
