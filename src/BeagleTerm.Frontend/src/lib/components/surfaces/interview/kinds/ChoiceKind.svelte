<script lang="ts">
  /** choice (one), multi (several) and confirm (yes/no): option cards, previews side by side, "something else". */
  import { pickOption, type Draft, type InterviewQuestion } from '../interview-model';
  import InterviewMarkdown from '../InterviewMarkdown.svelte';
  import OptionPreview from '../OptionPreview.svelte';

  interface Props {
    question: InterviewQuestion;
    draft: Draft;
    locked: boolean;
  }

  let { question, draft = $bindable(), locked }: Props = $props();

  const multi = $derived(question.kind === 'multi');
  const wide = $derived(question.options.some((o) => o.preview || o.previewMarkdown));
  const pressed = (id: string) => (multi ? (draft.choices ?? []).includes(id) : draft.choice === id);
  const recommended = (id: string) =>
    multi ? Array.isArray(question.recommended) && question.recommended.includes(id) : question.recommended === id;

  function other(e: Event) {
    const text = (e.currentTarget as HTMLInputElement).value;
    draft.other = text;
    delete draft.delegated;
    if (!multi) draft.choice = text.trim() ? 'other' : draft.choice === 'other' ? undefined : draft.choice;
  }
</script>

<div class="opts" class:wide role={multi ? 'group' : 'radiogroup'} aria-label={question.title}>
  {#each question.options as o, i (o.id)}
    <!-- The card is the target; its button is what the keyboard and screen readers press. A preview is
         a frame, which a button may not hold, so it sits beside the button inside the card. -->
    <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
    <div class="opt" class:on={pressed(o.id)} class:locked onclick={(e) => {
      if (!locked && !(e.target as HTMLElement).closest('button')) pickOption(question, draft, o.id);
    }}>
      <button type="button" class="pick" aria-pressed={pressed(o.id)} disabled={locked} data-option={o.id}
        onclick={() => pickOption(question, draft, o.id)}>
        <span class="row">
          {#if i < 9}<span class="key">{i + 1}</span>{/if}
          <span class="label">{o.label}</span>
          {#if recommended(o.id)}<span class="rec">recommended</span>{/if}
        </span>
        {#if o.detail}<InterviewMarkdown text={o.detail} class="detail" />{/if}
      </button>
      {#if o.preview || o.previewMarkdown}<OptionPreview html={o.preview} markdown={o.previewMarkdown} label={o.label} />{/if}
    </div>
  {/each}
</div>
{#if question.allowOther !== false && question.kind !== 'confirm'}
  <input type="text" class="other" placeholder="Something else (your own words)" aria-label="Something else"
    value={draft.other ?? ''} disabled={locked} oninput={other} />
{/if}

<style>
  .opts {
    display: grid;
    gap: 6px;
    margin-top: 8px;
    grid-template-columns: repeat(auto-fill, minmax(min(100%, 200px), 1fr));
  }
  .opts.wide {
    grid-template-columns: repeat(auto-fill, minmax(min(100%, 300px), 1fr));
  }
  .opt {
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    border-radius: 6px;
    padding: 8px 10px;
    min-height: 40px;
    cursor: pointer;
    display: flex;
    flex-direction: column;
    gap: 3px;
    touch-action: manipulation;
  }
  .opt:hover:not(.locked) {
    border-color: var(--accent);
  }
  .opt.on {
    border-color: var(--accent);
    box-shadow: inset 0 0 0 1px var(--accent);
    background: color-mix(in srgb, var(--accent) 14%, var(--bg-secondary));
  }
  .opt.locked {
    cursor: default;
    opacity: 0.85;
  }
  .pick {
    all: unset;
    display: flex;
    flex-direction: column;
    gap: 3px;
    cursor: inherit;
    color: inherit;
    font: inherit;
  }
  .pick:focus-visible {
    outline: 1px solid var(--accent);
    outline-offset: 3px;
    border-radius: 3px;
  }
  .row {
    display: flex;
    gap: 6px;
    align-items: baseline;
  }
  .key {
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: calc(11 * var(--px));
  }
  .label {
    font-weight: 600;
  }
  .rec {
    font-size: calc(11 * var(--px));
    color: var(--accent);
    font-weight: 600;
  }
  .opt :global(.detail) {
    color: var(--fg-muted);
    font-size: 0.95em;
  }
  /* The muted grey is too faint on the chosen option's tint. */
  .opt.on .key,
  .opt.on :global(.detail) {
    color: var(--fg-primary);
  }
  .other {
    margin-top: 6px;
  }
  /* The button's 44 px is the card's height on a touch screen, not 44 px inside the card's own padding. */
  @media (pointer: coarse) {
    .opt {
      padding: 0;
    }
    .opt .pick {
      box-sizing: border-box;
      justify-content: center;
      padding: 8px 10px;
    }
    .opt :global(> :not(.pick)) {
      margin: 0 10px 8px;
    }
  }
</style>
