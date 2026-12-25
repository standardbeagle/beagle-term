<script lang="ts">
  import { onMount } from 'svelte';
  import { keepClear } from '$lib/actions/clear-of-entry';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { placeQuestion, type QuestionPlacement } from '$lib/utils/question-placement';

  interface Props {
    question: string;
    onSubmit: (response: string) => void;
    onCancel: () => void;
    /** Why the last answer to it was not sent; then it can also be closed without one ({@link onDismiss}). */
    failure?: string | null;
    onDismiss?: () => void;
  }

  let { question, onSubmit, onCancel, failure = null, onDismiss }: Props = $props();

  let inputRef: HTMLTextAreaElement;
  let rootRef: HTMLDivElement;
  let value = $state('');
  // In place until the chat is known to be off screen: the first paint never puts a scrim over a
  // chat the user is looking at (question-placement.ts owns the rule).
  let placement = $state<QuestionPlacement>('in-place');

  function handleSubmit(event: Event) {
    event.preventDefault();
    onSubmit(value);
  }

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      if (failure && onDismiss) onDismiss();
      else onCancel();
    }
    if (event.key === 'Enter' && !event.shiftKey) {
      event.preventDefault();
      onSubmit(value);
    }
  }

  onMount(() => {
    // On screen, the chat's ring is the signal and the card waits at the bottom of the chat for the
    // user to come to it: nothing takes the keyboard. Off screen it is a dialog, and takes the
    // keyboard unless the user is typing somewhere (center-focus claimDialog).
    placement = placeQuestion(rootRef.parentElement?.closest('.ai-chat') ?? rootRef.parentElement);
    if (placement === 'in-place') return;
    centerFocus.claimDialog(inputRef);
    const asked = inputRef;
    return () => centerFocus.releaseDialog(asked);
  });
</script>

<div class="question-overlay" class:in-place={placement === 'in-place'} bind:this={rootRef} data-placement={placement}
  role={placement === 'dialog' ? 'dialog' : 'group'} aria-label="Claude is asking a question">
  <form class="question-card" use:keepClear onsubmit={handleSubmit}>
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
    {#if failure}<p class="not-sent" role="alert" data-testid="question-failure">{failure}</p>{/if}
    <div class="actions">
      {#if failure && onDismiss}
        <button data-panel-close type="button" class="cancel-btn" data-testid="question-dismiss" title="Close this without answering" onclick={onDismiss}>Dismiss</button>
      {/if}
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

  /* In place: a card docked at the bottom of the chat, over nothing — the chat stays readable and
     clickable above it, and the ring around the chat is what says it is waiting. */
  .question-overlay.in-place {
    inset: auto 0 0 0;
    align-items: stretch;
    box-sizing: border-box;
    max-height: min(100%, max(100vh - 180px, 18em));
    padding: 8px;
    background-color: transparent;
  }

  .question-overlay.in-place .question-card {
    max-width: none;
    width: 100%;
    padding: 12px min(16px, 5%);
    box-sizing: border-box;
    border-color: var(--accent-orange);
    box-shadow: 0 -2px 12px var(--scrim-overlay);
  }

  /* Never taller than the chat, nor so tall that a waiting notification has no room above it (placeToasts):
     a long question scrolls, a field dragged taller gives way, and the buttons stay in view. */
  .question-card {
    display: flex;
    flex-direction: column;
    box-sizing: border-box;
    max-height: min(100%, max(100vh - 180px, 18em));
    overflow-y: auto;
    background-color: var(--surface-raised);
    border: 1px solid var(--category-accent);
    border-radius: 8px;
    padding: 24px min(32px, 8%);
    max-width: 450px;
    width: 90%;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  h2 {
    flex-shrink: 0;
    margin: 0 0 12px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--category-accent);
  }

  .question-text {
    min-height: 1.5em;
    overflow-y: auto;
    overflow-wrap: anywhere;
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

  .not-sent {
    flex-shrink: 0;
    margin: 12px 0 0;
    font-size: 0.9em;
    color: var(--intent-warning);
  }

  .actions {
    display: flex;
    flex-shrink: 0;
    /* In a chat too low for the smallest card the whole card scrolls: under these. */
    position: sticky;
    bottom: 0;
    background-color: var(--surface-raised);
    flex-wrap: wrap;
    justify-content: flex-end;
    gap: 8px;
    margin-top: 16px;
  }

  /* In a pane a few letters wide a button is as wide as the card, not wider: cut at the left it can't be scrolled to. */
  .cancel-btn, .submit-btn {
    max-width: 100%;
    padding: 6px min(16px, 5%);
    overflow-wrap: anywhere;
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
