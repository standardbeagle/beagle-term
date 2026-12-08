<script lang="ts">
  /**
   * "❓ 3 questions" — at the head of the window, above every desktop, while anything is asking the
   * user: an agent's question or interview, a form, a permission prompt, a credential or replace
   * question, a terminal waiting at a prompt, on any host. Questions are the highest-priority thing the
   * window says, so this never fades and is never only in a list; it goes when the last is answered.
   * It opens the queue (`QuestionQueueDialog`), oldest first. It never opens anything by itself — a
   * new question changes the count, beside the tab light the daemon's needs-input already raises.
   */
  import { questionsStore } from '$lib/stores/questions.svelte';
  import { questionCountText } from '$lib/utils/questions';

  const questions = questionsStore();
  const count = $derived(questions.count);
  const label = $derived(
    count === 0
      ? ''
      : `${questionCountText(count)} waiting on you: ${questions.items.slice(0, 5).map((q) => q.title).join('; ')}${count > 5 ? '…' : ''}`
  );
</script>

{#if count > 0}
  <div class="questions-bar" role="status">
    <button
      type="button"
      class="pill"
      data-testid="questions-pill"
      aria-label={`${label}. Open the questions`}
      title={label}
      onclick={() => questions.show()}
    >
      <span class="mark" aria-hidden="true">?</span>
      <span class="count">{questionCountText(count)}</span>
    </button>
    <span class="first">{questions.items[0]?.title}</span>
  </div>
{/if}

<style>
  .questions-bar {
    display: flex;
    align-items: center;
    gap: 8px;
    min-width: 0;
    padding: 3px 10px;
    border-bottom: 1px solid var(--border);
    background: color-mix(in srgb, var(--st-needs) 10%, var(--bg-secondary, transparent));
    font-size: 12px;
  }

  .pill {
    flex: none;
    display: inline-flex;
    align-items: center;
    gap: 6px;
    padding: 2px 10px 2px 3px;
    border: 0;
    border-radius: 999px;
    background: var(--st-needs);
    color: var(--bg-primary, #000);
    font: inherit;
    font-weight: 600;
    cursor: pointer;
  }

  .pill:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 2px;
  }

  .mark {
    display: grid;
    place-items: center;
    width: 16px;
    height: 16px;
    border-radius: 50%;
    background: color-mix(in srgb, var(--bg-primary, #000) 25%, transparent);
    font-size: 11px;
  }

  .first {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--text-muted, var(--fg-muted));
  }
</style>
