<script lang="ts">
  /**
   * Claude's question in a `/claude` chat: where it stands, what has the keyboard, and Escape. The question itself, its
   * options and its buttons are the card `/acp` shows (AcpQuestionCard).
   */
  import { onMount, type Snippet } from 'svelte';
  import { keepClear } from '$lib/actions/clear-of-entry';
  import { keyboardBack } from '$lib/actions/keyboard-back';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { placeQuestion, type QuestionPlacement } from '$lib/utils/question-placement';
  import { questionFields, type ClaudeQuestion } from '$lib/utils/claude-messages';
  import AcpQuestionCard from './AcpQuestionCard.svelte';

  interface Props {
    question: ClaudeQuestion;
    /** What answering costs, above the buttons. */
    cost?: Snippet;
    /** What was filled in, by field; `questionAnswers` makes the CLI's answers of it. */
    onSubmit: (content: Record<string, unknown>) => void;
    onCancel: () => void;
    /** Why the last answer to it was not sent; then it can also be closed without one ({@link onDismiss}). */
    failure?: string | null;
    /** What that answer was: the card starts from it. */
    draft?: Record<string, unknown>;
    onDismiss?: () => void;
  }

  let { question, cost, onSubmit, onCancel, failure = null, draft, onDismiss }: Props = $props();

  let rootRef: HTMLDivElement;
  // In place until the chat is known to be off screen: the first paint never puts a scrim over a
  // chat the user is looking at (question-placement.ts owns the rule).
  let placement = $state<QuestionPlacement>('in-place');

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key !== 'Escape') return;
    // Answered here: the chat's own Escape would stop the turn as well.
    event.preventDefault();
    event.stopPropagation();
    if (failure && onDismiss) onDismiss();
    else onCancel();
  }

  onMount(() => {
    // On screen, the chat's ring is the signal and the card waits at the bottom of the chat for the
    // user to come to it: nothing takes the keyboard. Off screen it is a dialog, and takes the
    // keyboard unless the user is typing somewhere (center-focus claimDialog).
    placement = placeQuestion(rootRef.parentElement?.closest('.ai-chat') ?? rootRef.parentElement);
    if (placement === 'in-place') return;
    const asked = rootRef.querySelector<HTMLElement>('input, textarea');
    if (!asked) return;
    centerFocus.claimDialog(asked);
    return () => centerFocus.releaseDialog(asked);
  });
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions (Escape from any field in it) -->
<div class="question-overlay" class:in-place={placement === 'in-place'} bind:this={rootRef} use:keyboardBack={question.requestId} data-placement={placement}
  role={placement === 'dialog' ? 'dialog' : 'group'} aria-label="Claude is asking a question" tabindex="-1" onkeydown={handleKeyDown}>
  <div class="question-card" use:keepClear>
    <h2>Claude is asking</h2>
    <AcpQuestionCard
      elicitation={{ mode: 'form', message: '', fields: questionFields(question) }}
      label="Claude's questions" submitLabel="Send" canDecline={false} enterSends
      failure={failure ?? undefined} failureText={(why) => why} {draft}
      onAnswer={(_action, content) => onSubmit(content ?? {})}
      {onCancel} {onDismiss} {cost} />
  </div>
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

  /* The card scrolls as one, so the questions inside it do not. */
  .question-card :global(.acp-question) {
    flex-shrink: 0;
    max-height: none;
    overflow: visible;
    gap: 16px;
  }

  .question-card :global(.acp-q-field legend) {
    font-weight: 600;
  }

  .question-card :global(.acp-q-field legend + .acp-q-desc) {
    font-size: 0.95em;
    line-height: 1.5;
    color: var(--text-primary);
    white-space: pre-wrap;
    overflow-wrap: anywhere;
  }

  /* An option a row: each has a description. */
  .question-card :global(.acp-q-choices) {
    flex-direction: column;
    flex-wrap: nowrap;
  }

  .question-card :global(.acp-q-choice) {
    flex-wrap: wrap;
    align-items: baseline;
    overflow-wrap: anywhere;
  }

  .question-card :global(.acp-q-choice-desc) {
    flex: 1 1 12em;
  }

  .question-card :global(.acp-q-input) {
    box-sizing: border-box;
    width: 100%;
    max-height: 200px;
    resize: vertical;
  }

  /* Always in view, however long the questions are. */
  .question-card :global(.acp-question-actions) {
    position: sticky;
    bottom: 0;
    justify-content: flex-end;
    padding-top: 8px;
    background-color: var(--surface-raised);
  }

  /* In a pane a few letters wide a button is as wide as the card, not wider: cut at the left it can't be scrolled to. */
  .question-card :global(.acp-q-btn) {
    max-width: 100%;
    padding: 6px min(16px, 5%);
    overflow-wrap: anywhere;
  }
</style>
