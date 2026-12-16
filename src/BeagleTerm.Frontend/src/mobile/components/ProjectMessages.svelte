<script lang="ts">
  /**
   * A project's Messages on the phone: what needs the user, the project's unread notices, and what finished; posts
   * already read are behind "Earlier", as in the window (`splitMessageRows`).
   *
   * Read state is the daemon's (`readAt`), never this page's. Attention clears when the user LOOKS: while this tab is
   * the one showing, its unread notices are read on their host (`store.readNotices` → `post:read`), and every window's
   * project count and every phone's row turns read from the daemon's post:changed. A row read while it is on screen
   * stays until the user leaves this tab: reading one never takes it from under them.
   */
  import { untrack } from 'svelte';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import { splitMessageRows, unreadNotices, type InboxRow } from '../inbox-model';
  import InboxItem from './InboxItem.svelte';

  interface Props {
    store: MobileInboxStore;
    rows: InboxRow[];
    /** Whether this tab is the one showing. */
    shown: boolean;
  }

  let { store, rows, shown }: Props = $props();

  /** Notices already asked to be read, so a read waiting on its post:changed is not asked again. */
  const asked = new Set<string>();
  let error = $state<string | null>(null);
  /** Rows on screen since this tab was shown: kept in place once read. */
  let held = $state.raw<ReadonlySet<string>>(new Set());
  let showEarlier = $state(false);
  const lists = $derived(splitMessageRows(rows, held));

  $effect(() => {
    if (!shown) {
      untrack(() => {
        if (held.size) held = new Set();
        showEarlier = false;
      });
      return;
    }
    const fresh = lists.current.filter((r) => !held.has(r.key)).map((r) => r.key);
    if (fresh.length) untrack(() => { held = new Set([...held, ...fresh]); });
  });

  $effect(() => {
    if (!shown) return;
    const todo = unreadNotices(rows).filter((p) => !asked.has(`${p.hostKey}\u0000${p.id}`));
    if (todo.length === 0) return;
    for (const p of todo) asked.add(`${p.hostKey}\u0000${p.id}`);
    // An act, not a derivation: what it sends must not re-run it.
    untrack(() => {
      void store.readNotices(todo).then((refused) => {
        if (!refused) return;
        error = refused;
        // Could not read is not read: look again asks again.
        for (const p of todo) asked.delete(`${p.hostKey}\u0000${p.id}`);
      });
    });
  });
</script>

{#if error}<p class="error" role="alert">{error}</p>{/if}
{#each lists.current as row (row.key)}
  <InboxItem {store} {row} />
{:else}
  <p class="muted">{rows.length ? 'Nothing unread from this project.' : 'No messages from this project.'}</p>
{/each}
{#if lists.earlier.length}
  <button type="button" class="earlier" aria-expanded={showEarlier} onclick={() => { showEarlier = !showEarlier; }}
    data-testid="mobile-messages-earlier">{showEarlier ? 'Hide earlier' : `Earlier (${lists.earlier.length})`}</button>
  {#if showEarlier}
    {#each lists.earlier as row (row.key)}
      <InboxItem {store} {row} />
    {/each}
  {/if}
{/if}

<style>
  .earlier {
    min-height: 44px;
    border: none;
    background: none;
    color: var(--text-muted);
    font: inherit;
    text-align: left;
  }

  .muted {
    color: var(--text-muted);
  }

  .error {
    color: var(--intent-error);
  }
</style>
