<script lang="ts">
  /**
   * An agent chat's running numbers — time working / open, time blocked on you, turns, tokens,
   * context fill, cost, quota and when it resets, tool calls, model. One
   * component for the chat's header row and the dock card (`compact`), reading the session's
   * shared AgentStats, so the two can never show different numbers.
   */
  import { activityClock, minuteClock } from '$lib/stores/activity-clock.svelte';
  import { statItems, statsNeedClock, type AgentStats } from '$lib/stores/agent-stats.svelte';

  interface Props {
    stats: AgentStats;
    compact?: boolean;
  }
  let { stats, compact = false }: Props = $props();

  // The seconds move only while a stretch is open (working, or waiting on the user): then the 1s clock. Otherwise
  // what moves on its own — a quota's "resets in", how long the chat has been open — says minutes, so the minute
  // clock. An idle panel used to hold the 1s clock for its quota and re-render every second it was open.
  const ticking = $derived(statsNeedClock(stats));
  $effect(() => {
    if (!ticking) return;
    return activityClock.acquire();
  });
  $effect(() => {
    if (ticking) return;
    return minuteClock.acquire();
  });

  const now = $derived(ticking ? activityClock.now : minuteClock.now);
  const items = $derived(statItems(stats.snapshot(now), now, compact, !ticking));
</script>

{#if items.length > 0}
  <div class="agent-stats" class:compact data-testid="agent-stats" aria-label="Agent statistics">
    {#each items as item (item.key)}
      <span class="stat" class:warn={item.warn} data-stat={item.key} title={item.title}>{item.text}</span>
    {/each}
  </div>
{/if}

<style>
  .agent-stats {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 2px var(--spacing-md, 12px);
    padding: 2px var(--spacing-md, 12px);
    font-family: var(--font-mono);
    font-size: 0.72em;
    color: var(--fg-muted);
    background: var(--bg-secondary);
    border-bottom: 1px solid var(--border-color, transparent);
    flex-shrink: 0;
    min-width: 0;
  }

  .agent-stats.compact {
    padding: 0;
    gap: 0 var(--spacing-sm, 8px);
    background: none;
    border: none;
    font-size: 0.68em;
    flex-wrap: nowrap;
    overflow: hidden;
  }

  .stat {
    white-space: nowrap;
  }

  .compact .stat:last-child {
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .stat.warn {
    color: var(--accent-yellow, #d7a700);
  }
</style>
