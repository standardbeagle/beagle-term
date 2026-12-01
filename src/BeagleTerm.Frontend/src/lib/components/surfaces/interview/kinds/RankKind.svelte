<script lang="ts">
  /**
   * rank: order every option. The shared SortableList does the sorting (whole-card drag, the others
   * slide aside, lift and settle, Alt+↑/↓), so a ranking here moves exactly as the dock does. The
   * user may add items the agent did not list; they go at the bottom and come back as `added`.
   */
  import SortableList from '$lib/components/SortableList.svelte';
  import { addItem, itemLabel, MAX_ADDED, removeAdded, type Draft, type InterviewQuestion } from '../interview-model';

  interface Props {
    question: InterviewQuestion;
    draft: Draft;
    locked: boolean;
  }

  let { question, draft = $bindable(), locked }: Props = $props();

  let addText = $state('');
  let addBox = $state<HTMLInputElement | null>(null);

  const order = $derived(draft.order ?? []);
  const isAdded = (id: string) => (draft.added ?? []).some((x) => x.id === id);

  function reorder(ids: string[]) {
    draft.order = ids;
    delete draft.delegated;
  }

  function add() {
    if (addItem(draft, addText) === null) return;
    delete draft.delegated;
    addText = '';
    addBox?.focus();
  }
</script>

<div class="rank">
  <SortableList items={order} key={(id) => id} onReorder={reorder} disabled={locked} label="Ranking: {question.title}"
    handleTestId="drag-handle" gap="4px">
    {#snippet item(id)}
      <!-- Focusable so Alt+↑/↓ (SortableList) can move it from the keyboard. -->
      <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
      <div class="row" data-rank-id={id} tabindex="0">
        <span class="pos">{order.indexOf(id) + 1}</span>
        <span class="grow">{itemLabel(question, draft, id)}{#if isAdded(id)}{' '}<span class="added">(added)</span>{/if}</span>
        {#if isAdded(id) && !locked}
          <button type="button" class="small" aria-label="Remove {itemLabel(question, draft, id)}"
            onclick={() => removeAdded(draft, id)}>×</button>
        {/if}
      </div>
    {/snippet}
  </SortableList>
  {#if !locked}
    <div class="add">
      <input type="text" placeholder="Add an item" maxlength="200" aria-label="Add an item to rank" bind:value={addText}
        bind:this={addBox} onkeydown={(e) => { if (e.key === 'Enter') { e.preventDefault(); add(); } }} />
      <button type="button" class="small" disabled={(draft.added?.length ?? 0) >= MAX_ADDED} onclick={add}>Add</button>
    </div>
  {/if}
</div>

<style>
  .rank {
    margin-top: 8px;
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
    font-variant-numeric: tabular-nums;
  }
  .grow {
    flex: 1;
    min-width: 0;
  }
  .added {
    color: var(--fg-muted);
    font-size: 0.9em;
  }
  .add {
    display: flex;
    gap: 6px;
    margin-top: 6px;
  }
  .add input {
    flex: 1;
    min-width: 0;
  }
</style>
