<script lang="ts">
  /**
   * A running command's question, drawn inline in its block (`consolePrompts`, ConsolePromptBroker on the daemon):
   * Read-Host, Get-Credential, -Confirm, PromptForChoice, a missing mandatory parameter.
   *
   * Enter answers; Esc or Ctrl+C cancels, which stops the command ("Cancelled by user at the prompt."). A masked
   * field's value is read from its input when it is sent and the input is cleared at once: it is never held in
   * component state, the store, or the block's outputs.
   */
  import { tick } from 'svelte';
  import { consolePrompts, type ConsolePromptField } from '$lib/stores/console-prompts.svelte';

  interface Props {
    promptId: string;
  }

  let { promptId }: Props = $props();

  const prompt = $derived(consolePrompts.get(promptId));
  const open = $derived(prompt?.state === 'open' || prompt?.state === 'sending');
  const busy = $derived(prompt?.state === 'sending');
  /**
   * A single choice among many, or among long labels (the smart cd's `zi`: one directory per row), is drawn as a list
   * with each row's help beside it and Up/Down to move; a short question (-Confirm's Yes/No) stays a row of buttons.
   */
  const asList = $derived(
    prompt?.kind === 'choice' && !prompt.multipleChoice &&
      ((prompt.choices?.length ?? 0) > 3 || (prompt.choices ?? []).some((c) => choiceLabel(c.label).length > 24))
  );

  /** Plain fields' text; masked fields are read from their inputs only (see the component remarks). */
  let plain = $state<Record<string, string>>({});
  // Element refs only (never values): $state so the bind:this writes are tracked, as Svelte requires.
  const inputs: Record<string, HTMLInputElement | HTMLTextAreaElement | null> = $state({});
  let picked = $state<number[]>([]);
  let root = $state<HTMLElement | null>(null);
  let seeded = false;

  $effect(() => {
    const p = prompt;
    if (!p || seeded) return;
    seeded = true;
    const initial: Record<string, string> = {};
    for (const f of p.fields) if (!f.secure && f.defaultValue) initial[f.name] = f.defaultValue;
    plain = initial;
    picked = [...(p.defaultChoices ?? [])];
    // The question takes the keyboard, as a console's prompt does: what the user types next is its answer.
    void tick().then(() => {
      const first = root?.querySelector<HTMLElement>('input, textarea, button.choice');
      first?.focus();
    });
  });

  function label(f: ConsolePromptField): string {
    return f.label || (prompt?.fields.length === 1 ? 'Input' : f.name);
  }

  function choiceLabel(l: string): string {
    return l.replace(/&(.)/, '$1');
  }

  function hotkey(l: string): string | undefined {
    const m = /&(.)/.exec(l);
    return m ? m[1].toLowerCase() : undefined;
  }

  function submitFields(): void {
    const p = prompt;
    if (!p || p.state !== 'open') return;
    const values: Record<string, string> = {};
    for (const f of p.fields) {
      if (f.secure) {
        const el = inputs[f.name];
        values[f.name] = el?.value ?? '';
        if (el) el.value = '';
      } else {
        values[f.name] = plain[f.name] ?? '';
      }
    }
    void consolePrompts.answer(promptId, values);
  }

  function submitChoice(indexes: number[]): void {
    if (prompt?.state !== 'open') return;
    void consolePrompts.choose(promptId, indexes);
  }

  function cancel(): void {
    for (const el of Object.values(inputs)) if (el) el.value = '';
    void consolePrompts.cancel(promptId);
  }

  function onKeydown(e: KeyboardEvent): void {
    // The prompt owns these keys while it is open: nothing behind it (the console input, the desktop's
    // shortcuts) may act on an answer being typed.
    e.stopPropagation();
    if (e.key === 'Escape' || (e.ctrlKey && !e.shiftKey && e.key.toLowerCase() === 'c' && !hasSelection())) {
      e.preventDefault();
      cancel();
      return;
    }
    if (prompt?.kind === 'choice') {
      if (e.key === 'Enter' && !prompt.multipleChoice) return; // the focused button answers
      if (e.key === 'Enter' && prompt.multipleChoice) { e.preventDefault(); submitChoice(picked); return; }
      if (asList && (e.key === 'ArrowDown' || e.key === 'ArrowUp')) {
        e.preventDefault();
        moveFocus(e.key === 'ArrowDown' ? 1 : -1);
        return;
      }
      if (!prompt.multipleChoice && e.key.length === 1 && !e.ctrlKey && !e.metaKey && !e.altKey) {
        const i = (prompt.choices ?? []).findIndex((c) => hotkey(c.label) === e.key.toLowerCase());
        if (i >= 0) { e.preventDefault(); submitChoice([i]); }
      }
      return;
    }
    const target = e.target as HTMLElement | null;
    if (e.key === 'Enter' && !(target instanceof HTMLTextAreaElement && !e.ctrlKey)) {
      e.preventDefault();
      submitFields();
    }
  }

  function hasSelection(): boolean {
    return (window.getSelection()?.toString() ?? '') !== '';
  }

  function moveFocus(step: number): void {
    const rows = [...(root?.querySelectorAll<HTMLElement>('button.choice') ?? [])];
    if (rows.length === 0) return;
    const at = rows.indexOf(document.activeElement as HTMLElement);
    rows[(at + step + rows.length) % rows.length]?.focus();
  }

  function toggle(i: number): void {
    picked = picked.includes(i) ? picked.filter((x) => x !== i) : [...picked, i];
  }
</script>

