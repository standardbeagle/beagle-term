<script lang="ts">
  /**
   * One question's card: the chrome every kind shares (number, title, confidence, why it matters,
   * body, the per-question note, "Use the recommendation", "You decide") around the kind's own
   * component. Any interaction inside the card is credited to this question's time and marks it as
   * the user's own (`touched`), which is what a partial send goes by.
   */
  import { hasOwnAnswer, hasRecommendation, isAnswered, isOptional, recordActivity, useRecommendation, type Draft, type InterviewQuestion, type Timing }
    from './interview-model';
  import { KIND_COMPONENTS } from './kinds';
  import OptionalMark from '$lib/components/OptionalMark.svelte';
  import RichBody from '$lib/components/rich/RichBody.svelte';

  interface Props {
    question: InterviewQuestion;
    draft: Draft;
    timing: Timing;
    n: number;
    locked: boolean;
  }

  let { question, draft = $bindable(), timing, n, locked }: Props = $props();

  const Kind = $derived(KIND_COMPONENTS[question.kind]);
  const done = $derived(isOptional(question) ? hasOwnAnswer(question, draft) : isAnswered(question, draft));

  function activity() {
    if (locked) return;
    recordActivity(timing, question.id, Date.now());
    draft.touched = true;
  }

  function keydown(e: KeyboardEvent) {
    if (locked || e.ctrlKey || e.metaKey || e.altKey) return;
    if (/^(INPUT|TEXTAREA|SELECT)$/.test((e.target as HTMLElement).tagName)) return;
    if (!/^[1-9]$/.test(e.key)) return;
    const option = (e.currentTarget as HTMLElement).querySelectorAll<HTMLButtonElement>('button[data-option]')[Number(e.key) - 1];
    if (option && !option.disabled) {
      e.preventDefault();
      option.click();
    }
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<section class="q" class:done class:delegated={draft.delegated} data-question={question.id} data-kind={question.kind}
  aria-label="{n}. {question.title}" onpointerdowncapture={activity} oninputcapture={activity} onkeydowncapture={activity}
  onkeydown={keydown}>
  <div class="qhead">
    <span class="qnum">{n}.</span>
    <span class="qtitle">{question.title}</span>
    {#if isOptional(question)}<OptionalMark />{/if}
    {#if question.confidence}<span class="pill {question.confidence}" title="The agent's confidence in its recommendation">{question.confidence}</span>{/if}
  </div>
  {#if question.why}<div class="why">Why it matters: {question.why}</div>{/if}
  {#if question.body}<RichBody markdown={question.body} class="qbody" />{/if}

  {#if Kind}<Kind {question} bind:draft {locked} />{/if}

  {#if question.kind !== 'text'}
    <textarea rows="1" class="note" placeholder="Add a note (optional)" aria-label="Note on {question.title}"
      disabled={locked} value={draft.note ?? ''} oninput={(e) => (draft.note = e.currentTarget.value)}></textarea>
  {/if}
  {#if !locked}
    <div class="links">
      {#if hasRecommendation(question)}
        <button type="button" class="link" onclick={() => useRecommendation(question, draft)}>Use the recommendation</button>
      {/if}
      <button type="button" class="link" aria-pressed={!!draft.delegated} title="Let the agent choose"
        onclick={() => (draft.delegated = !draft.delegated)}>You decide</button>
    </div>
  {/if}
</section>

<style>
  .q {
    border: 1px solid var(--border-color);
    border-left: 3px solid var(--border-color);
    border-radius: 6px;
    padding: 10px 12px;
    background: var(--bg-primary);
  }
  .q.done {
    border-left-color: var(--accent-green);
  }
  .q.delegated {
    border-left-color: var(--accent-yellow);
  }
  .qhead {
    display: flex;
    gap: 6px;
    align-items: baseline;
  }
  .qnum {
    color: var(--fg-muted);
  }
  .qtitle {
    font-weight: 600;
    flex: 1;
    min-width: 0;
  }
  .pill {
    font-size: calc(10 * var(--px));
    border: 1px solid var(--border-color);
    border-radius: 8px;
    padding: 0 6px;
    color: var(--fg-muted);
  }
  .pill.high {
    color: var(--accent-green);
  }
  .pill.low {
    color: var(--accent-yellow);
  }
  .why {
    color: var(--fg-muted);
    font-size: 0.95em;
    margin-top: 2px;
  }
  .q :global(.qbody) {
    margin-top: 4px;
  }
  .note {
    margin-top: 6px;
    min-height: 28px;
  }
  .links {
    display: flex;
    gap: 12px;
    margin-top: 4px;
  }
  .q :global(textarea),
  .q :global(input[type='text']) {
    width: 100%;
    box-sizing: border-box;
    background: var(--bg-secondary);
    color: var(--fg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    padding: 5px 7px;
    font: inherit;
    resize: vertical;
  }
  .q :global(button.small) {
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: inherit;
    border-radius: 4px;
    padding: 2px 8px;
    min-height: 26px;
    font: inherit;
    cursor: pointer;
  }
  .q :global(button.small:disabled) {
    opacity: 0.5;
    cursor: default;
  }
  .q :global(button.link) {
    border: none;
    background: none;
    padding: 2px 0;
    color: var(--accent);
    cursor: pointer;
    font: inherit;
    font-size: 0.95em;
  }
  .q :global(button.link[aria-pressed='true']) {
    font-weight: 700;
    text-decoration: underline;
  }
</style>
