<script lang="ts">
  /** A task's state as a sign that is told apart without its colour. */
  import { stateName } from '$lib/utils/task-graph';
  interface Props { state: string; size?: number; /** False where the word stands beside it. */ named?: boolean }
  let { state, size = 15, named = true }: Props = $props();
</script>

<svg width={size} height={size} viewBox="0 0 16 16" data-state={state} role={named ? 'img' : undefined} aria-label={named ? stateName({ state }) : undefined} aria-hidden={named ? undefined : 'true'}>
  {#if state === 'finished'}<path d="M3 8.4l3.4 3.4L13 5" stroke-width="2" />
  {:else if state === 'needs-you'}<circle class="full" cx="8" cy="8" r="7" /><path class="on" d="M6 6.2a2 2 0 1 1 2.9 1.8c-.6.3-.9.7-.9 1.4M8 11.7v.3" stroke-width="1.7" />
  {:else}
    <circle cx="8" cy="8" r="6.2" />
    {#if state === 'running'}<path class="full" d="M6.2 4.9v6.2l5-3.1z" />
    {:else if state === 'landing'}<path d="M8 11.4V5M5.4 7.4 8 4.8l2.6 2.6" />
    {:else if state === 'waits'}<path d="M6.2 5.4v5.2M9.8 5.4v5.2" />{/if}
  {/if}
</svg>

<style>
  svg { flex: none; --c: var(--text-muted); fill: none; stroke: var(--c); stroke-width: 1.6; stroke-linecap: round; }
  .full { fill: var(--c); stroke: none; }
  .on { stroke: var(--surface-base); }
  [data-state='running'] { --c: var(--plan-work); }
  [data-state='needs-you'] { --c: var(--plan-need); }
  [data-state='ready'] { --c: var(--text-primary); }
  [data-state='landing'], [data-state='finished'] { --c: var(--tx-done); }
</style>
