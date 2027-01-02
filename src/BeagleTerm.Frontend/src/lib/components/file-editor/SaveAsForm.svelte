<script lang="ts">
  interface Props {
    path: string;
    error: string | null;
    isSaving: boolean;
    isLoading: boolean;
    onSave: () => void;
    onCancel: () => void;
    onEscape: () => void;
  }

  let { path = $bindable(), error, isSaving, isLoading, onSave, onCancel, onEscape }: Props = $props();
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<form class="save-as-form" onsubmit={(e) => { e.preventDefault(); onSave(); }}
  onkeydown={(e) => { if (e.key === 'Escape') { e.stopPropagation(); onEscape(); } }}>
  <label class="save-as-label" for="file-editor-save-as">Save a new file at</label>
  <input id="file-editor-save-as" class="save-as-input" type="text" bind:value={path} spellcheck="false" />
  <button type="submit" class="conflict-btn save-as-confirm" disabled={isSaving || isLoading || !path.trim()}>Save</button>
  <button type="button" class="conflict-btn save-as-cancel" onclick={onCancel}>Cancel</button>
  {#if error}
    <span class="save-as-error">{error}</span>
  {/if}
</form>

<style>
  .save-as-form {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: var(--bg-secondary);
    border-bottom: 1px solid var(--border-color);
    font-size: 0.85em;
  }

  .save-as-input {
    flex: 1 1 240px;
    min-width: 0;
    padding: 2px 6px;
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-primary);
    font-family: var(--font-mono);
  }

  .save-as-error {
    flex-basis: 100%;
    color: var(--accent-red);
  }

  /* As the conflict bar's (ConflictBar.svelte). */
  .conflict-btn {
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: 0.85em;
    cursor: pointer;
  }

  .conflict-btn:hover:not(:disabled) {
    background: var(--bg-hover);
  }

  .conflict-btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }
</style>
