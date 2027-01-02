<script lang="ts">
  /** The panel under a row: its type, its actions by name and its properties. */
  import type { ObjectData } from '$lib/types';
  import type { ObjectRowActions } from '../object-row-actions.svelte';
  import { detailValue } from './grid-view';
  import RowDetails from './RowDetails.svelte';

  interface Props {
    obj: ObjectData;
    actions: ReturnType<ObjectRowActions['actionsFor']>;
    rowActions: ObjectRowActions;
    /** How far in the row is, in pixels. */
    indent: number;
  }

  let { obj, actions, rowActions, indent }: Props = $props();
</script>

<div class="info-panel" style="margin-left: {indent}px">
  <div class="info-header">
    <span class="info-type">{obj.typeName}</span>
  </div>
  {#if actions.length > 0}
    <div class="info-actions">
      {#each actions as action}
        <button
          type="button"
          class="info-action-btn"
          onclick={() => rowActions.dispatch(action, obj)}
          title={action.title}
        >
          <span class="info-action-icon">{action.icon}</span>
          <span class="info-action-label">{action.label}</span>
        </button>
      {/each}
    </div>
  {/if}
  <RowDetails {obj} sessionManagerId={rowActions.producingSessionManagerId()}>
    {#snippet children(properties)}
      <div class="info-properties">
        {#each Object.entries(properties) as [key, value]}
          <div class="property-row">
            <span class="property-key">{key}</span>
            <span class="property-value">{detailValue(value)}</span>
          </div>
        {/each}
      </div>
    {/snippet}
  </RowDetails>
</div>

<style>
  .info-panel {
    grid-column: 1 / -1;
    background-color: var(--bg-secondary);
    border-left: 2px solid var(--accent-blue);
    padding: var(--spacing-sm);
    margin: var(--spacing-xs) 0;
  }

  .info-header {
    margin-bottom: var(--spacing-xs);
    padding-bottom: var(--spacing-xs);
    border-bottom: 1px solid var(--border-color);
  }

  .info-type {
    font-size: 0.85em;
    color: var(--fg-secondary);
    font-style: italic;
  }

  .info-actions {
    display: flex;
    flex-wrap: wrap;
    gap: var(--spacing-xs);
    margin-bottom: var(--spacing-sm);
    padding-bottom: var(--spacing-sm);
    border-bottom: 1px solid var(--border-color);
  }

  .info-action-btn {
    display: inline-flex;
    align-items: center;
    gap: var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-primary);
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    transition: all 0.15s;
  }

  .info-action-btn:hover {
    background: var(--bg-hover);
    border-color: var(--accent-blue);
  }

  .info-action-icon {
    font-size: 1em;
  }

  .info-action-label {
    color: var(--fg-secondary);
  }

  .info-action-btn:hover .info-action-label {
    color: var(--fg-primary);
  }

  .info-properties {
    display: grid;
    grid-template-columns: auto 1fr;
    gap: 2px var(--spacing-md);
    font-size: 0.9em;
  }

  .property-row {
    display: contents;
  }

  .property-key {
    color: var(--accent-cyan);
    white-space: nowrap;
  }

  .property-value {
    color: var(--fg-primary);
    word-break: break-word;
  }
</style>
