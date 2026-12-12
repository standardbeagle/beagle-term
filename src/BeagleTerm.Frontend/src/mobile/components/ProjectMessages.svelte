<script lang="ts">
  /**
   * A project's Messages on the phone: what needs the user, the project's notices (read and unread, as the desktop's
   * project queue lists them), and what is done.
   *
   * Read state is the daemon's (`readAt`), never this page's. Attention clears when the user LOOKS: while this tab is
   * the one showing, its unread notices are read on their host (`store.readNotices` → `post:read`), and every window's
   * project count and every phone's row turns read from the daemon's post:changed — this row included.
   */
  import { untrack } from 'svelte';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import { unreadNotices, type InboxRow } from '../inbox-model';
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
{#each rows as row (row.key)}
  <InboxItem {store} {row} />
{:else}
  <p class="muted">No messages from this project.</p>
{/each}

<style>
  .muted {
    color: var(--text-muted);
  }

  .error {
    color: var(--intent-error, var(--error));
  }
</style>
