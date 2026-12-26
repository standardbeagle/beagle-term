<script lang="ts">
  /**
   * The choices an agent's own menu offers, as buttons: every one the program shows, all alike. None is selected,
   * filled or focused, and Enter is wired to none: only a press on a button answers. The session server checks the
   * terminal's screen before it sends; when the question has changed, nothing is sent and the reason stands here.
   *
   * Where this device may not answer (`mayNot`), the question's text and its choices stay to read, with that sentence in
   * place of the buttons.
   *
   * Used by the project's page and the phone. It stays mounted when the question goes, to say what came of the press.
   */
  import { cardAgent } from '$lib/utils/card-identity';
  import { PROMPT_SETTLE_MS, type PromptAnswerResult } from '$lib/utils/prompt-answer';
  import type { ProjectPrompt, PromptChoice } from '$lib/types/project-summary';

  interface Props {
    /** The question as it stands on the terminal's screen now; null when there is none to answer here. */
    prompt: ProjectPrompt | null;
    agent: string | null;
    onAnswer: (promptId: string, choice: PromptChoice) => Promise<PromptAnswerResult>;
    /** Why nothing can be answered from here. */
    mayNot?: string | null;
  }

  let { prompt, agent, onAnswer, mayNot = null }: Props = $props();

  const uid = $props.id();
  let settledId = $state<string | null>(null);
  let pressed = $state<string | null>(null);
  let result = $state<(PromptAnswerResult & { promptId: string }) | null>(null);

  const id = $derived(prompt?.id ?? null);
  const who = $derived(agent ? cardAgent(agent).label : 'the program');
  /** The question just answered can still be in the last summary: it is not offered again. */
  const shown = $derived(prompt && !(result?.sent && result.promptId === prompt.id) ? prompt : null);
  /** What came of a press belongs to its question: once another one stands there, "Sent." would speak of the wrong one. */
  const message = $derived(result && !(result.sent && id !== null && id !== result.promptId) ? result.message : null);

  $effect(() => {
    const at = id;
    if (at === null) return;
    const timer = setTimeout(() => { settledId = at; }, PROMPT_SETTLE_MS);
    return () => clearTimeout(timer);
  });

  async function press(choice: PromptChoice): Promise<void> {
    if (mayNot || !shown || pressed !== null || settledId !== shown.id) return;
    const promptId = shown.id;
    pressed = promptId;
    result = null;
    try {
      result = { ...(await onAnswer(promptId, choice)), promptId };
    } finally {
      pressed = null;
    }
  }
</script>

{#snippet words(c: PromptChoice)}
  <span class="title">{c.title ?? c.label}</span>
  {#if c.title || c.note}
    <span class="more" id={`${uid}-${c.index}`}>
      {#if c.effect}<span>{c.effect}</span>{/if}
      {#if c.note}<span>{c.note}</span>{/if}
      {#if c.title}<span class="words">{who === 'the program' ? 'Its' : `${who}'s`} words: “{c.label}”</span>{/if}
    </span>
  {/if}
{/snippet}

{#if shown}
  {#if shown.detail.length > 0}
    <pre class="detail" data-testid="prompt-detail">{shown.detail.join('\n')}</pre>
  {/if}
  {#if mayNot}
    <ul class="read" aria-label={`Choices: ${shown.question}`} data-testid="prompt-choices-read">
      {#each shown.choices as c (c.index)}<li>{@render words(c)}</li>{/each}
    </ul>
  {:else}
    <div class="choices" role="group" aria-label={shown.question} data-testid="prompt-choices" class:busy={pressed !== null}>
      {#each shown.choices as c (c.index)}
        <button type="button" class="choice" data-testid="prompt-choice" disabled={pressed !== null || settledId !== shown.id}
          aria-describedby={c.title || c.note ? `${uid}-${c.index}` : undefined}
          aria-label={c.title ?? c.label} onclick={() => void press(c)}>
          {@render words(c)}
        </button>
      {/each}
    </div>
  {/if}
{/if}
<p class="result" role="status" data-testid="prompt-result">
  {#if pressed !== null}Checking the terminal…{:else if message}{message}{:else if shown && !mayNot}The terminal is checked first. If the question changed, nothing is sent.{/if}
</p>
{#if shown && mayNot}<p class="result" data-testid="prompt-may-not">{mayNot}</p>{/if}

<style>
  .detail {
    margin: 6px 0 0;
    padding: 6px 8px;
    border: 1px solid var(--border);
    border-radius: 4px;
    color: var(--text-primary);
    font-family: var(--font-mono);
    /* The phone's text is larger: at its full size a long path pushes the second choice off the screen. */
    font-size: min(1em, 13px);
    white-space: pre-wrap;
    overflow-wrap: anywhere;
  }

  .choices {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(min(100%, 15em), 1fr));
    gap: 8px;
    margin-top: 8px;
  }

  .read {
    margin: 8px 0 0;
    padding-left: 1.4em;
  }

  .read li + li {
    margin-top: 6px;
  }

  .choice {
    display: flex;
    flex-direction: column;
    justify-content: center;
    gap: 3px;
    min-height: 44px;
    padding: 8px 10px;
    border: 1px solid var(--border-strong);
    border-radius: 6px;
    background: none;
    color: var(--text-primary);
    font: inherit;
    text-align: left;
    cursor: pointer;
    touch-action: manipulation;
  }

  .choice:hover:not(:disabled) {
    background: var(--surface-hover);
  }

  .choice:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }

  .choice:disabled {
    cursor: default;
  }

  .busy .choice {
    opacity: 0.6;
  }

  .title {
    font-weight: 600;
    overflow-wrap: anywhere;
  }

  .more {
    display: flex;
    flex-direction: column;
    gap: 3px;
    color: var(--text-muted);
    font-size: min(1em, 13px);
    overflow-wrap: anywhere;
  }

  .words {
    font-size: 0.92em;
  }

  .result {
    margin: 6px 0 0;
    color: var(--text-muted);
  }

  .result:empty {
    display: none;
  }
</style>
