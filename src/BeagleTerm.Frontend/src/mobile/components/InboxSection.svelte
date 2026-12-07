<script lang="ts">
  /** One section of the phone's inbox: a heading with its count, then its rows (or a line saying it is empty). */
  import { dismissible, type InboxRow, type InboxSection } from '../inbox-model';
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
    /** Offers "Clear all" for the section's clearable rows (Done). */
    clearable?: boolean;
  }

  let { store, id, title, rows, empty, focusKey = null, clearable = false }: Props = $props();

  /** What "Clear all" clears: this section's rows that can be cleared on their host. */
  const clearRows = $derived(clearable ? rows.filter(dismissible) : []);
  let clearing = $state(false);
  let clearError = $state<string | null>(null);

  async function clearAll(): Promise<void> {
    if (clearing) return;
    clearing = true;
    clearError = null;
    try {
      clearError = await store.clearAll(clearRows);
    } finally {
      clearing = false;
    }
  }
</script>

<section class="section" data-testid="mobile-section-{id}" data-section={id} aria-labelledby="mobile-h-{id}">
  <h2 id="mobile-h-{id}">
    {title}
    {#if rows.length}<span class="count" data-section={id}>{rows.length}</span>{/if}
    {#if clearRows.length}
      <button type="button" class="clear" disabled={clearing} onclick={() => void clearAll()}
        data-testid="mobile-clear-all" data-section={id}>Clear all</button>
    {/if}
  </h2>
  {#if clearError}<p class="error" role="alert">{clearError}</p>{/if}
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

  .clear {
    margin-left: auto;
    min-height: 44px;
    padding: 0 12px;
    border: none;
    border-radius: 10px;
    background: transparent;
    color: var(--accent);
    font: inherit;
    font-size: 14px;
    font-weight: 600;
    letter-spacing: 0;
    text-transform: none;
    touch-action: manipulation;
  }

  .clear:disabled {
    opacity: 0.5;
  }

  .error {
    font-size: 14px;
    color: var(--intent-error);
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
