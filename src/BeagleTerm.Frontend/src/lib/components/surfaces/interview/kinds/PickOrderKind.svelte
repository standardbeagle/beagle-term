<script lang="ts">
  /**
   * pickorder: choose some of the options (min..max), then rank only the chosen ones. The choosing is
   * toggles; the ranking is the shared SortableList. The answer is the chosen ids in order.
   */
  import SortableList from '$lib/components/SortableList.svelte';
  import { itemLabel, togglePick, type Draft, type InterviewQuestion } from '../interview-model';

  interface Props {
    question: InterviewQuestion;
    draft: Draft;
    locked: boolean;
  }

  let { question, draft = $bindable(), locked }: Props = $props();

  const chosen = $derived(draft.order ?? []);
  const min = $derived(question.min ?? 1);
  const max = $derived(question.max ?? question.options.length);
  const full = $derived(chosen.length >= max);
  const recommended = (id: string) => Array.isArray(question.recommended) && question.recommended.includes(id);
  const hint = $derived(min === max ? `Choose ${max}` : `Choose ${min} to ${max}`);
</script>

<div class="pick">
  <div class="choices" role="group" aria-label="{hint}: {question.title}">
    {#each question.options as o (o.id)}
      {@const on = chosen.includes(o.id)}
      <button type="button" class="chip" aria-pressed={on} disabled={locked || (!on && full)} data-option={o.id}
        onclick={() => { togglePick(question, draft, o.id); delete draft.delegated; }}>
        {#if on}<span class="n">{chosen.indexOf(o.id) + 1}</span>{/if}{o.label}
        {#if recommended(o.id)}<span class="rec">recommended</span>{/if}
      </button>
    {/each}
  </div>
  <div class="hint">{hint}{chosen.length ? `, then drag to order them (${chosen.length} chosen)` : ''}</div>
  {#if chosen.length}
    <SortableList items={chosen} key={(id) => id} disabled={locked} label="Your order: {question.title}" handleTestId="drag-handle"
      gap="4px" onReorder={(ids) => { draft.order = ids; delete draft.delegated; }}>
      {#snippet item(id)}
        <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
        <div class="row" data-rank-id={id} tabindex="0">
          <span class="pos">{chosen.indexOf(id) + 1}</span>
          <span class="grow">{itemLabel(question, draft, id)}</span>
          {#if !locked}
            <button type="button" class="small" aria-label="Unchoose {itemLabel(question, draft, id)}"
              onclick={() => togglePick(question, draft, id)}>×</button>
          {/if}
        </div>
      {/snippet}
    </SortableList>
  {/if}
</div>

<style>
  .pick {
    margin-top: 8px;
    display: flex;
    flex-direction: column;
    gap: 6px;
  }
  .choices {
    display: flex;
    flex-wrap: wrap;
    gap: 6px;
  }
  .chip {
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: inherit;
    border-radius: 14px;
    padding: 4px 12px;
    min-height: 32px;
    font: inherit;
    cursor: pointer;
    display: inline-flex;
    gap: 6px;
    align-items: center;
    touch-action: manipulation;
  }
  .chip[aria-pressed='true'] {
    border-color: var(--accent);
    background: color-mix(in srgb, var(--accent) 14%, var(--bg-secondary));
  }
  .chip:disabled {
    opacity: 0.55;
    cursor: default;
  }
  .n {
    font-weight: 700;
    color: var(--accent);
    font-variant-numeric: tabular-nums;
  }
  .rec {
    font-size: calc(10 * var(--px));
    color: var(--accent);
  }
  .hint {
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
  }
  .row {
    display: flex;
    gap: 8px;
    align-items: center;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    padding: 6px 8px;
    min-height: 34px;
    background: var(--bg-secondary);
    cursor: grab;
  }
  .row:focus {
    outline: 1px solid var(--accent);
  }
  .pos {
    color: var(--fg-muted);
    width: 1.5em;
  }
  .grow {
    flex: 1;
    min-width: 0;
  }
</style>
