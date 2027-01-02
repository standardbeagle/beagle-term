<script lang="ts">
  /** A save that cannot simply go ahead, and what the user can do about it. None is taken on their behalf. */
  import { conflictMessage, type EditorConflict } from '$lib/utils/editor-file';

  interface Props {
    conflict: EditorConflict;
    comparing: boolean;
    isSaving: boolean;
    isLoading: boolean;
    targetPath: string;
    onCompare: () => void;
    onReload: () => void;
    onSaveAs: () => void;
    onOverwrite: () => void;
    /** Given when the editor answers a Program Edit round. */
    onEndRound?: () => void;
  }

  let { conflict, comparing, isSaving, isLoading, targetPath, onCompare, onReload, onSaveAs, onOverwrite, onEndRound }: Props = $props();
</script>

<div class="editor-conflict" role="alert" data-reason={conflict.reason}>
  <span class="conflict-message">{conflictMessage(conflict)}</span>
  <div class="conflict-actions">
    <button type="button" class="conflict-btn conflict-compare" onclick={onCompare} disabled={isSaving || isLoading}>
      {comparing ? 'Hide comparison' : 'Compare'}
    </button>
    <button type="button" class="conflict-btn conflict-reload" onclick={onReload} disabled={isSaving || isLoading || conflict.reason === 'deleted'}
      title="Discard your changes and load the file as it is on disk now">
      Discard mine &amp; reload
    </button>
    <button type="button" class="conflict-btn conflict-save-as" onclick={onSaveAs} disabled={isSaving}>
      Save as…
    </button>
    {#if onEndRound}
      <button type="button" class="conflict-btn conflict-end-round" data-testid="editor-conflict-end-round" onclick={onEndRound}
        disabled={isSaving} title="Tell the program the file changed underneath and you did not overwrite it. Your draft stays here.">
        Cancel the edit, keep my draft
      </button>
    {/if}
    <button type="button" class="conflict-btn conflict-overwrite" onclick={onOverwrite} disabled={isSaving || isLoading}
      title="Replace what is on disk with your changes">
      {#if conflict.reason === 'deleted'}
        Recreate file
      {:else if conflict.reason === 'unverified'}
        Save to {targetPath}
      {:else}
        Overwrite with mine
      {/if}
    </button>
  </div>
</div>

<style>
  .editor-conflict {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-yellow) 18%, var(--bg-secondary));
    border-bottom: 1px solid var(--accent-yellow);
  }

  .conflict-message {
    flex: 1 1 280px;
    color: var(--fg-primary);
    font-size: 0.9em;
  }

  .conflict-actions {
    display: flex;
    flex-wrap: wrap;
    gap: var(--spacing-xs);
  }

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

  .conflict-overwrite {
    border-color: var(--accent-red);
  }
</style>
