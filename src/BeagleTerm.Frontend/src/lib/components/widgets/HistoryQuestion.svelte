<script lang="ts">
  /**
   * One conflict in the draft: take a side whole, or settle each place and edit the file. Nothing is chosen beforehand, and
   * nothing here touches the file on disk.
   */
  import { untrack } from 'svelte';
  import { editable, hunks, settle, unsettled, written, type Question, type Take } from './history-answers';

  interface Props {
    question: Question;
    /** The commit the conflict is in. */
    subject: string;
    disabled: boolean;
    /** What was typed before and not saved yet. */
    typed: string | undefined;
    /** Null when it is back at the start. */
    onType: (text: string | null) => void;
    canRemember: boolean;
    /** The tick as it was left. */
    ticked: boolean | undefined;
    onTick: (on: boolean) => void;
    /** `remember`: null leaves what the host remembers as it is. */
    onAnswer: (take: Take, text?: string, remember?: boolean | null) => void;
  }
  let { question, subject, disabled, typed, onType, canRemember, ticked, onTick, onAnswer }: Props = $props();

  let remember = $state(untrack(() => ticked ?? question.remembered === true));
  const give = (take: Take, written?: string): void => onAnswer(take, written, remember || (question.remembered ? false : null));

  const start = untrack(() => editable(question));
  // What was typed belongs to a file that can be edited here.
  let text = $state(untrack(() => (start === null ? null : typed ?? start)));
  /** The texts before each button, to go back to; what is typed after one is the text box's own to undo. */
  let past: string[] = [];
  let typing = false;
  let box = $state<HTMLTextAreaElement>();
  const open = $derived(text === null ? [] : hunks(text));
  const marked = $derived(text !== null && unsettled(start!, text));
  const id = $props.id();

  function change(next: string): void {
    text = next;
    onType(next === start ? null : next);
  }

  function use(next: string): void {
    past.push(text!);
    typing = false;
    change(next);
    // The button goes with its place.
    box?.focus();
  }

  /** Undo here is about this answer, one step at a time, and only then about the draft. */
  function onKeydown(event: KeyboardEvent): void {
    if (event.key.toLowerCase() !== 'z' || !(event.ctrlKey || event.metaKey) || event.shiftKey || (text === start && !past.length)) return;
    if (typing && event.target === box) return;
    event.preventDefault();
    event.stopPropagation();
    if (!typing && past.length) change(past.pop()!);
    box?.focus();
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
        oninput={(e) => { typing = true; change(e.currentTarget.value); }}
      ></textarea>
    {:else}
      <p>This file cannot be edited here: it is not plain text, is very long, mixes two kinds of line ends, or has lines that look like conflict marks. You can take one side whole.</p>
    {/if}
    {#if canRemember}
      <label class="remember">
        <input type="checkbox" bind:checked={remember} onchange={() => onTick(remember)} {disabled} />
        Remember my answer. From Apply on, this same conflict in this file is answered that way.
      </label>
    {/if}
    <div class="actions">
      {#if text !== null}
        <button type="button" disabled={disabled || marked} onclick={() => give('text', written(question, text!))}>Save answer</button>
        {#if text !== start}<button type="button" {disabled} onclick={() => use(start!)}>Start again</button>{/if}
        {#if marked}<span>{open.length ? `${open.length} ${open.length === 1 ? 'place' : 'places'} left to settle` : 'Part of a conflict mark is still in the text, such as ======='}</span>{/if}
      {/if}
      <button type="button" {disabled} onclick={() => give('below')}>
        {question.belowHash ? 'Whole file as already in the result' : 'Leave the file deleted'}
      </button>
      <button type="button" {disabled} onclick={() => give('commit')}>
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
