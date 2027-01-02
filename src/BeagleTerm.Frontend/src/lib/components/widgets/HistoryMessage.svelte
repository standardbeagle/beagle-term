<script lang="ts">
  /** The field for a new message of a commit. */
  import type { createMessageEditor } from './history-message.svelte';

  let { message, subject, disabled }: { message: ReturnType<typeof createMessageEditor>; subject: string; disabled: boolean } = $props();

  const fieldId = `history-message-${crypto.randomUUID()}`;
</script>

<form class="detail" onsubmit={(e) => { e.preventDefault(); message.saveMessage(); }}>
  <label for={fieldId}>Message of {subject}</label>
  <textarea
    id={fieldId}
    bind:this={message.field}
    bind:value={message.written}
    rows="6"
    maxlength="65536"
    spellcheck="true"
    onkeydown={message.onMessageKeydown}
  ></textarea>
  <div class="actions">
    <button type="submit" title="Save message (Ctrl+Enter)" disabled={disabled || !message.written.trim()}>Save message</button>
    <button type="button" title="Cancel (Escape)" onclick={message.stopWriting}>Cancel</button>
  </div>
</form>

<style>
  textarea {
    box-sizing: border-box;
    width: 100%;
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    font-family: var(--font-mono);
    padding: 4px 6px;
    resize: vertical;
  }
  .actions button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible,
  textarea:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .actions { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  .actions { margin-top: 4px; }
  .detail { display: grid; gap: 2px; margin-bottom: 10px; padding: 6px 8px; background: var(--surface-raised); border-radius: 4px; }
</style>
