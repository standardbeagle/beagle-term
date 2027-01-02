<script lang="ts">
  /** Shows or folds the finished tasks of a group. */
  import { count } from '$lib/utils/formats.svelte';
  import type { TaskGroup } from '$lib/utils/task-graph';
  interface Props { group: TaskGroup; unfolded: boolean; onFold: (g: TaskGroup) => void }
  let { group, unfolded, onFold }: Props = $props();
</script>

{#if group.finished.length > 0}
  <button type="button" class="plan-link fold" aria-expanded={unfolded} data-testid="tasks-finished" onclick={() => onFold(group)}>{unfolded ? 'Hide' : 'Show'} {count(group.finished.length)} finished</button>
{/if}

<style>
  .fold { font-size: 0.88em; color: var(--text-muted); }
</style>
