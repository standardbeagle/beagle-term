<script lang="ts">
  /** The switch over a process table: fixed values, or live ones. */
  import type { LiveProcesses } from './live-processes.svelte';

  interface Props {
    live: LiveProcesses;
  }

  let { live }: Props = $props();
</script>

<div class="live-controls">
  <button
    type="button"
    class="live-toggle"
    class:active={live.isWatching}
    onclick={live.toggleWatching}
    title={live.isWatching ? 'Stop live updates' : 'Start live updates'}
  >
    <span class="live-dot" class:pulsing={live.isWatching}></span>
    {live.isWatching ? 'Live' : 'Fixed'}
  </button>
  {#if live.isWatching}
    <span class="watching-count">{live.watchedCount} processes</span>
  {:else if live.watchError}
    <span class="watching-count watch-error" role="status">Live updates stopped: {live.watchError}</span>
  {/if}
</div>

<style>
  .live-controls {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
  }

  .live-toggle {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    padding: 4px 10px;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.15s;
  }

  .live-toggle:hover {
    background: var(--bg-hover);
    color: var(--fg-primary);
  }

  .live-toggle.active {
    background: color-mix(in srgb, var(--accent-green) 15%, var(--bg-secondary));
    border-color: var(--accent-green);
    color: var(--accent-green);
  }

  .live-dot {
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--fg-muted);
    transition: background-color 0.15s;
  }

  .live-toggle.active .live-dot {
    background: var(--accent-green);
  }

  .live-dot.pulsing {
    animation: pulse-dot 1.5s ease-in-out infinite;
  }

  @keyframes pulse-dot {
    0%, 100% { opacity: 1; transform: scale(1); }
    50% { opacity: 0.6; transform: scale(0.85); }
  }

  .watching-count {
    font-size: 0.8em;
    color: var(--fg-muted);
  }

  .watch-error {
    color: var(--intent-error);
  }
</style>
