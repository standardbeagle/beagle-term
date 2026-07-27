<script lang="ts">
  import { onMount } from 'svelte';
  import { notificationStore } from '$lib/stores/notifications.svelte';

  let { error, reset }: { error: Error; reset: () => void } = $props();

  onMount(() => {
    notificationStore.reportError(error.message);
  });
</script>

<div class="content-error">
  <p>{error.message}</p>
  <button type="button" onclick={reset}>Retry</button>
</div>

<style>
  .content-error {
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    height: 100%;
    gap: 8px;
    color: var(--intent-error);
    font-size: 0.9em;
  }

  .content-error button {
    padding: 4px 12px;
    background: transparent;
    border: 1px solid var(--intent-error);
    border-radius: 3px;
    color: var(--intent-error);
    cursor: pointer;
  }
</style>
