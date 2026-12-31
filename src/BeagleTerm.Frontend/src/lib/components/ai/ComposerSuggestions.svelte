<!--
  What the message box offers while the user types, and the keys that choose from it: arrows move, Tab and Enter take,
  Escape dismisses. What is offered, and what taking it does to the text, is the composer's.
-->
<script lang="ts" module>
  export interface Suggestion {
    /** Shown first. */
    label: string;
    hint?: string;
    description?: string;
    /** What the typed text becomes when it is taken. */
    text: string;
  }
</script>

<script lang="ts">
  interface Props {
    /** The list's name for a screen reader. */
    name: string;
    items: Suggestion[];
    /** Said in place of the items, or below them: why there are none, or not all. */
    note?: string | null;
    /** The text the items complete. */
    typed: string;
    onTake: (item: Suggestion) => void;
    onDismiss: () => void;
  }

  let { name, items, note = null, typed, onTake, onDismiss }: Props = $props();

  let index = $state(0);
  $effect(() => { void typed; index = 0; });

  /** Returns true when the list consumed the key. */
  export function handleKey(e: KeyboardEvent): boolean {
    if (items.length === 0) {
      if (!note || e.key !== 'Escape') return false;
      e.preventDefault(); e.stopPropagation(); onDismiss(); return true;
    }
    switch (e.key) {
      case 'ArrowDown':
        e.preventDefault(); index = (index + 1) % items.length; return true;
      case 'ArrowUp':
        e.preventDefault(); index = (index - 1 + items.length) % items.length; return true;
      case 'Tab':
      case 'Enter':
        // Typed in full, with nothing left to add: Enter sends it, as it sends any message.
        if (e.key === 'Enter' && items[index].text === typed) return false;
        e.preventDefault(); onTake(items[index]); return true;
      case 'Escape':
        e.preventDefault(); e.stopPropagation(); onDismiss(); return true;
      default:
        return false;
    }
  }
</script>

{#if items.length > 0}
  <div class="slash-popover" role="listbox" aria-label={name}>
    {#each items as item, i (i)}
      <button
        type="button"
        class="slash-item"
        role="option"
        aria-selected={i === index}
        data-highlighted={i === index}
        onmouseenter={() => (index = i)}
        onmousedown={(e) => { e.preventDefault(); onTake(item); }}
      >
        <span class="slash-name">{item.label}</span>
        {#if item.hint}<span class="slash-hint">{item.hint}</span>{/if}
        {#if item.description}<span class="slash-desc">{item.description}</span>{/if}
      </button>
    {/each}
  </div>
{/if}
{#if note}<div class="note" role="status">{note}</div>{/if}

<style>
  .slash-popover {
    margin: 0 0.5rem;
    max-height: 14rem;
    overflow-y: auto;
    background: var(--surface-base, #181818);
    border: 1px solid var(--border, #3a3a3a);
    border-radius: 6px;
    padding: 0.2rem;
  }
  .note { margin: 0.2rem 0.7rem; color: var(--text-muted); font-size: 0.75rem; }
  .slash-item {
    display: grid;
    grid-template-columns: auto auto 1fr;
    gap: 0.5rem;
    align-items: baseline;
    width: 100%;
    font: inherit;
    font-size: 0.78rem;
    text-align: left;
    background: none;
    border: 0;
    color: var(--text-primary, #ddd);
    padding: 0.25rem 0.5rem;
    border-radius: 4px;
    cursor: pointer;
  }
  .slash-item[data-highlighted='true'] { background: var(--surface-selected, #2a3f5f); }
  .slash-name { min-width: 0; overflow: hidden; font-weight: 600; text-overflow: ellipsis; white-space: nowrap; }
  .slash-hint { color: var(--text-muted); font-style: italic; }
  .slash-desc {
    color: var(--text-muted);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
</style>
