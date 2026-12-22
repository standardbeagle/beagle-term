<script lang="ts">
  /** scale: a slider between min and max, with the ends labelled. */
  import type { Draft, InterviewQuestion } from '../interview-model';

  interface Props {
    question: InterviewQuestion;
    draft: Draft;
    locked: boolean;
  }

  let { question, draft = $bindable(), locked }: Props = $props();
</script>

<div class="scale">
  <input type="range" min={question.min ?? 0} max={question.max ?? 10} step={question.step ?? 1} value={draft.value ?? 0}
    aria-label={question.title} disabled={locked}
    oninput={(e) => { draft.value = Number(e.currentTarget.value); delete draft.delegated; }} />
  <span class="val" data-testid="scale-value">{draft.value}</span>
</div>
{#if question.labels?.min || question.labels?.max}
  <div class="ends"><span>{question.labels?.min ?? ''}</span><span>{question.labels?.max ?? ''}</span></div>
{/if}

<style>
  .scale {
    display: flex;
    align-items: center;
    gap: 8px;
    margin-top: 8px;
  }
  input {
    flex: 1;
    min-height: 28px;
    accent-color: var(--accent);
  }
  .val {
    min-width: 2.5em;
    text-align: right;
    font-variant-numeric: tabular-nums;
    font-weight: 600;
  }
  .ends {
    display: flex;
    justify-content: space-between;
    color: var(--fg-muted);
    font-size: calc(11 * var(--px));
  }
</style>
