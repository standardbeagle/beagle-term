<script lang="ts">
  import { onMount } from 'svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';

  interface Props {
    question: string;
    onSubmit: (response: string) => void;
    onCancel: () => void;
  }

  let { question, onSubmit, onCancel }: Props = $props();

  let inputRef: HTMLTextAreaElement;
  let value = $state('');

  function handleSubmit(event: Event) {
    event.preventDefault();
    onSubmit(value);
  }

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      onCancel();
    }
    if (event.key === 'Enter' && !event.shiftKey) {
      event.preventDefault();
      onSubmit(value);
    }
  }

  onMount(() => {
    // It appeared on its own: it takes the keyboard unless the user is typing somewhere, and then
    // waits to be clicked or reached with the jump-to-blocked shortcut (center-focus claimDialog).
    centerFocus.claimDialog(inputRef);
    const asked = inputRef;
    return () => centerFocus.releaseDialog(asked);
  });
</script>

<div class="question-overlay" role="dialog" aria-label="Claude is asking a question">
  <form class="question-card" onsubmit={handleSubmit}>
    <h2>Claude is asking</h2>
    <p class="question-text">{question}</p>
    <textarea
      bind:this={inputRef}
      bind:value
      onkeydown={handleKeyDown}
      class="response-input"
      placeholder="Type your response..."
      rows="3"
    ></textarea>
    <div class="actions">
      <button type="button" class="cancel-btn" onclick={onCancel}>Cancel</button>
      <button type="submit" class="submit-btn">Send</button>
    </div>
  </form>
</div>

<style>
  .question-overlay {
    position: absolute;
    inset: 0;
    z-index: 10;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .question-card {
    background-color: var(--surface-raised);
    border: 1px solid var(--category-accent);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 450px;
    width: 90%;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  h2 {
    margin: 0 0 12px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--category-accent);
  }

  .question-text {
    margin: 0 0 16px;
    font-size: 0.95em;
    color: var(--text-primary);
    line-height: 1.5;
    white-space: pre-wrap;
  }

  .response-input {
    width: 100%;
    padding: 8px 12px;
    font-family: var(--font-mono, monospace);
    font-size: 0.95em;
    background-color: var(--surface-base);
    border: 1px solid var(--border);
    border-radius: 4px;
    color: var(--text-primary);
    outline: none;
    box-sizing: border-box;
    resize: vertical;
    min-height: 60px;
    max-height: 200px;
    line-height: 1.4;
  }

  .response-input:focus {
    border-color: var(--category-accent);
  }

  .response-input::placeholder {
    color: var(--text-muted);
  }

  .actions {
    display: flex;
    justify-content: flex-end;
    gap: 8px;
    margin-top: 16px;
  }

  .cancel-btn, .submit-btn {
    padding: 6px 16px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
  }

  .cancel-btn {
    background-color: transparent;
    color: var(--text-primary);
  }

  .cancel-btn:hover {
    background-color: var(--surface-hover);
  }

  .submit-btn {
    background-color: var(--category-accent);
    color: var(--text-on-accent);
    border-color: var(--category-accent);
    font-weight: 500;
  }

  .submit-btn:hover {
    background-color: color-mix(in srgb, var(--category-accent) 85%, white);
  }
</style>
