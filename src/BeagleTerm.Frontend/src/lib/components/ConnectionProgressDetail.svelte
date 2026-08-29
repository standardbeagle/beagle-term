<script lang="ts">
  /**
   * The stage trail of a connect: what it has done, how long each step took, and what it is on
   * now. Rendered wherever a connect would otherwise be a bare throbber.
   *
   * The live stage ticks its own elapsed time. That is the point of the component rather than a
   * decoration: a stage message alone cannot distinguish "handshaking" from "has been
   * handshaking for ninety seconds", and those call for opposite reactions from the user.
   */
  import { onMount } from 'svelte';
  import type { ConnectionStageEntry } from '$lib/utils/connection-stages';
  import { stageLabel, uploadPercent, formatStageDuration } from '$lib/utils/connection-stages';

  interface Props {
    stages: ConnectionStageEntry[];
    /** False once the attempt has settled: the trail stops ticking and reads as history. */
    live?: boolean;
    /** Show only the last N stages. Unset shows all. */
    limit?: number;
  }

  let { stages, live = true, limit }: Props = $props();

  // Ticks only while something is actually running — an idle timer redrawing a finished trail
  // is wasted work on every desktop that has ever connected (cleanup-on-destroy rule).
  let nowMs = $state(Date.now());
  onMount(() => {
    if (!live) return;
    const id = setInterval(() => { nowMs = Date.now(); }, 250);
    return () => clearInterval(id);
  });

  const shown = $derived(limit != null ? stages.slice(-limit) : stages);
  const hiddenCount = $derived(Math.max(0, stages.length - shown.length));
</script>

{#if stages.length > 0}
  <ul class="stage-trail" data-testid="connection-stage-trail">
    {#if hiddenCount > 0}
      <li class="stage-row stage-elided">+{hiddenCount} earlier</li>
    {/if}
    {#each shown as entry (entry.stage + entry.startedAt)}
      {@const isCurrent = entry.endedAt === undefined && live}
      {@const pct = uploadPercent(entry.stage, entry.message)}
      <li
        class="stage-row"
        class:is-current={isCurrent}
        class:is-done={entry.endedAt !== undefined}
        data-testid="connection-stage"
        data-stage={entry.stage}
      >
        <span class="stage-marker" aria-hidden="true">
          {#if isCurrent}
            <span class="stage-spinner"></span>
          {:else}
            ✓
          {/if}
        </span>
        <span class="stage-name">{stageLabel(entry.stage)}</span>
        {#if pct !== null}
          <span class="stage-bar" aria-hidden="true">
            <span class="stage-bar-fill" style="width: {pct}%"></span>
          </span>
          <span class="stage-pct">{pct}%</span>
        {/if}
        <span class="stage-duration">{formatStageDuration(entry, nowMs)}</span>
      </li>
    {/each}
  </ul>
{/if}

<style>
  .stage-trail {
    list-style: none;
    margin: 0;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
    font-size: calc(var(--font-size) * 0.7);
    font-family: var(--font-mono);
  }

  .stage-row {
    display: flex;
    align-items: center;
    gap: 6px;
    color: var(--fg-muted);
    white-space: nowrap;
  }

  .stage-row.is-current {
    color: var(--fg-primary);
  }

  .stage-elided {
    padding-left: 18px;
    font-style: italic;
    opacity: 0.7;
  }

  .stage-marker {
    width: 12px;
    display: inline-flex;
    justify-content: center;
    flex-shrink: 0;
    color: var(--intent-success, var(--fg-muted));
  }

  .stage-row.is-current .stage-marker {
    color: var(--category-accent, var(--fg-primary));
  }

  .stage-spinner {
    width: 7px;
    height: 7px;
    border: 1.5px solid color-mix(in srgb, currentColor 30%, transparent);
    border-top-color: currentColor;
    border-radius: 50%;
    animation: stage-spin 0.8s linear infinite;
  }

  @keyframes stage-spin {
    to { transform: rotate(360deg); }
  }

  @media (prefers-reduced-motion: reduce) {
    .stage-spinner { animation: none; }
  }

  .stage-name {
    flex: 0 1 auto;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .stage-bar {
    flex: 1 1 40px;
    min-width: 24px;
    max-width: 90px;
    height: 3px;
    border-radius: 2px;
    background: color-mix(in srgb, var(--fg-muted) 25%, transparent);
    overflow: hidden;
  }

  .stage-bar-fill {
    display: block;
    height: 100%;
    background: var(--category-accent, var(--fg-primary));
    transition: width 0.2s linear;
  }

  .stage-pct {
    font-variant-numeric: tabular-nums;
  }

  .stage-duration {
    margin-left: auto;
    padding-left: 8px;
    font-variant-numeric: tabular-nums;
    opacity: 0.8;
  }
</style>