{#if prompt}
  <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
  <div
    class="console-prompt"
    class:closed={!open}
    data-testid="console-prompt"
    data-prompt-kind={prompt.kind}
    data-prompt-state={prompt.state}
    role="group"
    aria-label={prompt.caption ?? 'The command is asking for input'}
    bind:this={root}
    onkeydown={onKeydown}
  >
    {#if !open}
      <pre class="display" data-testid="console-prompt-display">{prompt.display ?? ''}</pre>
    {:else}
      {#if prompt.caption}<div class="caption">{prompt.caption}</div>{/if}
      {#if prompt.message}<div class="message">{prompt.message}</div>{/if}
      {#if prompt.kind === 'choice'}
        <div class="choices" class:list={asList} role={asList ? 'listbox' : undefined} data-testid="console-prompt-choices">
          {#each prompt.choices ?? [] as choice, i (i)}
            {#if prompt.multipleChoice}
              <label class="multi" title={choice.helpMessage ?? ''}>
                <input type="checkbox" checked={picked.includes(i)} disabled={busy} onchange={() => toggle(i)} />
                {choiceLabel(choice.label)}
              </label>
            {:else}
              <button
                type="button"
                class="choice"
                class:default={(prompt.defaultChoices ?? []).includes(i)}
                data-testid="console-prompt-choice"
                title={choice.helpMessage ?? ''}
                role={asList ? 'option' : undefined}
                aria-selected={asList ? (prompt.defaultChoices ?? []).includes(i) : undefined}
                disabled={busy}
                onclick={() => submitChoice([i])}
              >{#if asList}<span class="choice-label">{choiceLabel(choice.label)}</span>{#if choice.helpMessage}<span
                    class="choice-help">{choice.helpMessage}</span>{/if}{:else}{choiceLabel(choice.label)}{/if}</button>
            {/if}
          {/each}
          {#if prompt.multipleChoice}
            <button type="button" class="submit" disabled={busy} onclick={() => submitChoice(picked)}>OK</button>
          {/if}
        </div>
      {:else}
        <form class="fields" onsubmit={(e) => { e.preventDefault(); submitFields(); }}>
          {#each prompt.fields as field (field.name)}
            <label class="field">
              <span class="label">{label(field)}:</span>
              {#if field.secure}
                <input
                  type="password"
                  autocomplete="off"
                  spellcheck="false"
                  data-testid="console-prompt-secure"
                  disabled={busy}
                  bind:this={inputs[field.name]}
                />
              {:else if field.isList}
                <textarea
                  rows="3"
                  spellcheck="false"
                  placeholder="One value per line; Ctrl+Enter to send"
                  disabled={busy}
                  bind:value={plain[field.name]}
                  bind:this={inputs[field.name]}
                ></textarea>
              {:else}
                <input
                  type="text"
                  autocomplete="off"
                  spellcheck="false"
                  data-testid="console-prompt-input"
                  disabled={busy}
                  bind:value={plain[field.name]}
                  bind:this={inputs[field.name]}
                />
              {/if}
              {#if field.helpMessage}<span class="help">{field.helpMessage}</span>{/if}
            </label>
          {/each}
          <div class="actions">
            <button type="submit" class="submit" data-testid="console-prompt-submit" disabled={busy}>Enter</button>
            <button type="button" class="cancel" data-testid="console-prompt-cancel" disabled={busy} onclick={cancel}>Cancel</button>
          </div>
        </form>
      {/if}
      {#if prompt.error}<div class="error" role="alert">{prompt.error}</div>{/if}
    {/if}
  </div>
{/if}

<style>
  .console-prompt {
    margin: var(--spacing-xs) 0;
    padding: var(--spacing-xs) var(--spacing-sm);
    border-left: 2px solid var(--accent-blue);
    background-color: color-mix(in srgb, var(--accent-blue) 8%, var(--bg-primary));
    border-radius: 2px;
    font-family: var(--font-mono, monospace);
  }
  .console-prompt.closed {
    border-left-color: var(--border-color);
    background: transparent;
    padding: 0;
  }
  .display { margin: 0; white-space: pre-wrap; word-break: break-word; color: var(--fg-primary); }
  .caption { font-weight: 600; }
  .message { margin-bottom: var(--spacing-xs); white-space: pre-wrap; }
  .fields { display: flex; flex-direction: column; gap: 4px; }
  .field { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
  .label { white-space: pre-wrap; }
  .field input, .field textarea {
    flex: 1;
    min-width: 12em;
    font: inherit;
    color: var(--fg-primary);
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 1px 4px;
  }
  .field input:focus, .field textarea:focus { outline: 1px solid var(--focus-ring); }
  .help { width: 100%; font-size: 0.85em; opacity: 0.75; }
  .actions, .choices { display: flex; gap: 6px; flex-wrap: wrap; align-items: center; }
  button {
    font: inherit;
    font-size: 0.9em;
    color: var(--fg-primary);
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 0 8px;
    cursor: pointer;
  }
  button:hover:not(:disabled) { border-color: var(--accent); }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  button:disabled { opacity: 0.6; cursor: default; }
  .choice.default { border-color: var(--accent-blue); }
  .choices.list { flex-direction: column; align-items: stretch; flex-wrap: nowrap; gap: 2px; max-height: 16em; overflow-y: auto; }
  .choices.list .choice { display: flex; gap: 12px; align-items: baseline; text-align: left; padding: 2px 8px; }
  .choice-label { font-family: var(--font-mono, monospace); white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .choice-help { margin-left: auto; font-size: 0.85em; opacity: 0.7; white-space: nowrap; }
  .multi { display: flex; align-items: center; gap: 4px; }
  .error { color: var(--tx-error); margin-top: 4px; }
</style>
