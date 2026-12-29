<script lang="ts">
  /**
   * The questions of a Program Question round: what each offers, and the user's work on it (`round-answer`). Shared by
   * the window's card and the phone's; each brings its own Send. No option is preselected.
   */
  import type { Snippet } from 'svelte';
  import type { Post } from '$lib/stores/post-model';
  import OptionalMark from '$lib/components/OptionalMark.svelte';
  import { moveRank, toggleChoice } from '$lib/utils/post-round';
  import { answeredWords, type RoundAnswer } from '$lib/utils/round-answer.svelte';

  interface Props {
    post: Post;
    answer: RoundAnswer;
    takesAnswer: boolean;
    /** Beside a text field: the phone's microphone. */
    beside?: Snippet<[text: string, write: (text: string) => void]>;
  }

  let { post, answer, takesAnswer, beside }: Props = $props();
</script>

{#each answer.round.questions as q (q.id)}
  {@const d = answer.draft(q.id)}
  <fieldset class="q" data-testid="post-round-question" data-question={q.id} data-kind={q.kind} disabled={!takesAnswer || answer.sending}>
    {#if q.prompt || !q.required}<legend class="prompt">{q.prompt ?? ''}{#if !q.required}{' '}<OptionalMark />{/if}</legend>{/if}
    {#if q.why}<p class="muted hint" data-testid="post-round-why">{q.why}</p>{/if}
    {#if !takesAnswer && post.answer}
      <p class="answered" data-testid="post-round-answer">{answeredWords(post, q.id) ?? 'Left empty'}</p>
      {#if answer.unsentWords(q.id)}<p class="muted unsent" data-testid="post-round-unsent">You wrote, and it was not sent: {answer.unsentWords(q.id)}</p>{/if}
    {:else if q.kind === 'choice' || q.kind === 'multi' || q.kind === 'confirm'}
      <div class="options" role={q.kind === 'multi' ? 'group' : 'radiogroup'}>
        {#each q.options as o (o.id)}
          {@const picked = d.choices.includes(o.id)}
          <button type="button" class="option" class:picked role={q.kind === 'multi' ? 'checkbox' : 'radio'}
            aria-checked={picked ? 'true' : 'false'} data-testid="post-round-option" data-option={o.id}
            onclick={() => answer.set(q.id, toggleChoice(q, d, o.id))}>
            <span class="label">{o.label}{#if q.recommended.includes(o.id)}<span class="rec" title="Recommended by whoever asks">{' · recommended'}</span>{/if}</span>
            {#if o.detail}<span class="detail">{o.detail}</span>{/if}
          </button>
        {/each}
      </div>
      {#if q.kind === 'multi' && (q.min > 0 || q.max < q.options.length)}
        <p class="muted hint">{q.min === q.max ? `Choose ${q.min}` : `Choose ${q.min} to ${q.max}`}</p>
      {/if}
      {#if q.freeText}
        {@const words = q.kind === 'choice' ? 'Something else, or anything to add' : 'Anything to add'}
        <div class="words">{words}{#if q.required}{' '}<OptionalMark />{/if}</div>
        <div class="say">
          <textarea rows="2" maxlength="4000" placeholder="In your own words" aria-label={words}
            data-testid="post-round-text" value={d.text}
            oninput={(e) => answer.set(q.id, { choices: d.choices, text: e.currentTarget.value })}></textarea>
          {@render beside?.(d.text, (text) => answer.set(q.id, { choices: d.choices, text }))}
        </div>
      {/if}
    {:else if q.kind === 'text'}
      {#if q.multiline}
        <div class="say">
          <textarea rows="4" maxlength="4000" data-testid="post-round-text" value={d.text}
            oninput={(e) => answer.set(q.id, { choices: [], text: e.currentTarget.value })}></textarea>
          {@render beside?.(d.text, (text) => answer.set(q.id, { choices: [], text }))}
        </div>
      {:else}
        <div class="say">
          <input type="text" maxlength="4000" data-testid="post-round-text" value={d.text}
            oninput={(e) => answer.set(q.id, { choices: [], text: e.currentTarget.value })} />
          {@render beside?.(d.text, (text) => answer.set(q.id, { choices: [], text }))}
        </div>
      {/if}
    {:else if q.kind === 'beagleterm.scale' && q.scale}
      <label class="scale">
        {#if q.scale.minLabel}<span class="muted">{q.scale.minLabel}</span>{/if}
        <input type="range" min={q.scale.min} max={q.scale.max} step={q.scale.step} data-testid="post-round-scale"
          value={d.text || String(q.scale.min)} oninput={(e) => answer.set(q.id, { choices: [], text: e.currentTarget.value })} />
        {#if q.scale.maxLabel}<span class="muted">{q.scale.maxLabel}</span>{/if}
        <output>{d.text || '—'}</output>
      </label>
    {:else if q.kind === 'beagleterm.rank'}
      <ol class="rank" data-testid="post-round-rank">
        {#each d.choices as id, i (id)}
          <li>
            <span class="label">{q.options.find((o) => o.id === id)?.label ?? id}</span>
            <button type="button" class="link move" aria-label="Move up" disabled={i === 0} onclick={() => answer.set(q.id, moveRank(d, i, i - 1))}>↑</button>
            <button type="button" class="link move" aria-label="Move down" disabled={i === d.choices.length - 1} onclick={() => answer.set(q.id, moveRank(d, i, i + 1))}>↓</button>
          </li>
        {/each}
      </ol>
      {#if !q.required}<p class="muted hint">Left in this order, it counts as left empty.</p>{/if}
    {/if}
  </fieldset>
{/each}

<style>
  .unsent { margin: 0; white-space: pre-wrap; overflow-wrap: anywhere; user-select: text; }
  .hint { margin: 0; font-size: 0.85em; }
  .q { border: none; padding: 0; margin: 0; display: flex; flex-direction: column; gap: 0.35rem; }
  .prompt { font-weight: 600; padding: 0; }
  .options { display: flex; flex-direction: column; gap: 0.25rem; }
  .option { text-align: left; display: flex; flex-direction: column; padding: 0.4rem 0.6rem; border: 1px solid var(--border); border-radius: 6px; background: transparent; color: inherit; font: inherit; cursor: pointer; }
  .option:hover:not(:disabled) { border-color: var(--accent); }
  .option.picked { border-color: var(--accent-blue); background: color-mix(in srgb, var(--accent-blue) 15%, transparent); }
  .detail, .muted, .rec { opacity: 0.75; font-size: 0.9em; }
  textarea, input[type='text'] {
    width: 100%; box-sizing: border-box; padding: 4px 6px; font: inherit; color: var(--fg-primary);
    background: var(--bg-secondary); border: 1px solid var(--border-color); border-radius: 3px;
  }
  .words { margin-top: 0.25rem; font-size: 0.9em; color: var(--fg-muted); }
  .say { display: flex; align-items: flex-end; gap: 0.5rem; }
  .scale { display: flex; align-items: center; gap: 0.5rem; }
  .rank { margin: 0; padding-left: 1.25rem; }
  .rank li { display: flex; gap: 0.5rem; align-items: center; }
  .rank .label { flex: 1; }
  .answered { margin: 0; }
</style>
