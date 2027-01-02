<script lang="ts">
  let { path, encodingLabel }: { path: string; encodingLabel: string | null } = $props();
</script>

<div class="editor-footer">
  <span class="file-path-full" title={path}>{path}</span>
  {#if encodingLabel}
    <span class="encoding-indicator" title="Saved back in the encoding and line endings it was read with">{encodingLabel}</span>
  {/if}
  <span class="keyboard-hints">
    <kbd>Ctrl+S</kbd> Save
    <kbd>Ctrl+Z</kbd> Undo
    <kbd>Ctrl+F</kbd> Find
  </span>
</div>

<style>
  .editor-footer {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 2px var(--spacing-sm);
    background-color: var(--bg-tertiary);
    border-top: 1px solid var(--border-color);
    font-size: 0.75em;
    color: var(--fg-muted);
    flex-shrink: 0;
  }

  .file-path-full {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    min-width: 0;
  }

  .keyboard-hints {
    display: flex;
    gap: var(--spacing-sm);
    flex-shrink: 0;
  }

  .keyboard-hints kbd {
    padding: 1px 4px;
    background-color: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    font-size: 0.9em;
  }

  .encoding-indicator {
    flex-shrink: 0;
    margin: 0 var(--spacing-sm);
    white-space: nowrap;
  }
</style>
