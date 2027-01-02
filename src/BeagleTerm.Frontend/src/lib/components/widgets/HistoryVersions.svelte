<script lang="ts">
  /** Every version of the draft, and the way back to any of them. */
  import type { DraftEditor } from './history-draft.svelte';

  let { draft, connected }: { draft: DraftEditor; connected: boolean } = $props();

</script>

<div class="versions" role="group" aria-label="Versions of this draft">
  <button type="button" title="Undo (Ctrl+Z)" disabled={!connected || draft.at === 0} onclick={() => draft.go(-1)}>Undo</button>
  <button type="button" title="Redo (Ctrl+Shift+Z)" disabled={!connected || draft.at === draft.names.length} onclick={() => draft.go(1)}>Redo</button>
  <ol>
    {#each ['As it is now', ...draft.names] as name, i}
      <li>
        <button
          type="button"
          class="version"
          class:undone={i > draft.at}
          aria-current={i === draft.at ? 'step' : undefined}
          title={name}
          disabled={!connected}
          onclick={() => draft.goTo(i)}
        >{name}</button>
      </li>
    {/each}
  </ol>
</div>

<style>
  .versions button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .versions { display: flex; align-items: center; gap: 6px; margin-bottom: 10px; }
  .versions ol { display: flex; gap: 4px; min-width: 0; margin: 0; padding: 2px; overflow-x: auto; list-style: none; }
  .versions .version { max-width: 220px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .versions .version[aria-current] { background: var(--surface-selected); border-color: var(--intent-info); }
  .versions .undone { color: var(--text-muted); border-style: dashed; }
</style>
