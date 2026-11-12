<script lang="ts">
  /**
   * "Go to source" for one notification — shared by the toast and the drawer so the two cannot
   * disagree. Resolved on every render (`notificationStore.targetOf`), so it follows the source's
   * desktop as it is switched, detached or shut down: a reachable source gets a real button, a
   * detached or vanished one says so, and a notification about nothing in particular renders
   * nothing. Never a button that does nothing.
   */
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { describeNotificationTarget } from '$lib/stores/notification-target';
  import type { FrontendNotification } from '$lib/types';

  interface Props {
    notification: FrontendNotification;
  }

  let { notification }: Props = $props();

  let described = $derived(describeNotificationTarget(notificationStore.targetOf(notification)));
</script>

{#if described.action}
  <button
    type="button"
    class="source-action"
    aria-label={described.label}
    title={described.label}
    onclick={(e) => { e.stopPropagation(); notificationStore.focusSource(notification.id); }}
  >
    {described.action}
  </button>
{:else if described.note}
  <span class="source-note">{described.note}</span>
{/if}

<style>
  .source-action {
    background: none;
    border: 1px solid var(--border, var(--border-color));
    border-radius: 4px;
    color: var(--text-primary, var(--fg-primary));
    font-size: 0.75em;
    padding: 1px 8px;
    cursor: pointer;
    flex-shrink: 0;
  }

  .source-action:hover {
    background-color: var(--surface-hover, var(--bg-hover));
  }

  .source-action:focus-visible {
    outline: 2px solid var(--intent-info);
    outline-offset: 1px;
  }

  .source-note {
    font-size: 0.75em;
    color: var(--text-muted, var(--fg-muted));
    font-style: italic;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }
</style>
