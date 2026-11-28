<script lang="ts">
  /**
   * The members of a coalesced notification (`notification-coalesce.ts`) — shared by the toast and
   * the drawer. A merged entry says the burst in one sentence; this keeps each thing it stands for
   * reachable: failures are always listed (each needs its own action and is never folded out of
   * sight), the rest behind a disclosure, and every member whose source can be reached gets its
   * own "Go to".
   */
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import type { FrontendNotification, NotificationMember } from '$lib/types';

  interface Props {
    notification: FrontendNotification;
  }

  let { notification }: Props = $props();

  const members = $derived(notification.members ?? []);
  const failed = $derived(members.filter((m) => m.failed));
  const rest = $derived(members.filter((m) => !m.failed));
  // A single member is the sentence itself; a list of one would repeat it.
  const show = $derived(members.length > 1 || failed.length > 0);

  function reachable(m: NotificationMember): boolean {
    return notificationStore.memberTarget(notification, m).kind === 'focus';
  }
</script>

{#snippet line(m: NotificationMember)}
  <li class="member" class:failed={m.failed} data-testid="notification-member">
    <span class="label">{m.label}</span>
    {#if (m.count ?? 1) > 1}<span class="count">×{m.count}</span>{/if}
    {#if m.detail}<span class="detail" title={m.detail}>{m.detail}</span>{/if}
    {#if reachable(m)}
      <button
        type="button"
        class="go"
        aria-label="Go to {m.label}"
        title="Go to {m.label}"
        onclick={(e) => { e.stopPropagation(); notificationStore.focusMember(notification.id, m.id); }}
      >Go to</button>
    {/if}
  </li>
{/snippet}

{#if show}
  <div class="members">
    {#if failed.length > 0}
      <ul class="list" aria-label="Needs attention">
        {#each failed as m (m.id)}{@render line(m)}{/each}
      </ul>
    {/if}
    {#if rest.length > 0}
      <details>
        <summary>{failed.length > 0 ? `${rest.length} more` : `Show all ${rest.length}`}</summary>
        <ul class="list">
          {#each rest as m (m.id)}{@render line(m)}{/each}
        </ul>
      </details>
    {/if}
  </div>
{/if}

<style>
  .members {
    margin-top: 4px;
    font-size: 0.8em;
    min-width: 0;
  }

  summary {
    cursor: pointer;
    color: var(--text-muted);
  }

  summary:focus-visible,
  .go:focus-visible {
    outline: 2px solid var(--focus-ring, var(--intent-info));
    outline-offset: 1px;
  }

  .list {
    list-style: none;
    margin: 2px 0 0;
    padding: 0;
    display: flex;
    flex-direction: column;
    gap: 2px;
  }

  .member {
    display: flex;
    align-items: baseline;
    gap: 6px;
    min-width: 0;
  }

  .member.failed .label {
    color: var(--intent-error);
  }

  .label {
    font-weight: 600;
    flex-shrink: 0;
  }

  .count {
    color: var(--text-muted);
    flex-shrink: 0;
  }

  .detail {
    color: var(--text-muted);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
    flex: 1;
  }

  .go {
    margin-left: auto;
    flex-shrink: 0;
    background: none;
    border: 1px solid var(--border);
    border-radius: 4px;
    color: var(--text-primary);
    font-size: 0.9em;
    padding: 0 6px;
    cursor: pointer;
  }

  .go:hover {
    background-color: var(--surface-hover, var(--bg-hover));
  }
</style>
