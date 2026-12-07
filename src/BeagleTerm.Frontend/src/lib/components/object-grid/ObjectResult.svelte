<script lang="ts">
  /**
   * One result of objects with its view switch: Grid (the two-way ObjectTable), Styled (the user's Strata
   * stylesheet) or Text (plain aligned columns). It opens in the type's chosen view, else the default
   * (Settings → Object styles); a switch here is remembered for this result.
   */
  import type { ObjectData } from '$lib/types';
  import ObjectTable from '../ObjectTable.svelte';
  import StyledResult from './StyledResult.svelte';
  import { defaultObjectView, objectTypeViews, type ObjectView } from '$lib/stores/object-preferences.svelte';
  import { OBJECT_VIEWS, initialView, parseTypeViews, pickedView, plainTextTable, rememberView } from './styled-view';

  interface Props {
    objects: ObjectData[];
    sessionManagerId?: string;
    viewKey?: string;
  }

  let { objects, sessionManagerId, viewKey }: Props = $props();

  const columns = $derived(objects[0]?.columns ?? []);
  const switchable = $derived(objects.length > 0 && columns.length > 0);
  let picked = $state<ObjectView | undefined>(pickedView(viewKey));
  const view = $derived<ObjectView>(
    switchable ? initialView(objects, parseTypeViews(objectTypeViews.value), defaultObjectView.value, picked) : 'grid'
  );

  function choose(next: ObjectView) {
    picked = next;
    rememberView(viewKey, next);
  }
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
    font-size: 11px; padding: 0 6px; cursor: pointer;
  }
  .view-switch button.active { border-color: var(--border-color, #444); color: var(--text-primary, #ddd); }
  .plain-result { font-family: var(--font-mono, monospace); font-size: 12px; margin: 0; white-space: pre; overflow-x: auto; user-select: text; }
</style>
