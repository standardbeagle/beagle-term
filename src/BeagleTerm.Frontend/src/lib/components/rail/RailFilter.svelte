<script lang="ts">
  /**
   * The filter field (spec v11 §5.2): it takes the pinned button's place while open, under the
   * header, and adds no row to the list.
   *
   * Rule 2 (§5.1): editing is native. Only the keys that leave the field are the rail's — `Esc`
   * clears, then leaves; `Enter` opens the first result (`Ctrl+Enter` opens it and stays); `↓`
   * goes into the list. `/` types a slash, `Ctrl+Z` undoes typing, `Ctrl+←/→` move by word.
   * `Ctrl+W` does nothing here: App's router swallows it because the field is inside the rail
   * (`RAIL_KEYS_ATTR`), so it can never close the active desktop from a text field.
   *
   * What is typed lives in `railStore`, not the input (no-dom-state). The value is bound through a
   * getter/setter so the input is only written when the store differs from it: a programmatic
   * write of the same text would empty the field's own undo history.
   */
  import { railStore } from '$lib/stores/rail.svelte';
  import { RAIL_KEYS_ATTR } from '$lib/utils/rail-keys';
  import RailIcon from './rail-icons.svelte';

  interface Props {
    /** The id of the list the field filters. */
    controls: string;
    /** `Enter` (go) / `Ctrl+Enter` (stay): open the first result. */
    onOpenFirst: (go: boolean) => void;
    /** `↓`: into the list. */
    onDown: () => void;
    /** `Esc` on an empty field: the field closes and focus goes back where it came from. */
    onLeave: () => void;
  }

  let { controls, onOpenFirst, onDown, onLeave }: Props = $props();

  let rootEl: HTMLDivElement | undefined = $state();
  let inputEl: HTMLInputElement | undefined = $state();

  export function focus(select = false) {
    inputEl?.focus();
    if (select) inputEl?.select();
  }

  export function hasFocus(): boolean {
    return !!inputEl && document.activeElement === inputEl;
  }

  function onKeydown(e: KeyboardEvent) {
    if (e.isComposing) return;
    const mods = e.ctrlKey || e.altKey || e.metaKey || e.shiftKey;
    if (e.key === 'Escape' && !mods) {
      e.preventDefault();
      e.stopPropagation();
      if (railStore.filterQuery !== '') railStore.setFilterQuery('');
      else onLeave();
    } else if (e.key === 'Enter' && !e.altKey && !e.metaKey && !e.shiftKey) {
      e.preventDefault();
      e.stopPropagation();
      onOpenFirst(!e.ctrlKey);
    } else if (e.key === 'ArrowDown' && !mods) {
      e.preventDefault();
      e.stopPropagation();
      onDown();
    }
  }

  // An empty field the user has left is put away, and the button comes back. A field with a
  // query stays: the results are what the user is looking at.
  function onFocusOut(e: FocusEvent) {
    const to = e.relatedTarget as Node | null;
    if (to && rootEl?.contains(to)) return;
    if (railStore.filterQuery.trim() === '') railStore.closeFilter();
  }
</script>

<div class="filter" bind:this={rootEl} {...{ [RAIL_KEYS_ATTR]: '' }} data-testid="rail-filter">
  <RailIcon name="search" />
  <input
    bind:this={inputEl}
    bind:value={() => railStore.filterQuery, (v) => railStore.setFilterQuery(v)}
    type="text"
    role="searchbox"
    aria-label="Filter this list"
    aria-controls={controls}
    placeholder="Filter"
    autocomplete="off"
    spellcheck="false"
    data-testid="rail-filter-input"
    onkeydown={onKeydown}
    onfocusout={onFocusOut}
  />
  <kbd aria-hidden="true">Esc</kbd>
</div>

<style>
  .filter {
    flex: none;
    display: flex;
    align-items: center;
    gap: 6px;
    height: 26px;
    margin: 0 8px 6px;
    padding: 0 8px;
    border-radius: 4px;
    border: 1px solid var(--focus-ring);
    background: var(--surface-base);
    color: var(--text-muted);
    font-size: var(--fs-meta);
  }

  input {
    flex: 1;
    min-width: 0;
    height: 100%;
    padding: 0;
    border: none;
    outline: none;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
  }

  input::placeholder {
    color: var(--text-subtle);
  }

  kbd {
    flex: none;
    font: inherit;
    color: var(--text-subtle);
  }
</style>
