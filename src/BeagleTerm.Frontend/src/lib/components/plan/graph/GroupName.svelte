<script lang="ts">
  /** A group's heading. Where the groups are projects, it leads to the project's page. */
  import { planView } from '$lib/stores/plan-view.svelte';
  import type { TaskGroup } from '$lib/utils/task-graph';

  interface Props { group: TaskGroup; ofProjects: boolean; fallback?: string }
  let { group, ofProjects, fallback = '' }: Props = $props();

  const project = $derived(ofProjects ? (group.open[0] ?? group.finished[0])?.projectKey : undefined);
</script>

{#if project}<button type="button" class="plan-link" data-testid="plan-project-name" onclick={() => planView.open('project', { projectKey: project })}>{group.name}</button>
{:else}{group.name || fallback}{/if}

<style>
  button { font: inherit; text-align: left; overflow-wrap: anywhere; }
</style>
