<script lang="ts">
  /** One section of the phone's inbox: a heading with its count, then its rows (or a line saying it is empty). */
  import type { InboxRow, InboxSection } from '../inbox-model';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import InboxItem from './InboxItem.svelte';

  interface Props {
    store: MobileInboxStore;
    id: InboxSection;
    title: string;
    rows: InboxRow[];
    empty?: string;
    /** The row a tapped notification points at, if it is in this section. */
    focusKey?: string | null;
  }

  let { store, id, title, rows, empty, focusKey = null }: Props = $props();
</script>

<section class="section" data-testid="mobile-section-{id}" data-section={id} aria-labelledby="mobile-h-{id}">
  <h2 id="mobile-h-{id}">
    {title}
    {#if rows.length}<span class="count" data-section={id}>{rows.length}</span>{/if}
  </h2>
  {#if rows.length}
    <ul class="rows">
      {#each rows as row (row.key)}
        <li><InboxItem {store} {row} focused={row.key === focusKey} /></li>
      {/each}
    </ul>
  {:else if empty}
    <p class="empty">{empty}</p>
  {/if}
</section>

<style>
  .section {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  h2 {
    display: flex;
    align-items: center;
    gap: 8px;
    font-size: 13px;
    font-weight: 650;
    letter-spacing: 0.04em;
    text-transform: uppercase;
    color: var(--text-muted);
    padding: 0 4px;
  }

  .count {
    min-width: 20px;
    height: 20px;
    padding: 0 6px;
    border-radius: 10px;
    background: var(--surface-overlay);
    color: var(--text-primary);
    font-size: 12px;
    line-height: 20px;
    text-align: center;
    letter-spacing: 0;
  }

  .count[data-section='needs'] {
    background: var(--accent-orange, var(--intent-warning));
    color: var(--on-attention);
  }

  .rows {
    list-style: none;
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  .empty {
    padding: 14px 12px;
    border-radius: 12px;
    border: 1px dashed var(--border);
    color: var(--text-muted);
    font-size: 15px;
  }
</style>
