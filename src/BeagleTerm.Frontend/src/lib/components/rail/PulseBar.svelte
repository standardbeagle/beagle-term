<script lang="ts">
  /**
   * The pulse (spec v11 §3.8): a fixed two-line row above the Sessions and Projects lists that says
   * how many things need you, how long the oldest has waited, and what it is. A click — or
   * Ctrl+Alt+J anywhere — goes to the next one in Inbox order. Absent when nothing needs you: an
   * empty pulse would be a row that says nothing.
   */
  import { inboxStore } from '$lib/stores/inbox.svelte';
  import { railClock } from '$lib/stores/rail.svelte';
  import { needsCountText } from '$lib/utils/inbox-items';
  import { shortAge } from '$lib/utils/rail-nodes';
  import StateOrb from './StateOrb.svelte';

  interface Props {
    onNext: () => void;
  }

  let { onNext }: Props = $props();

  const inbox = inboxStore();
  const eligible = $derived(inbox.eligible);
  const oldest = $derived(
    eligible.reduce<number | undefined>(
      (min, e) => (e.since !== undefined && (min === undefined || e.since < min) ? e.since : min),
      undefined
    )
  );
  const first = $derived(eligible[0]);

  // Held while anything needs you: a boolean, so the effect re-runs when that flips and not on every
  // Inbox rebuild (the Inbox is derived from the clock itself, so `eligible` is new on every tick).
  const anyEligible = $derived(eligible.length > 0);
  $effect(() => {
    if (!anyEligible) return;
    return railClock.acquire();
  });
  const age = $derived(oldest !== undefined ? shortAge(oldest, railClock.now) : null);
</script>

{#if first}
  <button
    type="button"
    class="pulse"
    onclick={onNext}
    title="Go to the next thing that needs you (Ctrl+Alt+J)"
    data-testid="rail-pulse"
  >
    <span class="lead"><StateOrb state="needs" halo /></span>
    <span class="tx">
      <span class="l1">
        <span class="count">{needsCountText(eligible.length)}</span>
        {#if age}<span class="age">oldest {age}</span>{/if}
      </span>
      <span class="l2" title={first.title}>{first.title}</span>
    </span>
  </button>
{/if}

<style>
  .pulse {
    display: flex;
    align-items: flex-start;
    gap: 6px;
    width: calc(100% - 12px);
    margin: 4px 6px;
    padding: 5px 8px;
    border: 1px solid var(--border);
    border-radius: 6px;
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    font-size: var(--fs-meta);
    line-height: 1.35;
    text-align: left;
    cursor: pointer;
  }

  .pulse:hover {
    background: var(--rail-hover);
  }

  .pulse:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .lead {
    flex: none;
    width: 14px;
    height: 18px;
    display: grid;
    place-items: center;
  }

  .tx {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
  }

  .l1 {
    display: flex;
    align-items: baseline;
    gap: 6px;
  }

  .count {
    font-weight: 600;
  }

  .age {
    margin-left: auto;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }

  .l2 {
    color: var(--text-muted);
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }
</style>
