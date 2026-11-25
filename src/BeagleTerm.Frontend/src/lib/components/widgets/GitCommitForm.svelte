<script lang="ts">
  interface Props {
    stagedCount: number;
    committing: boolean;
    /** True while the hosting panel is frozen: the repository must not be written to. */
    disabled?: boolean;
    /**
     * Commit with this message. Resolves true when the commit landed: only then is the message
     * cleared, so a refused or timed-out commit gives the user their text back to retry.
     */
    onCommit: (message: string) => boolean | void | Promise<boolean | void>;
  }

  let { stagedCount, committing, disabled = false, onCommit }: Props = $props();

  let commitMessage = $state('');

  async function handleCommit() {
    const message = commitMessage.trim();
    // The same conditions that disable the button: Enter in the textarea used to bypass them and
    // send a commit with nothing staged.
    if (!message || committing || disabled || stagedCount === 0) return;
    const landed = await onCommit(message);
    // Cleared unless the caller said it failed — and only if the user has not started typing a
    // different message meanwhile.
    if (landed !== false && commitMessage.trim() === message) commitMessage = '';
  }

  function handleKeydown(event: KeyboardEvent) {
    if (event.key === 'Enter' && !event.shiftKey) {
      event.preventDefault();
      void handleCommit();
    }
  }
</script>

<div class="commit-area">
  <div class="commit-form">
    <textarea
      class="commit-input"
      bind:value={commitMessage}
      placeholder="Commit message..."
      aria-label="Commit message"
      rows="2"
      onkeydown={handleKeydown}
      disabled={committing || disabled}
    ></textarea>
    <button
      type="button"
      class="commit-btn"
      onclick={handleCommit}
      disabled={!commitMessage.trim() || committing || disabled || stagedCount === 0}
    >
      {committing ? '...' : 'Commit'}
    </button>
  </div>
</div>

<style>
  .commit-area {
    padding: 8px 12px;
    border-bottom: 1px solid var(--border-color);
  }

  .commit-form {
    display: flex;
    gap: 6px;
  }

  .commit-input {
    flex: 1;
    padding: 4px 8px;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: 0.9em;
    resize: vertical;
    min-height: 32px;
  }

  .commit-input:focus {
    outline: none;
    border-color: var(--accent);
  }

  .commit-input:disabled {
    opacity: 0.5;
  }

  .commit-btn {
    align-self: flex-end;
    padding: 4px 12px;
    background-color: var(--intent-success);
    border: none;
    border-radius: 4px;
    color: white;
    font-size: 0.85em;
    font-family: var(--font-mono);
    cursor: pointer;
    font-weight: 500;
    white-space: nowrap;
  }

  .commit-btn:hover:not(:disabled) {
    opacity: 0.9;
  }

  .commit-btn:disabled {
    opacity: 0.4;
    cursor: not-allowed;
  }
</style>
