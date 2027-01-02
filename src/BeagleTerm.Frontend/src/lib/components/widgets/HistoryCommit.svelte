<script lang="ts">
  /** The chosen commit: what becomes of it, its conflicts and their answers, its test, and what can be done with it. */
  import { type Plan, type Texts, leads } from './history-edit';
  import HistoryQuestion from './HistoryQuestion.svelte';
  import { markText, type Tester } from './history-test.svelte';
  import { dateText, stamp } from '$lib/utils/formats.svelte';
  import { type Answer, keyOf, type QuestionKey, type Take } from './history-answers';
  import { type HistoryPreview, fateText, outcomeText, whoseAnswers, type HistoryRow, type ResultRow } from './git-history';
  import type { Snippet } from 'svelte';

  interface Props {
    preview: HistoryPreview;
    plan: Plan;
    base: string;
    texts: Texts;
    row: HistoryRow;
    /** The commit it would be part of, or null when it is left out. */
    result: ResultRow | null;
    /** The last edit is being worked out. */
    updating: boolean;
    canEdit: boolean;
    /** Answers being typed, and whether to remember one, by question: kept by the panel for a later look. */
    typing: Map<string, string>;
    ticked: Map<string, boolean>;
    answerTexts: ReadonlyMap<string, string | null | undefined>;
    /** Null while no tests are shown. */
    tester: Tester | null;
    onAnswer: (question: QuestionKey, take?: Take, text?: string, remember?: boolean | null) => void;
    onAskAgain: (given: Answer) => void;
    /** What can be done with it. */
    acts: Snippet;
  }

  let {
    preview, plan, base, texts, row, result, updating, canEdit, typing, ticked, answerTexts, tester, onAnswer, onAskAgain, acts
  }: Props = $props();

  const fate = $derived(fateText(preview, plan, row));
</script>

<div class="detail">
  <strong>{texts.subject(row.hash)}</strong>
  <span>
    {row.author}, <code>{row.hash.slice(0, 7)}</code>:
    {fate ?? outcomeText(result ?? row, base, whoseAnswers(preview))}
  </span>
  {#if texts.message(row.hash)?.includes('\n')}<pre>{texts.message(row.hash)}</pre>{/if}
  {#if result?.conflictFiles.length}
    <ul>{#each result.conflictFiles as file}<li><code>{file}</code></li>{/each}</ul>
  {/if}
  {#if !updating}
    <!-- A commit that its answer left nothing of has no line on the right. -->
    {#each result?.sources ?? [row] as source (source.hash)}
      {#each source.questions as question (keyOf(question))}
        <HistoryQuestion
          {question} subject={source.subject} disabled={!canEdit} typed={typing.get(keyOf(question))}
          onType={(text) => (text === null ? typing.delete(keyOf(question)) : typing.set(keyOf(question), text))}
          canRemember={preview.canRemember} ticked={ticked.get(keyOf(question))}
          onTick={(on) => ticked.set(keyOf(question), on)}
          onAnswer={(take, text, remember) => onAnswer(question, take, text, remember)}
        />
      {/each}
      {#each source.answered as given (keyOf(given))}
        <div class="actions">
          <span>
            {#if given.rememberedAt}
              The conflict in <code>{given.path}</code> is answered as on {dateText(Date.parse(given.rememberedAt))}.
            {:else if preview.proposal?.shown}
              The proposal answers the conflict in <code>{given.path}</code>{given.take === 'below' ? ' with the file as it was before this commit' : given.take === 'commit' ? ' with the file of this commit' : ', with this text:'}
              {#if given.take === 'text'}<pre>{answerTexts.get(keyOf(given))}</pre>{/if}
            {:else}
              You answered the conflict in <code>{given.path}</code>.{given.remember ? ' Apply remembers the answer.' : given.remember === false ? ' Apply forgets the earlier answer.' : ''}
            {/if}
          </span>
          {#if preview.draft}
            <button type="button" disabled={!canEdit} onclick={() => onAskAgain(given)}>{given.rememberedAt ? 'Change' : 'Ask again'}</button>
          {/if}
        </div>
      {/each}
    {/each}
  {/if}
  {#if result && result.sources.length > 1 && leads(plan, row.hash)}
    <span>Folded in: {result.sources.slice(1).map((s) => s.subject).join(', ')}</span>
  {/if}
  {#if tester && result}
    {@const tested = tester.resultOf(result)}
    {#if tester.markOf(result) === 'testing'}
      <span>Being tested now.</span>
    {:else if tested}
      <span>Test of {stamp(tested.at)}: {markText(tester.markOf(result) ?? 'none', tested)}</span>
      {#if tested.outcome.outcome !== 'passed' && tested.tail}<pre>{tested.tail}</pre>{/if}
    {/if}
  {/if}
  {@render acts()}
</div>

<style>
  .actions button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .actions { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  .actions { margin-top: 4px; }
  .detail ul { margin: 0 0 10px; padding-left: 16px; max-height: 180px; overflow: auto; }
  .detail { display: grid; gap: 2px; margin-bottom: 10px; padding: 6px 8px; background: var(--surface-raised); border-radius: 4px; }
  .detail pre { margin: 4px 0; max-height: 120px; overflow: auto; white-space: pre-wrap; font-family: var(--font-mono); }
</style>
