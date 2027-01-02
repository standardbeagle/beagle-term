<script lang="ts">
  /** Why no work of a project starts now: it is paused, or its branch cannot be fetched. */
  import { clock, count } from '$lib/utils/formats.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { backlogStore } from '$lib/stores/backlog.svelte';

  interface Props { /** The project as each host with a backlog keys it. */ queues: Array<{ hostKey: string; project: string }>; paused: boolean; now: number; manyHosts: boolean }
  let { queues, paused, now, manyHosts }: Props = $props();

  const unfetched = $derived(queues.flatMap((q) => (backlogStore.host(q.hostKey)?.fetchTroubles ?? []).filter((t) => t.project === q.project).map((t) => ({ ...t, hostKey: q.hostKey }))));
</script>

{#if paused}<p class="plan-caution" data-testid="project-paused">This project is paused: nothing new starts in it.</p>{/if}
{#each unfetched as t (`${t.hostKey} ${t.branch}`)}<p class="plan-caution" data-testid="project-unfetched">The branch {t.branch} could not be fetched from its remote since {clock(t.since, now)}{manyHosts ? ` (${hostLabelOf(t.hostKey)})` : ''}: {count(t.failures)} tries failed. {t.nextAt > now ? `The next one is at ${clock(t.nextAt, now)}, or at once when you start or plan an item` : 'It is tried again soon'}.</p>{/each}
