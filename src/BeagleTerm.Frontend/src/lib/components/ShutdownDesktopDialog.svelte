<script lang="ts">
  /**
   * Shutting down one desktop, or several at once: what it ends, and Keep. The same dialog as
   * ReplaceServerChoiceDialog, which asks the same kind of thing about a host. Words and sequence are
   * `desktop-shutdown.ts`'s; this only draws a question and returns the answer.
   *
   * When the answer would abandon work that cannot be stopped, Keep holds the focus. Esc is Keep.
   */
  import { untrack } from 'svelte';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import type { ShutdownQuestion } from '$lib/utils/desktop-shutdown';

  interface Props {
    question: ShutdownQuestion;
    onAnswer: (yes: boolean) => void;
  }

  let { question, onAnswer }: Props = $props();

  let keepRef: HTMLButtonElement | undefined = $state();
  let goRef: HTMLButtonElement | undefined = $state();

  $effect(() => {
    const asked = question.forgets ? keepRef : goRef;
    if (!asked) return;
    // The user asked for it, and it comes a moment later, once the host has said what would end: by then a terminal may
    // have the keys. They are taken from it, or Escape and every key after it would go to the program behind the dialog,
    // but Keep has them, so an Enter meant for that program shuts nothing down.
    // The failed claim is dropped too: left waiting, "go to what waits for me" would put the focus on Shut down.
    untrack(() => {
      if (centerFocus.claimDialog(asked)) return;
      centerFocus.releaseDialog(asked);
      keepRef?.focus();
    });
    return () => centerFocus.releaseDialog(asked);
  });

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape') {
      event.preventDefault();
      onAnswer(false);
    }
  }
</script>

<div
  class="overlay"
  onkeydown={handleKeyDown}
  role="dialog"
  aria-modal="true"
  aria-labelledby="shutdown-desktop-title"
  tabindex="-1"
  data-testid="shutdown-desktop-dialog"
  use:focusTrap
>
  <div class="card">
    <h2 id="shutdown-desktop-title">{question.title}</h2>
    {#if question.desktops}
      <ul class="desktops">
        {#each question.desktops as d (d.id)}
          <li data-testid="shutdown-desktop-row"><span class="name">{d.name}</span><span class="detail">{d.detail}</span></li>
        {/each}
      </ul>
    {/if}
    {#each question.lines as line, i (i)}
      <p>{line}</p>
    {/each}
    {#if question.work}
      <ul class="desktops work" aria-label="What ends">
        {#each question.work as w (w.id)}
          <li data-testid="shutdown-work-row"><span class="name">{w.name}</span><span class="detail">{w.detail}</span></li>
        {/each}
      </ul>
    {/if}
    <div class="actions">
      <button bind:this={keepRef} type="button" class="keep-btn" data-testid="shutdown-desktop-keep" onclick={() => onAnswer(false)}>
        Keep
      </button>
      <button bind:this={goRef} type="button" class="go-btn" data-testid="shutdown-desktop-confirm" onclick={() => onAnswer(true)}>
        {question.confirmLabel}
      </button>
    </div>
  </div>
</div>

<style>
  .overlay {
    position: fixed;
    inset: 0;
    z-index: 2000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 480px;
    width: 90%;
    max-height: 85vh;
    overflow-y: auto;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  h2 {
    margin: 0 0 12px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  p {
    margin: 0 0 10px;
    font-size: 0.9em;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  .desktops {
    list-style: none;
    margin: 0 0 12px;
    padding: 4px 10px;
    border: 1px solid var(--border);
    border-radius: 6px;
    max-height: 40vh;
    overflow-y: auto;
  }

  .desktops li {
    display: flex;
    justify-content: space-between;
    gap: 12px;
    padding: 4px 0;
    font-size: 0.85em;
  }

  .name {
    color: var(--text-primary);
    font-weight: 600;
    overflow-wrap: anywhere;
  }

  .detail {
    flex: none;
    color: var(--text-muted);
  }

  /* What an agent is doing can be a sentence: under its name, and it wraps. */
  .work li {
    flex-direction: column;
    gap: 2px;
  }

  .work .detail {
    overflow-wrap: anywhere;
  }

  .actions {
    display: flex;
    flex-wrap: wrap;
    justify-content: flex-end;
    gap: 8px;
    margin-top: 16px;
  }

  button {
    padding: 6px 14px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
    background-color: transparent;
    color: var(--text-primary);
  }

  .keep-btn:hover {
    background-color: var(--surface-hover);
  }

  .go-btn {
    color: var(--intent-error);
    border-color: var(--intent-error);
  }

  .go-btn:hover {
    background-color: color-mix(in srgb, var(--intent-error) 12%, transparent);
  }
</style>
