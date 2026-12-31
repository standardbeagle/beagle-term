<script lang="ts">
  /**
   * One result of objects with its view switch: Grid (the two-way ObjectTable), Styled (the user's Strata
   * stylesheet) or Text (plain aligned columns). It opens in the type's chosen view, else the default
   * (Settings → Object styles); a switch here is remembered for this result.
   */
  import { untrack } from 'svelte';
  import type { ObjectData } from '$lib/types';
  import ObjectTable from '../ObjectTable.svelte';
  import StyledResult from './StyledResult.svelte';
  import { defaultObjectView, objectTypeViews, type ObjectView } from '$lib/stores/object-preferences.svelte';
  import { tableColumns } from './grid-view';
  import { OBJECT_VIEWS, initialView, parseTypeViews, pickedView, plainTextTable, rememberView } from './styled-view';

  interface Props {
    objects: ObjectData[];
    sessionManagerId?: string;
    viewKey?: string;
    /** Bumped by the block's Grid action: switch to the grid (and remember it for this result). */
    gridRequest?: number;
  }

  let { objects, sessionManagerId, viewKey, gridRequest = 0 }: Props = $props();

  const columns = $derived(tableColumns(objects));
  const switchable = $derived(objects.length > 0 && columns.length > 0);
  let picked = $state<ObjectView | undefined>(pickedView(viewKey));
  const view = $derived<ObjectView>(
    switchable ? initialView(objects, parseTypeViews(objectTypeViews.value), defaultObjectView.value, picked) : 'grid'
  );

  function choose(next: ObjectView) {
    picked = next;
    rememberView(viewKey, next);
  }

  // Only a CHANGE asks for the grid: the value a result mounts with is not a request.
  let seenGridRequest = untrack(() => gridRequest);
  $effect(() => {
    if (gridRequest !== seenGridRequest) {
      seenGridRequest = gridRequest;
      untrack(() => { if (view !== 'grid') choose('grid'); });
    }
  });
</script>

{#if switchable}
  <div class="view-switch" role="radiogroup" aria-label="Show this result as" data-testid="view-switch">
    {#each OBJECT_VIEWS as v (v.value)}
      <button type="button" role="radio" aria-checked={view === v.value} class:active={view === v.value}
        title={v.title} onclick={() => choose(v.value)}>{v.label}</button>
    {/each}
  </div>
{/if}
{#if view === 'styled'}
  <StyledResult {objects} {columns} {sessionManagerId} />
{:else if view === 'text'}
  <pre class="plain-result" data-testid="plain-result">{plainTextTable(objects, columns)}</pre>
{:else}
  <ObjectTable {objects} {sessionManagerId} {viewKey} />
{/if}

<style>
  .view-switch { display: flex; gap: 2px; justify-content: flex-end; margin: 2px 0; }
  .view-switch button {
    background: none; border: 1px solid transparent; border-radius: 3px; color: var(--text-muted, #999);
    font-size: calc(11 * var(--px)); padding: 0 6px; cursor: pointer;
  }
  .view-switch button.active { border-color: var(--border-color, #444); color: var(--text-primary, #ddd); }
  .plain-result { font-family: var(--font-mono, monospace); font-size: calc(12 * var(--px)); margin: 0; white-space: pre; overflow-x: auto; user-select: text; }
</style>
