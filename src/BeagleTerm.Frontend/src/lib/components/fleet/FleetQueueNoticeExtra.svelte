<script lang="ts">
  /**
   * Under a state-review queue notice in the post card (the Inbox, the notice column): the same banner and one-click
   * acts as the Fleet panel's. Keeps the allocation snapshot fed while shown (the store is ref-counted).
   */
  import { onMount } from 'svelte';
  import type { Post } from '$lib/stores/post-model';
  import { fleetAllocationStore, fleetPanel } from '$lib/stores/fleet-allocation.svelte';
  import FleetQueueAlert from './FleetQueueAlert.svelte';
  import { queueNoticeOf } from './fleet-queue-view';

  let { post }: { post: Post } = $props();

  const notice = $derived(queueNoticeOf(post.key));
  onMount(() => fleetAllocationStore.start({ watching: true }));
</script>

{#if notice}
  <div class="extra" data-testid="post-fleet-queue">
    <FleetQueueAlert {notice} text={notice.kind === 'false-bottleneck' ? 'Runs could start now' : 'Real shortage'}
      snapshot={fleetAllocationStore.snapshot} confirmAction={(q) => confirm(q)}
      onOpenQueue={(host, project) => fleetPanel.openQueue(host, project)} />
  </div>
{/if}

<style>
  .extra { margin: 8px 0; }
</style>
