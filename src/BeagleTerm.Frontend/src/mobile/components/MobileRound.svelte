<script lang="ts">
  /**
   * A program's questions on the phone: the window's own fields and rules (`RoundQuestions`, `round-answer`), sized for
   * a thumb, answered through the phone's store. Once closed it says what was answered, or how it ended.
   */
  import { untrack } from 'svelte';
  import type { Post } from '$lib/stores/post-model';
  import RoundNotes from '$lib/components/posts/RoundNotes.svelte';
  import RoundQuestions from '$lib/components/posts/RoundQuestions.svelte';
  import { roundEnding, type PostRound } from '$lib/utils/post-round';
  import { createRoundAnswer } from '$lib/utils/round-answer.svelte';
  import QuestionFiles from '$lib/components/posts/QuestionFiles.svelte';
  import type { ChatAttachments } from '$lib/stores/chat-attachments.svelte';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import MicButton from './MicButton.svelte';

  interface Props {
    store: MobileInboxStore;
    post: Post;
    busy: boolean;
    /** The files that go with the answer; null when this phone may not send any. */
    files?: ChatAttachments | null;
  }

  let { store, post, busy, files = null }: Props = $props();

  const round = $derived(post.round as PostRound);
  const takesAnswer = $derived(post.answerable && round.state === 'open');
  const answer = createRoundAnswer(() => post, (p, answers) => untrack(() => store).answer(p, { answers }), () => files);
  const ending = $derived(roundEnding(round));
</script>

<div class="round" data-testid="mobile-round" data-round-state={round.state}>
  <RoundNotes {round} {takesAnswer} changed={answer.changed} now={Math.max(store.now, answer.now)} />
  {#if takesAnswer || post.answer || answer.unsent}
    <RoundQuestions {post} {answer} {takesAnswer}>
      {#snippet beside(text, write)}
        <MicButton value={text} onvalue={write} disabled={busy || !takesAnswer} />
      {/snippet}
    </RoundQuestions>
  {/if}
  {#if takesAnswer}
    {#if files}<QuestionFiles {files} disabled={busy} touch />{/if}
    <!-- A refusal shows on the row itself (`rowStatus`). -->
    <button type="button" class="send" data-testid="mobile-round-send" disabled={busy || !answer.canSend}
      onclick={() => void answer.submit()}>Send</button>
  {:else}
    <p class="ending" data-testid="mobile-round-ended">{ending ?? 'Closed without an answer.'}</p>
  {/if}
</div>

<style>
  .round {
    display: flex;
    flex-direction: column;
    gap: 14px;
    min-width: 0;
  }

  .round :global(.q) {
    gap: 6px;
    min-width: 0;
  }

  .round :global(.prompt) {
    font-size: 15px;
    overflow-wrap: anywhere;
  }

  .round :global(.option) {
    min-height: 44px;
    padding: 10px 12px;
    border: 1px solid var(--border-strong);
    border-radius: 10px;
    background: var(--surface-overlay);
    color: var(--text-primary);
    font: inherit;
    overflow-wrap: anywhere;
    touch-action: manipulation;
  }

  .round :global(.option.picked) {
    border-color: var(--accent);
    box-shadow: inset 0 0 0 1px var(--accent);
    background: var(--surface-overlay);
  }

  .round :global(.option .label) {
    display: block;
  }

  .round :global(:is(.detail, .rec, .muted)) {
    color: var(--text-muted);
    font-size: 13px;
    opacity: 1;
  }

  .round :global(:is(.claim, .expiry, .changed)) {
    font-size: 14px;
  }

  /* 16px: a phone zooms the page into a smaller field. */
  .round :global(:is(textarea, input[type='text'])) {
    min-height: 44px;
    padding: 10px 12px;
    border: 1px solid var(--border-strong);
    border-radius: 10px;
    background: var(--surface-base);
    color: var(--text-primary);
    font-size: 16px;
  }

  .round :global(input[type='range']) {
    flex: 1;
    min-width: 0;
    height: 44px;
  }

  .round :global(.rank li) {
    min-height: 44px;
  }

  .round :global(.rank .label) {
    min-width: 0;
    overflow-wrap: anywhere;
  }

  .round :global(.rank .move) {
    width: 44px;
    height: 44px;
    border: 1px solid var(--border);
    border-radius: 10px;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
  }

  .round :global(.rank .move:disabled) {
    opacity: 0.4;
  }

  .send {
    min-height: 44px;
    border: 1px solid var(--accent);
    border-radius: 10px;
    background: var(--accent);
    color: var(--text-on-accent);
    font: inherit;
    font-weight: 600;
    touch-action: manipulation;
  }

  .send:disabled {
    opacity: 0.55;
  }

  .ending {
    margin: 0;
    font-size: 14px;
    color: var(--text-muted);
  }
</style>
