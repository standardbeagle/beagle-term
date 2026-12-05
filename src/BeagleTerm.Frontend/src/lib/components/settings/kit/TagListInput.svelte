<!--
  A short list of words as removable chips plus one text box to add another (Settings → Secrets'
  aliases). Enter, a comma or a space commits what is typed; Backspace in an empty box removes
  the last chip. What is typed but not yet committed is `pending`, bound by the caller, so a Save
  pressed with text still in the box can keep it rather than silently dropping it.
-->
<script lang="ts">
  interface Props {
    values: string[];
    pending: string;
    /** The input's id and description, from the surrounding Field. */
    id: string;
    describedBy?: string;
    invalid?: boolean;
    /** What a chip's remove button says, e.g. "alias" → "Remove alias X". */
    noun: string;
    placeholder?: string;
    max?: number;
    /** Normalises a typed word (trim); a word it returns empty is not added. */
    clean?: (word: string) => string;
  }

  let {
    values = $bindable(),
    pending = $bindable(),
    id,
    describedBy,
    invalid = false,
    noun,
    placeholder = '',
    max = Infinity,
    clean = (w) => w.trim(),
  }: Props = $props();

  let input: HTMLInputElement | undefined = $state();
  const full = $derived(values.length >= max);

  /** Adds each committed word not already present; leaves anything after the last separator typed. */
  function commit(text: string, all: boolean) {
    const parts = text.split(/[\s,]+/);
    const rest = all ? '' : (parts.pop() ?? '');
    const next = [...values];
    for (const part of parts) {
      const word = clean(part);
      if (word && !next.includes(word) && next.length < max) next.push(word);
    }
    if (all) {
      const word = clean(rest);
      if (word && !next.includes(word) && next.length < max) next.push(word);
    }
    if (next.length !== values.length) values = next;
    pending = all ? '' : rest;
    // Typing and committing can land in one flush, leaving `pending` where it was rendered last
    // (empty), so Svelte would not touch the box: clear it here.
    if (input) input.value = pending;
  }

  function onInput(e: Event) {
    const text = (e.currentTarget as HTMLInputElement).value;
    if (/[\s,]/.test(text)) commit(text, false);
    else pending = text;
  }

  function onKeydown(e: KeyboardEvent) {
    if (e.key === 'Enter') {
      // Enter adds the word; it must not submit the editor's form with the word half-entered.
      e.preventDefault();
      if (pending.trim()) commit(pending, true);
    } else if (e.key === 'Backspace' && pending === '' && values.length > 0) {
      e.preventDefault();
      values = values.slice(0, -1);
    }
  }

  function remove(word: string) {
    values = values.filter((v) => v !== word);
    input?.focus();
  }
</script>

<div class="tag-list" class:invalid>
  {#each values as word (word)}
    <span class="sk-chip tag">
      <code>{word}</code>
      <button type="button" class="remove" aria-label={`Remove ${noun} ${word}`} title={`Remove ${word}`}
        onclick={() => remove(word)}>×</button>
    </span>
  {/each}
  <input
    bind:this={input}
    {id}
    class="sk-input mono tag-input"
    value={pending}
    placeholder={full ? '' : placeholder}
    disabled={full && pending === ''}
    autocomplete="off"
    spellcheck="false"
    aria-describedby={describedBy}
    aria-invalid={invalid}
    oninput={onInput}
    onkeydown={onKeydown}
    onblur={() => { if (pending.trim()) commit(pending, true); }}
  />
</div>

<style>
  .tag-list { display: flex; flex-wrap: wrap; align-items: center; gap: 4px; }
  .tag { gap: 4px; }
  .tag code { font-size: 1em; }
  .remove {
    border: none;
    background: none;
    padding: 0 2px;
    line-height: 1;
    cursor: pointer;
    color: var(--text-muted);
    font-size: 1.1em;
  }
  .remove:hover, .remove:focus-visible { color: var(--text-primary); }
  .tag-input { flex: 1; min-width: 9rem; }
</style>
