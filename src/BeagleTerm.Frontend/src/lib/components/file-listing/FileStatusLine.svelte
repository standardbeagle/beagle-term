<!--
  A file manager's status line: the selected entry's metadata and what you can do with it, so the
  compact modes stay compact without hiding anything.
-->
<script lang="ts">
  import type { ObjectActionDef } from '$lib/types';
  import type { ObjectRowActions } from '../object-row-actions.svelte';
  import { actionLabel, type FileEntry } from './file-entry';
  import { fileName, fileSize, fileDate, filePerms } from './FileSnippets.svelte';
  import FileTransferStatus from './FileTransferStatus.svelte';

  interface Props {
    entry: FileEntry | null;
    rowActions: ObjectRowActions;
    actions: ObjectActionDef[];
    /** Shown when nothing is selected. */
    hint: string;
  }

  let { entry, rowActions, actions, hint }: Props = $props();
</script>

<div class="fl-status" aria-live="polite">
  {#if entry}
    {@render fileName(entry)}
    {#if !entry.isDir}<span>{@render fileSize(entry)}</span>{/if}
    <span>{@render fileDate(entry)}</span>
    {@render filePerms(entry)}
    {#if entry.owner}<span class="owner">{entry.owner}</span>{/if}
    {#if actions.length}
      <span class="fl-actions">
        {#each actions as action (action.actionType + action.label)}
          <button type="button" class="action-btn" title={action.title}
            onclick={() => rowActions.dispatch(action, entry.obj)}>{actionLabel(action)}</button>
        {/each}
      </span>
    {/if}
  {:else}
    <span class="sz-none">{hint}</span>
  {/if}
</div>
{#if entry && rowActions.rowTransfers.size > 0 && rowActions.rowTransfers.has(entry.fullPath)}
  <div style:--fl-indent="6px">
    <FileTransferStatus transfer={rowActions.transferFor(entry.obj)} pending={rowActions.isTransferPending(entry.obj)} />
  </div>
{/if}
