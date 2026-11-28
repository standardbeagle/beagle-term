<script lang="ts">
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import NotificationSourceAction from './NotificationSourceAction.svelte';
  import NotificationMembers from './NotificationMembers.svelte';
</script>

{#if notificationStore.notifications.length > 0}
  <div class="section-header">
    <span class="section-title">Notifications</span>
    <div class="section-actions">
      <span class="section-count">{notificationStore.notifications.length}</span>
      <button
        type="button"
        class="section-clear-btn"
        onclick={() => notificationStore.dismissAll()}
        title="Clear all notifications"
      >
        Clear
      </button>
    </div>
  </div>

  {#each notificationStore.notifications.slice(0, 20) as notification (notification.id)}
    <article
      class="process-card notification-card"
      class:severity-error={notification.severity === 'error'}
      class:severity-warning={notification.severity === 'warning'}
      class:severity-success={notification.severity === 'success'}
      class:severity-input={notification.severity === 'inputRequired'}
      class:severity-info={notification.severity === 'info'}
    >
      <div class="card-header">
        <div class="status-indicator">
          {#if notification.severity === 'success'}
            <span class="icon success">&#x2713;</span>
          {:else if notification.severity === 'error'}
            <span class="icon error">&#x2717;</span>
          {:else if notification.severity === 'warning'}
            <span class="icon warning-icon">&#x26A0;</span>
          {:else if notification.severity === 'inputRequired'}
            <span class="icon input-icon">&#x270E;</span>
          {:else}
            <span class="icon info-icon">&#x2139;</span>
          {/if}
        </div>

        <div class="card-info">
          <code class="command">{notification.title}</code>
          <div class="meta">
            <span class="notification-message">{notification.message}</span>
          </div>
          <NotificationMembers {notification} />
          <div class="source-row">
            <NotificationSourceAction {notification} />
          </div>
        </div>

        <button
          type="button"
          class="close-btn"
          style="opacity: 1;"
          onclick={() => notificationStore.dismiss(notification.id)}
          title="Dismiss"
        >
          &times;
        </button>
      </div>
    </article>
  {/each}

  {#if notificationStore.notifications.length > 20}
    <div class="overflow-note">
      +{notificationStore.notifications.length - 20} more notifications
    </div>
  {/if}
{/if}

<style>
  .section-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: var(--spacing-xs) var(--spacing-sm);
    margin-top: var(--spacing-sm);
    color: var(--fg-muted);
    font-size: 0.75em;
    text-transform: uppercase;
    letter-spacing: 0.5px;
  }

  .section-header:first-child {
    margin-top: 0;
  }

  .section-title {
    font-weight: 600;
  }

  .section-count {
    background-color: var(--bg-tertiary);
    padding: 1px 6px;
    border-radius: 8px;
  }

  .section-actions {
    display: flex;
    align-items: center;
    gap: var(--spacing-xs);
  }

  .section-clear-btn {
    padding: 0 4px;
    background: transparent;
    border: none;
    color: var(--fg-muted);
    font-size: 0.85em;
    cursor: pointer;
    transition: color 0.1s;
  }

  .section-clear-btn:hover {
    color: var(--intent-error);
  }

  .process-card {
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    overflow: hidden;
    transition: border-color 0.15s;
  }

  .process-card:hover {
    border-color: var(--fg-muted);
  }

  .notification-card.severity-error {
    border-left: 3px solid var(--intent-error);
  }

  .notification-card.severity-warning {
    border-left: 3px solid var(--intent-warning);
  }

  .notification-card.severity-success {
    border-left: 3px solid var(--intent-success);
  }

  .notification-card.severity-input {
    border-left: 3px solid var(--obj-process);
  }

  .notification-card.severity-info {
    border-left: 3px solid var(--intent-info);
  }

  .card-header {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    width: 100%;
    padding: var(--spacing-sm) var(--spacing-md);
    background: transparent;
    border: none;
    text-align: left;
    color: var(--fg-primary);
    transition: background-color 0.1s;
  }

  .card-header:hover {
    background-color: var(--bg-hover);
  }

  .status-indicator {
    width: 20px;
    display: flex;
    justify-content: center;
    flex-shrink: 0;
  }

  .icon {
    font-size: 0.95em;
  }

  .icon.success {
    color: var(--accent-green);
  }

  .icon.error {
    color: var(--accent-red);
  }

  .warning-icon {
    color: var(--intent-warning);
  }

  .input-icon {
    color: var(--obj-process);
  }

  .info-icon {
    color: var(--intent-info);
  }

  .card-info {
    flex: 1;
    min-width: 0;
  }

  .command {
    display: block;
    font-family: var(--font-mono);
    font-size: 0.9em;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    color: var(--fg-primary);
  }

  .meta {
    display: flex;
    gap: var(--spacing-sm);
    margin-top: 2px;
    color: var(--fg-muted);
    font-size: 0.8em;
  }

  .source-row {
    display: flex;
    min-width: 0;
  }

  .source-row > :global(*) {
    margin-top: 4px;
  }

  .notification-message {
    color: var(--fg-secondary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    max-width: 200px;
  }

  .close-btn {
    padding: 0 6px;
    background: transparent;
    border: none;
    color: var(--fg-muted);
    font-size: 1.1em;
    cursor: pointer;
    opacity: 0;
    transition: all 0.1s;
    line-height: 1;
  }

  .card-header:hover .close-btn {
    opacity: 1;
  }

  .close-btn:hover {
    color: var(--accent-red);
  }

  .overflow-note {
    text-align: center;
    padding: var(--spacing-xs);
    color: var(--fg-muted);
    font-size: 0.8em;
    font-style: italic;
  }
</style>
