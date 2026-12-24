<script lang="ts">
  /**
   * What was typed and has not arrived, and what can be done with it: change it, throw it away, or send it where the queue asks.
   * One panel for the window (in a small card at the note) and the phone (in its own place under the title).
   */
  import { onMount } from 'svelte';
  import { lettersOf, type TypingQueueView } from '$lib/terminal/typing-queue';
  import type { TypingWords } from '$lib/terminal/typing-queue-words';

  interface Props {
    view: TypingQueueView;
    words: TypingWords;
    /** Letters that are only counted, on or off. */
    letters(show: boolean): void;
    edit(): string | null;
    drafted(text: string): boolean;
    edited(text: string | null): boolean;
    send(): void;
    discard(): void;
    bringBack(): void;
    onclose(): void;
  }
  let { view, words, letters, edit, drafted, edited, send, discard, bringBack, onclose }: Props = $props();

  let draft = $state('');
  let tooLong = $state(false);
  let box: HTMLTextAreaElement | undefined = $state();
  const editing = $derived(view.why === 'editing');
  const hidden = $derived(view.pieces.some((p) => 'hidden' in p));
  /** The user asked, and nothing has been typed since. */
  const all = $derived(!!view.asked && !view.asked.some((p) => 'hidden' in p));
  const pieces = $derived((view.asked ?? view.pieces).map((p) => ('text' in p ? lettersOf(p.text).text : `(${p.hidden} ${p.hidden === 1 ? 'key' : 'keys'})`)));

  onMount(() => { if (editing) startEdit(); });
  // It may be over by itself, when the program turns out to hide what is typed.
  $effect(() => { if (!editing) draft = ''; });

  function startEdit() {
    const text = edit();
    if (text === null) return;
    draft = text;
    tooLong = false;
    requestAnimationFrame(() => box?.focus());
  }
  function endEdit(keep: boolean) {
    if (!edited(keep ? draft : null)) tooLong = true;
    else tooLong = false;
  }
  function onkeydown(e: KeyboardEvent) {
    // Its keys are its own: nothing typed here reaches the terminal.
    e.stopPropagation();
    if (e.key !== 'Escape') return;
    if (editing) endEdit(false);
    else onclose();
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions (Esc closes it; every control is a button) -->
<div class="typing-panel" role="dialog" aria-label={words.title} tabindex="-1" data-testid="typing-panel" data-tone={words.tone} {onkeydown}>
  <div class="head">
    <strong>{words.title}</strong>
    <button type="button" class="x" data-panel-close data-testid="typing-close" aria-label="Close" title="Close" onclick={onclose}>✕</button>
  </div>
  <p>{words.detail}</p>
  {#if editing}
    <textarea bind:this={box} bind:value={draft} rows="3" data-testid="typing-edit" aria-label="What you typed" spellcheck="false"
      autocapitalize="off" autocomplete="off" oninput={() => { tooLong = !drafted(draft); }}></textarea>
    {#if tooLong}<p role="alert">That is more than fits here (16,384 characters). The end is not kept.</p>{/if}
    <div class="acts">
      <button type="button" class="act main" data-testid="typing-edit-done" disabled={tooLong} onclick={() => endEdit(true)}>Done</button>
      <button type="button" class="act" data-testid="typing-edit-cancel" onclick={() => endEdit(false)}>Cancel</button>
    </div>
  {:else}
    {#if view.pieces.length}
      <pre data-testid="typing-text">{pieces.join('')}</pre>
    {/if}
    <div class="acts">
      {#if words.send}<button type="button" class="act main" data-testid="typing-send" onclick={() => { send(); onclose(); }}>{words.send}</button>{/if}
      {#if view.editable}<button type="button" class="act" data-testid="typing-edit-start" onclick={startEdit}>Edit</button>{/if}
      {#if view.waiting || view.refused}<button type="button" class="act" data-testid="typing-discard" onclick={() => { discard(); onclose(); }}>Throw away</button>{/if}
      {#if view.thrown}<button type="button" class="act" onclick={bringBack}>Undo</button>{/if}
      {#if hidden && view.revealable}
        <button type="button" class="act" data-testid="typing-reveal" aria-pressed={all} onclick={() => letters(!all)}
          >{all ? 'Hide letters' : 'Show letters'}</button>
      {/if}
    </div>
  {/if}
</div>

<style>
  .typing-panel {
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 10px 12px;
    background: var(--surface-overlay);
    border: 1px solid var(--border-strong);
    border-radius: 6px;
    box-shadow: 0 6px 24px rgba(0, 0, 0, 0.35);
    font-size: calc(12 * var(--px, 1px));
    color: var(--text-primary);
    cursor: auto;
  }
  .typing-panel[data-tone='ask'] { border-color: var(--state-needs, var(--border-strong)); }
  .head { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
  .x { border: none; background: none; color: var(--text-muted); cursor: pointer; font: inherit; min-width: 24px; min-height: 24px; }
  p { margin: 0; line-height: 1.45; color: var(--text-secondary, var(--text-primary)); }
  pre, textarea {
    margin: 0;
    padding: 6px 8px;
    max-height: 9em;
    overflow: auto;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    font-family: var(--font-mono, monospace);
    font-size: inherit;
    color: var(--text-primary);
    background: var(--surface-base);
    border: 1px solid var(--border-strong);
    border-radius: 4px;
  }
  textarea { resize: vertical; }
  .acts { display: flex; flex-wrap: wrap; gap: 8px; }
  .act {
    font: inherit;
    padding: 3px 10px;
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    background: transparent;
    color: var(--text-primary);
    cursor: pointer;
  }
  .main { border-color: var(--accent); font-weight: 600; }
  .act:hover:not(:disabled) { background: var(--surface-hover); }
  .act:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible, textarea:focus-visible { outline: 2px solid var(--focus-ring, var(--accent)); outline-offset: 1px; }
  :global([data-input-mode='touch']) .act, :global(.mobile-typing) .act { min-height: 44px; }
  :global([data-input-mode='touch']) .x, :global(.mobile-typing) .x { min-width: 44px; min-height: 44px; }
</style>
