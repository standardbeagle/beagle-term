<script lang="ts">
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import NotificationSourceAction from './NotificationSourceAction.svelte';
  import NotificationMembers from './NotificationMembers.svelte';
  import type { FrontendNotification } from '$lib/types';
  import { openPage } from '$lib/stores/browser-open';
  import { clearOfEntry } from '$lib/actions/clear-of-entry';
  import { leaderStore } from '$lib/stores/leader.svelte';
  import { posts } from '$lib/stores/posts.svelte';
  import { isTextField } from '$lib/utils/panel-keys';

  function severityColor(severity: FrontendNotification['severity']): string {
    switch (severity) {
      case 'success':
        return 'var(--intent-success)';
      case 'error':
        return 'var(--intent-error)';
      case 'warning':
        return 'var(--intent-warning)';
      case 'inputRequired':
        return 'var(--obj-process)';
      default:
        return 'var(--intent-info)';
    }
  }

  function severityIcon(severity: FrontendNotification['severity']): string {
    switch (severity) {
      case 'success':
        return '\u2713';
      case 'error':
        return '\u2717';
      case 'warning':
        return '\u26A0';
      case 'inputRequired':
        return '\u270E';
      default:
        return '\u2139';
    }
  }

  /** A dev server came up on a host: its localhost is forwarded first when the host needs it. */
  function openServer(toastId: string, n: FrontendNotification, url: string) {
    void openPage({
      url,
      sessionManagerId: n.origin?.sessionManagerId,
      processId: n.origin?.daemonProcessId,
      sourceId: n.sourceId
    });
    notificationStore.dismissToast(toastId);
  }

  /** The time to undo is short, and the line is far from where the button was pressed. */
  function undoKey(e: KeyboardEvent) {
    const undo = posts.dismissedAll?.undo;
    if (!undo || e.defaultPrevented || !(e.ctrlKey || e.metaKey) || e.shiftKey || e.altKey || e.key.toLowerCase() !== 'z' || isTextField(document.activeElement)) return;
    e.preventDefault();
    undo();
  }
</script>

<svelte:window onkeydown={undoKey} />

