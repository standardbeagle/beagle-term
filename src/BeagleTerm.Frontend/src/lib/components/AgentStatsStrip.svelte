<script lang="ts">
  /**
   * An agent chat's running numbers — time working / open, time blocked on you, turns, tokens,
   * context fill, cost or premium requests, quota and when it resets, tool calls, model. One
   * component for the chat's header row and the dock card (`compact`), reading the session's
   * shared AgentStats, so the two can never show different numbers.
   */
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { statItems, statsNeedClock, type AgentStats } from '$lib/stores/agent-stats.svelte';

  interface Props {
    stats: AgentStats;
    compact?: boolean;
  }
  let { stats, compact = false }: Props = $props();

  // The clocks move while a stretch is open, and a quota's "resets in" moves always — hold the
  // shared clock only while something on the strip would change with it.
  $effect(() => {
    if (!statsNeedClock(stats) && stats.quotas.every((q) => q.resetsAt === undefined)) return;
    return activityClock.acquire();
  });

  const items = $derived(statItems(stats.snapshot(activityClock.now), activityClock.now, compact));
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
