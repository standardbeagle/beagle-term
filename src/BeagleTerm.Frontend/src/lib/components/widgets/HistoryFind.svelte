<script lang="ts">
  /** The find field of the rebase preview. The view owns the matches; this only asks for the next one. */
  import { onMount } from 'svelte';

  interface Props {
    query: string;
    /** Which match is chosen, from 0; -1 for none. */
    at: number;
    count: number;
    onQuery: (query: string) => void;
    onStep: (by: 1 | -1) => void;
    onClose: () => void;
  }

  let { query, at, count, onQuery, onStep, onClose }: Props = $props();
  let field: HTMLInputElement;
  onMount(() => field.focus());

  function onkeydown(event: KeyboardEvent): void {
    if (event.key === 'Escape') onClose();
    else if (event.key === 'Enter') onStep(event.shiftKey ? -1 : 1);
    else return;
    event.preventDefault();
    event.stopPropagation();
  }
</script>

<div class="find" role="search">
  <input
    type="text"
    bind:this={field}
    value={query}
    placeholder="message or hash"
    aria-label="Find a commit by message or hash"
    oninput={(e) => onQuery(e.currentTarget.value)}
    {onkeydown}
  />
  <button type="button" title="Next (Enter)" disabled={!count} onclick={() => onStep(1)}>Next</button>
  <button type="button" title="Previous (Shift+Enter)" disabled={!count} onclick={() => onStep(-1)}>Previous</button>
  <button data-panel-close type="button" title="Close (Escape)" onclick={onClose}>Close</button>
  <span role="status">{!query.trim() ? '' : !count ? 'No commit found' : at < 0 ? `${count} found` : `${at + 1} of ${count}`}</span>
</div>

<style>
  .find { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; margin-bottom: 10px; }
  input, button {
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
  }
  input { flex: 0 1 220px; min-width: 0; background: var(--surface-base); padding: 2px 6px; }
  button { background: var(--surface-raised); padding: 1px 8px; cursor: pointer; }
  button:disabled { opacity: 0.5; cursor: default; }
  input:focus-visible, button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  span { color: var(--text-muted); }
</style>