{#if notificationStore.toasts.length > 0 || posts.dismissedAll}
  <div class="toast-container" use:clearOfEntry={leaderStore.state.shown}>
    {#if posts.dismissedAll}
      {@const { text, undo } = posts.dismissedAll}
      <div class="toast" style="--severity-color: {severityColor('info')}" role="status" data-testid="dismissed-all">
        <div class="toast-accent"></div>
        <div class="toast-content line">
          <span class="line-text">{text}</span>
          {#if undo}<button type="button" class="toast-action" title="Undo (Ctrl+Z outside a text field)" aria-keyshortcuts="Control+Z" onclick={undo}>Undo</button>{/if}
          <button data-panel-close type="button" class="toast-close" onclick={() => posts.closeDismissedAll()} title="Close" aria-label="Close this message">&times;</button>
        </div>
      </div>
    {/if}
    {#each notificationStore.toasts as toast (toast.id)}
      {@const n = toast.notification}
      <div
        class="toast"
        style="--severity-color: {severityColor(n.severity)}"
        role="alert"
      >
        <div class="toast-accent"></div>
        <!-- The actions are real buttons, not a clickable card: a card that was itself a button
             could not also hold "Go to source" and "Dismiss" without nesting buttons. -->
        <div class="toast-content">
          <div class="toast-header">
            <span class="toast-icon">{severityIcon(n.severity)}</span>
            <span class="toast-title" title={n.title}>{n.title}</span>
            <button
              type="button"
              class="toast-close"
              onclick={() => notificationStore.dismissToast(toast.id)}
              title="Dismiss"
              aria-label="Dismiss notification"
            >
              &times;
            </button>
          </div>
          <div class="toast-message" title={n.message}>{n.message}</div>
          <NotificationMembers notification={n} />
          <div class="toast-actions">
            {#if n.payload?.$type === 'serverReady' && n.payload.url}
              {@const url = n.payload.url}
              <button type="button" class="toast-action" onclick={() => openServer(toast.id, n, url)}
                aria-label="Open {url}" title="Open {url}">Open</button>
            {/if}
            <NotificationSourceAction notification={n} />
          </div>
        </div>
      </div>
    {/each}
  </div>
{/if}

<style>
  .toast-container {
    position: fixed;
    /* Above the status bar, and clear of any command bar or menu in this column (clear-of-entry.ts). */
    bottom: var(--toast-bottom, 36px);
    right: 16px;
    z-index: 9999;
    display: flex;
    flex-direction: column-reverse;
    gap: 8px;
    max-width: min(380px, calc(100vw - 32px));
    /* Three long ones are taller than a short window: they scroll, and the oldest keeps its ×. */
    max-height: var(--toast-max-height, calc(100vh - 84px));
    overflow: hidden auto;
    pointer-events: none;
  }

  .toast {
    display: flex;
    flex: none;
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 6px;
    overflow: hidden;
    box-shadow: 0 4px 12px var(--scrim-overlay);
    pointer-events: all;
    animation: slideIn 0.25s ease-out;
  }

  @keyframes slideIn {
    from {
      transform: translateX(100%);
      opacity: 0;
    }
    to {
      transform: translateX(0);
      opacity: 1;
    }
  }

  .toast-accent {
    width: 4px;
    flex-shrink: 0;
    background-color: var(--severity-color);
  }

  .toast-content {
    flex: 1;
    padding: 8px 10px;
    min-width: 0;
  }

  .line {
    display: flex;
    align-items: center;
    gap: 10px;
    font-size: 0.85em;
  }

  .line-text {
    flex: 1;
    min-width: 0;
    overflow-wrap: anywhere;
  }

  .line .toast-action {
    padding: 3px 10px;
    font-size: inherit;
    font-weight: 600;
  }

  .line .toast-close {
    margin: 0 -4px 0 0;
  }

  .toast-actions {
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
  }

  /* Spacing on the children, not the row: the row is always there, and when the notification
     offers nothing it must take no room. */
  .toast-actions > :global(*) {
    margin-top: 6px;
  }

  .toast-action {
    background: none;
    border: 1px solid var(--border);
    border-radius: 4px;
    color: var(--text-primary);
    font-size: 0.75em;
    padding: 1px 8px;
    cursor: pointer;
  }

  .toast-action:hover {
    background-color: var(--surface-hover);
  }

  .toast-header {
    display: flex;
    align-items: center;
    gap: 6px;
    margin-bottom: 2px;
  }

  .toast-icon {
    color: var(--severity-color);
    font-size: 0.9em;
    flex-shrink: 0;
  }

  .toast-title {
    font-weight: 600;
    font-size: 0.85em;
    color: var(--text-primary);
    flex: 1;
    min-width: 0;
    display: -webkit-box;
    -webkit-line-clamp: 2;
    line-clamp: 2;
    -webkit-box-orient: vertical;
    overflow: hidden;
    overflow-wrap: anywhere;
  }

  .toast-close {
    background: none;
    border: none;
    color: var(--text-muted);
    font-size: 1.1em;
    cursor: pointer;
    min-width: 24px;
    min-height: 24px;
    margin: -3px -6px -3px 0;
    padding: 0;
    line-height: 1;
    flex-shrink: 0;
  }

  .toast-close:hover {
    color: var(--text-primary);
  }

  /* The reason is what the toast is for: on one line an error said "Connection failed: deploy@build-farm-eu…" and lost
     why. Four lines hold a full sentence with a host and a path in it; the rest is in the tooltip and the Inbox. */
  .toast-message {
    font-size: 0.8em;
    color: var(--text-muted);
    display: -webkit-box;
    -webkit-line-clamp: 4;
    line-clamp: 4;
    -webkit-box-orient: vertical;
    overflow: hidden;
    overflow-wrap: anywhere;
  }
</style>
