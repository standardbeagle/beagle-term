<script lang="ts">
  /**
   * A cell edit, before it runs: the EXACT command the daemon built for it (ObjectEditMap), and Run / Cancel.
   * Run sends that text through `sm:exec`, unchanged, so what the user approved is what runs and what the
   * history records.
   */
  interface Props {
    command: string;
    running?: boolean;
    error?: string | null;
    onRun: () => void;
    onCancel: () => void;
  }

  let { command, running = false, error = null, onRun, onCancel }: Props = $props();
</script>

<div class="edit-confirm" role="dialog" aria-label="Confirm edit" data-testid="edit-confirm">
  <div class="edit-confirm-title">Run this command to make the change?</div>
  <pre class="edit-confirm-command" data-testid="edit-confirm-command">{command}</pre>
  {#if error}
    <div class="edit-confirm-error" role="alert">{error}</div>
  {/if}
  <div class="edit-confirm-actions">
    <button type="button" class="primary" disabled={running} onclick={onRun}>Run</button>
    <button type="button" onclick={onCancel}>Cancel</button>
  </div>
</div>

<style>
  .edit-confirm {
    margin: var(--spacing-xs) var(--spacing-sm);
    padding: var(--spacing-sm);
    border: 1px solid var(--accent-blue);
    border-radius: 4px;
    background: var(--bg-secondary);
  }
  .edit-confirm-title {
    font-size: var(--font-size-sm, 0.85em);
    color: var(--fg-secondary);
    margin-bottom: 4px;
  }
  .edit-confirm-command {
    margin: 0 0 var(--spacing-xs);
    padding: 4px 6px;
    background: var(--bg-primary);
    border-radius: 3px;
    font-family: var(--font-mono);
    white-space: pre-wrap;
    word-break: break-all;
  }
  .edit-confirm-error {
    color: var(--intent-error);
    margin-bottom: 4px;
  }
  .edit-confirm-actions {
    display: flex;
    gap: var(--spacing-sm);
  }
  .edit-confirm-actions button {
    padding: 2px 10px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    background: transparent;
    color: var(--fg-primary);
    cursor: pointer;
    font: inherit;
  }
  .edit-confirm-actions button.primary {
    background: var(--accent-blue);
    color: var(--bg-primary);
    border-color: var(--accent-blue);
  }
</style>
