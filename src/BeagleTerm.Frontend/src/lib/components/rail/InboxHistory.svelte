<script lang="ts">
  /**
   * Inbox › History: everything the app has told the user, newest first — the one history. It lists
   * the notification feed (`notificationStore`), whichever way an entry was first delivered (a toast,
   * the tab light, nothing at all), so a toast that faded is still here to be read and gone to.
   *
   * Folded by default: the Inbox's sections above are what needs doing, this is what happened.
   * Opening it reads it (marks every entry read); each entry keeps its "Go to" and its ×, and Clear
   * empties the feed. One fact is one row: a fact raised again under its `dedupeKey` is the same row,
   * counted (×N), never a second one.
   */
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { railClock } from '$lib/stores/rail.svelte';
  import { shortAge } from '$lib/utils/rail-nodes';
  import type { FrontendNotification } from '$lib/types';
  import NotificationSourceAction from '../NotificationSourceAction.svelte';
  import NotificationMembers from '../NotificationMembers.svelte';
  import RailIcon from './rail-icons.svelte';

  /** How many rows are drawn; the rest are counted. The feed itself keeps 200. */
  const SHOWN = 50;

  let open = $state(false);

  $effect(() => railClock.acquire());
  const now = $derived(railClock.now);

  const entries = $derived(notificationStore.notifications);
  const unread = $derived(notificationStore.unreadCount);

  // Open is read: everything listed while the section is open has been seen, including what arrives
  // while it stays open.
  $effect(() => {
    if (open && unread > 0) notificationStore.markAllRead();
  });

  const GLYPH: Record<FrontendNotification['severity'], string> = {
    success: '✓',
    error: '✗',
    warning: '⚠',
    inputRequired: '✎',
    info: 'ℹ'
  };

  function ageOf(n: FrontendNotification): string | null {
    const t = Date.parse(n.timestamp);
    return Number.isFinite(t) ? shortAge(t, now) : null;
  }
</script>

{#if entries.length > 0}
  <section aria-labelledby="inbox-sec-history" data-testid="inbox-history">
    <h3 class="sec">
      <button
        type="button"
        class="fold"
        id="inbox-sec-history"
        aria-expanded={open}
        onclick={() => { open = !open; }}
      >
        <span class="chev" class:open><RailIcon name="chev" /></span>
        <span>History</span><span class="n">{entries.length}</span>
        {#if unread > 0 && !open}<span class="unread" data-testid="inbox-history-unread">{unread} new</span>{/if}
      </button>
      <span class="line"></span>
      {#if open}
        <button
          type="button"
          class="clear"
          onclick={() => notificationStore.dismissAll()}
          data-testid="inbox-history-clear"
        >Clear</button>
      {/if}
    </h3>
    {#if open}
      <ul>
        {#each entries.slice(0, SHOWN) as n (n.id)}
          <li class="entry" data-severity={n.severity} data-testid="inbox-history-entry">
            <span class="glyph" aria-hidden="true">{GLYPH[n.severity] ?? GLYPH.info}</span>
            <span class="tx">
              <span class="l1">
                <span class="t" title={n.title}>{n.title}</span>
                {#if (n.repeatCount ?? 1) > 1}<span class="rep" title="Raised {n.repeatCount} times">×{n.repeatCount}</span>{/if}
                {#if ageOf(n)}<span class="age">{ageOf(n)}</span>{/if}
              </span>
              <span class="msg">{n.message}</span>
              <NotificationMembers notification={n} />
              <NotificationSourceAction notification={n} />
            </span>
            <button
              type="button"
              class="x"
              aria-label="Dismiss {n.title}"
              title="Dismiss"
              onclick={() => notificationStore.dismiss(n.id)}
            >×</button>
          </li>
        {/each}
      </ul>
      {#if entries.length > SHOWN}
        <div class="more">+{entries.length - SHOWN} older</div>
      {/if}
    {/if}
  </section>
{/if}

<style>
  .sec {
    display: flex;
    align-items: center;
    gap: 6px;
    margin: 0;
    padding: 8px 10px 4px;
    font-size: var(--fs-meta);
    font-weight: 600;
    color: var(--text-muted);
  }

  .sec .n {
    font-weight: 400;
    font-variant-numeric: tabular-nums;
  }

  .sec .line {
    flex: 1;
    height: 1px;
    background: var(--border);
  }

  .fold,
  .clear {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 0;
    border: 0;
    background: none;
    color: inherit;
    font: inherit;
    cursor: pointer;
  }

  .clear {
    font-weight: 400;
  }

  .fold:focus-visible,
  .clear:focus-visible,
  .x:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 2px;
    border-radius: 2px;
  }

  .chev {
    display: grid;
    transition: transform 0.1s;
  }

  .chev.open {
    transform: rotate(90deg);
  }

  .unread {
    font-weight: 400;
    color: var(--st-needs);
  }

  ul {
    list-style: none;
    margin: 0;
    padding: 0 4px;
    display: flex;
    flex-direction: column;
    gap: 2px;
  }

  .entry {
    display: flex;
    align-items: flex-start;
    gap: 6px;
    padding: 4px 6px;
    border-radius: 4px;
  }

  .glyph {
    flex: none;
    width: 16px;
    text-align: center;
    color: var(--text-muted);
  }

  .entry[data-severity='error'] .glyph { color: var(--st-failed, var(--error)); }
  .entry[data-severity='warning'] .glyph { color: var(--st-needs); }
  .entry[data-severity='success'] .glyph { color: var(--st-done, var(--success)); }

  .tx {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 2px;
  }

  .l1 {
    display: flex;
    align-items: baseline;
    gap: 6px;
  }

  .t {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .rep,
  .age,
  .msg,
  .more {
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }

  .msg {
    overflow-wrap: anywhere;
  }

  .more {
    padding: 2px 10px 6px;
  }

  .x {
    flex: none;
    padding: 0 4px;
    border: 0;
    background: none;
    color: var(--text-muted);
    font: inherit;
    cursor: pointer;
  }
</style>
