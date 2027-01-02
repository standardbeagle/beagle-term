<script lang="ts">
  /** The field a cell turns into while it is edited: a list for a fixed set of values, else text. */
  import type { CellEdit, CellEdits } from './cell-edits.svelte';

  interface Props {
    edit: CellEdit;
    edits: CellEdits;
    label: string;
  }

  let { edit, edits, label }: Props = $props();
</script>

{#if edit.cell.kind === 'enum' || edit.cell.kind === 'bool'}
  <!-- svelte-ignore a11y_autofocus -->
  <select
    class="cell-editor"
    aria-label={`New ${label}`}
    autofocus
    value={edit.value}
    onchange={(e) => { edits.setValue(edit, (e.currentTarget as HTMLSelectElement).value); }}
    onkeydown={edits.editKeydown}
    onblur={() => { if (edits.editing === edit) void edits.commitEdit(); }}
  >
    {#each (edit.cell.kind === 'bool' ? ['true', 'false'] : (edit.cell.values ?? [])) as choice (choice)}
      <option value={choice}>{choice}</option>
    {/each}
  </select>
{:else}
  <!-- svelte-ignore a11y_autofocus -->
  <input
    class="cell-editor"
    aria-label={`New ${label}`}
    autofocus
    value={edit.value}
    oninput={(e) => { edits.setValue(edit, (e.currentTarget as HTMLInputElement).value); }}
    onkeydown={edits.editKeydown}
    onblur={() => { edits.dropEdit(); }}
  />
{/if}

<style>
  .cell-editor {
    width: 100%;
    background: var(--bg-primary);
    color: var(--fg-primary);
    border: 1px solid var(--accent-blue);
    border-radius: 2px;
    font: inherit;
  }
</style>
