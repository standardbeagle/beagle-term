<script lang="ts">
  /**
   * One conflict in the draft: take a side whole, or settle each place and edit the file. Nothing is chosen beforehand, and
   * nothing here touches the file on disk.
   */
  import { untrack } from 'svelte';
  import { editable, hasMarks, hunks, settle, written, type Question, type Take } from './history-answers';

  interface Props {
    question: Question;
    /** The commit the conflict is in. */
    subject: string;
    disabled: boolean;
    /** What was typed before and not saved yet. */
    typed: string | undefined;
    /** Null when it is back at the start. */
    onType: (text: string | null) => void;
    onAnswer: (take: Take, text?: string) => void;
  }
  let { question, subject, disabled, typed, onType, onAnswer }: Props = $props();

  const start = untrack(() => editable(question));
  let text = $state(untrack(() => typed ?? start));
  let box = $state<HTMLTextAreaElement>();
  const open = $derived(text === null ? [] : hunks(text));
  const marked = $derived(text !== null && hasMarks(text));
  const id = $props.id();

  function change(next: string): void {
    text = next;
    onType(next === start ? null : next);
  }

  function use(next: string): void {
    change(next);
    // The button goes with its place.
    box?.focus();
  }

  /** Undo here is about this answer, and only then about the draft. */
  function onKeydown(event: KeyboardEvent): void {
    if (event.key.toLowerCase() !== 'z' || !(event.ctrlKey || event.metaKey) || event.shiftKey || text === start) return;
    if (event.target === box) return;
    event.preventDefault();
    event.stopPropagation();
    change(start!);
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<section class="question" aria-labelledby="{id}-file" onkeydown={onKeydown}>
  <h4 id="{id}-file">Conflict in <code>{question.path}</code></h4>
  {#if !question.canAnswer}
    <p>This conflict is about more than the text of one file, for example a file renamed in two ways. It cannot be answered here yet.</p>
  {:else}
    {#each open as hunk, i (i)}
      <div class="place" role="group" aria-label="Place {i + 1} of {open.length}">
        <div>
          <span class="side">Already in the result</span>
          <pre>{hunk.below.join('\n') || '(no lines)'}</pre>
          <button type="button" {disabled} onclick={() => use(settle(text!, hunk, hunk.below))}>Use this</button>
        </div>
        <div>
          <span class="side">From your commit “{subject}”</span>
          <pre>{hunk.commit.join('\n') || '(no lines)'}</pre>
          <button type="button" {disabled} onclick={() => use(settle(text!, hunk, hunk.commit))}>Use this</button>
        </div>
      </div>
    {/each}
    {#if text !== null}
      <label for="{id}-text">The file after this commit. You can edit it here; the file on disk stays as it is.</label>
      <textarea
        id="{id}-text" rows="8" spellcheck="false" value={text} bind:this={box}
        oninput={(e) => change(e.currentTarget.value)}
        onkeydown={(e) => e.stopPropagation()}
      ></textarea>
    {:else}
      <p>This file cannot be edited here: it is not plain text, is very long, mixes two kinds of line ends, or has lines that look like conflict marks. You can take one side whole.</p>
    {/if}
    <div class="actions">
      {#if text !== null}
        <button type="button" disabled={disabled || marked} onclick={() => onAnswer('text', written(question, text!))}>Save answer</button>
        {#if text !== start}<button type="button" {disabled} onclick={() => use(start!)}>Start again</button>{/if}
        {#if marked}<span>{open.length ? `${open.length} ${open.length === 1 ? 'place' : 'places'} left to settle` : 'Part of a conflict mark is still in the text'}</span>{/if}
      {/if}
      <button type="button" {disabled} onclick={() => onAnswer('below')}>
        {question.belowHash ? 'Whole file as already in the result' : 'Leave the file deleted'}
      </button>
      <button type="button" {disabled} onclick={() => onAnswer('commit')}>
        {question.commitHash ? 'Whole file from your commit' : 'Delete the file, as your commit does'}
      </button>
    </div>
  {/if}
</section>

<style>
  section { display: grid; gap: 6px; margin-top: 6px; padding-top: 6px; border-top: 1px solid var(--border); }
  h4, p { margin: 0; font-size: inherit; }
  .place { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(240px, 100%), 1fr)); gap: 8px; }
  .place > div { display: grid; gap: 4px; align-content: start; min-width: 0; }
  .side, label, .actions span { color: var(--text-muted); }
  pre, textarea { margin: 0; padding: 4px 6px; border: 1px solid var(--border); border-radius: 4px; background: var(--surface-base); color: var(--text-primary); font: inherit; font-family: var(--font-mono); }
  pre { max-height: 140px; overflow: auto; }
  textarea { width: 100%; box-sizing: border-box; resize: vertical; white-space: pre; }
  .actions { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  button { justify-self: start; background: var(--surface-raised); color: var(--text-primary); border: 1px solid var(--border); border-radius: 4px; font: inherit; padding: 1px 8px; cursor: pointer; }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible, textarea:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
