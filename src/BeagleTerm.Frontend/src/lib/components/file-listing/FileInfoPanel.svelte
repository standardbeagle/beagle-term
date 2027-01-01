<!-- Every property of one entry, with its actions spelled out. -->
<script lang="ts">
  import type { ObjectActionDef } from '$lib/types';
  import type { FileEntry } from './file-entry';
  import RowDetails from '../object-grid/RowDetails.svelte';

  interface Props {
    entry: FileEntry;
    /** The session that produced the listing. */
    sessionManagerId: string | undefined;
    actions: ObjectActionDef[];
    onAction: (action: ObjectActionDef) => void;
    indent?: string;
  }

  let { entry, sessionManagerId, actions, onAction, indent }: Props = $props();

  function formatValue(value: unknown): string {
    if (value === null || value === undefined) return '';
    if (typeof value === 'string') return value.length > 160 ? value.substring(0, 160) + '…' : value;
    if (Array.isArray(value)) return `[${value.length}]`;
    if (typeof value === 'object') return '{…}';
    return String(value);
  }
</script>

<div class="info-panel" style:--fl-indent={indent}>
  <div class="info-header">
    <span class="info-type">{entry.obj.typeName}</span>
  </div>
  {#if actions.length > 0}
    <div class="info-actions">
      {#each actions as action (action.actionType + action.label)}
        <button type="button" class="info-action-btn" onclick={() => onAction(action)} title={action.title}>
          <span class="info-action-icon" aria-hidden="true">{action.icon}</span>
          <span class="info-action-label">{action.label}</span>
        </button>
      {/each}
    </div>
  {/if}
  <RowDetails obj={entry.obj} {sessionManagerId}>
    {#snippet children(properties)}
      <div class="info-properties">
        {#each Object.entries(properties) as [key, value] (key)}
          <span class="property-key">{key}</span>
          <span class="property-value">{formatValue(value)}</span>
        {/each}
      </div>
    {/snippet}
  </RowDetails>
</div>
