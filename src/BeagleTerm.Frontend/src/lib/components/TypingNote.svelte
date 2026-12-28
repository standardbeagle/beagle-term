<script lang="ts">
  /**
   * Typing that has not arrived: a note in the terminal's own header with how much and since when, and behind it a small panel
   * with the text and what can be done with it (terminal/typing-queue.ts). At normal speed there is no note.
   */
  import { tick, untrack } from 'svelte';
  import { portal } from '$lib/actions/portal';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { typingQueues } from '$lib/stores/typing-queues.svelte';
  import { typingWords } from '$lib/terminal/typing-queue-words';
  import TypingPanel from './TypingPanel.svelte';

  interface Props { processId: string | null | undefined }
  let { processId }: Props = $props();

  const view = $derived(typingQueues.viewOf(processId));
  /** An agent started from a shell is what reads the keys, not the shell the terminal was opened with. */
  const program = $derived((processId && processActivity.get(processId)?.agent) || view?.program || 'the program');
  const words = $derived(view ? typingWords(view, program, Date.now()) : null);

  let open = $state(false);
  /** The user opened it, and did not just have it appear while typing. */
  let asked = false;
  let note: HTMLElement | undefined = $state();
  let at = $state({ top: 0, left: 0 });
  let before: HTMLElement | null = null;

  function show(byUser = false) {
    if (!note) return;
    asked = byUser;
    if (open) return;
    const r = note.getBoundingClientRect();
    at = { top: r.bottom + 4, left: Math.max(8, Math.min(r.left, window.innerWidth - 368)) };
    before = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    open = true;
  }
  function close() {
    open = false;
    const inPanel = document.activeElement === document.body || !!document.activeElement?.closest('[data-typing-panel]');
    if (inPanel && before?.isConnected) before.focus();
  }

  /**
   * The keyboard stays in the terminal while the card is open, so typing goes on. The first Esc closes a card the user opened
   * and does not reach the program, where it would interrupt an agent. One that came by itself takes no key.
   */
  function onkeydowncapture(e: KeyboardEvent) {
    if (e.key !== 'Escape' || !open || !asked || (e.target instanceof Element && e.target.closest('[data-typing-panel]'))) return;
    e.preventDefault();
    e.stopPropagation();
    close();
  }

  // A question shows itself, once, and leaves the keyboard where it is.
  const why = $derived(view?.why ?? null);
  $effect(() => {
    if (why && why !== 'editing' && why !== 'broughtBack') untrack(() => void tick().then(() => show()));
  });
  $effect(() => { if (!view) untrack(() => { if (open) close(); }); });

  /** Heard when it appears and when it means something else, not for every key. */
  let heard = $state('');
  const meaning = $derived(words ? `${words.title}|${words.tone}` : '');
  $effect(() => {
    void meaning;
    heard = untrack(() => (words ? words.said : ''));
  });
</script>

<svelte:window {onkeydowncapture} />
<span class="heard" role="status" aria-live="polite" data-testid="typing-note-heard">{heard}</span>
{#if view && words && processId}
  <span class="typing-note" data-tone={words.tone} bind:this={note}>
    <button type="button" class="note" data-testid="typing-note" data-state={view.state} aria-haspopup="dialog" aria-expanded={open}
      onpointerdown={(e) => { e.stopPropagation(); e.preventDefault(); }} onclick={(e) => { e.stopPropagation(); if (open) close(); else show(true); }}
      title={words.detail}><span aria-hidden="true">{words.mark}</span> <span class="said">{words.said}{words.age}</span></button>
    {#if view.thrown}
      <button type="button" class="undo" data-testid="typing-undo" title="Bring back what was thrown away. Nothing of it goes out until you say so."
        onpointerdown={(e) => { e.stopPropagation(); e.preventDefault(); }}
        onclick={(e) => { e.stopPropagation(); if (typingQueues.bringBack(processId)) show(true); }}>Undo</button>
      {#if view.state === 'idle'}
        <button type="button" class="undo" data-testid="typing-forget" aria-label="Close" title="Close" data-panel-close
          onpointerdown={(e) => { e.stopPropagation(); e.preventDefault(); }}
          onclick={(e) => { e.stopPropagation(); typingQueues.forgetThrown(processId); }}>✕</button>
      {/if}
    {/if}
  </span>
  {#if open}
    <div use:portal data-typing-panel class="float" style:top="{at.top}px" style:left="{at.left}px">
      <TypingPanel {view} {words} onclose={close}
        letters={(show) => typingQueues.showLetters(processId, show)} edit={() => typingQueues.edit(processId)}
        drafted={(t) => typingQueues.drafted(processId, t)} edited={(t) => typingQueues.edited(processId, t)}
        send={() => typingQueues.sendAnyway(processId)} discard={() => typingQueues.discard(processId)}
        bringBack={() => typingQueues.bringBack(processId)} />
    </div>
  {/if}
{/if}

<style>
  .heard { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); white-space: nowrap; }
  .typing-note { display: inline-flex; align-items: center; gap: 4px; min-width: 0; flex: 0 1 auto; }
  .note, .undo {
    font: inherit;
    font-size: calc(11.5 * var(--px));
    line-height: calc(16 * var(--px));
    padding: 0 6px;
    border: 1px solid var(--border-strong);
    border-radius: 3px;
    background: transparent;
    color: var(--fg-secondary);
    cursor: pointer;
    white-space: nowrap;
  }
  .note { display: inline-flex; gap: 4px; min-width: 0; }
  .said { overflow: hidden; text-overflow: ellipsis; font-variant-numeric: tabular-nums; }
  .undo { flex: none; color: var(--fg-primary); }
  [data-tone='waiting'] .note { color: var(--fg-primary); }
  [data-tone='ask'] .note { color: var(--tx-needs); border-color: var(--state-needs); font-weight: 600; }
  .note:hover, .undo:hover { background: var(--surface-hover); }
  .note:focus-visible, .undo:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  :global([data-input-mode='touch']) .note, :global([data-input-mode='touch']) .undo { min-height: 28px; min-width: 36px; }
  .float { position: fixed; z-index: 1000; width: min(360px, calc(100vw - 16px)); }
</style>
