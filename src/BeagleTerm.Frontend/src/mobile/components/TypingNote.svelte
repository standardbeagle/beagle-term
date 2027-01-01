<script lang="ts">
  /** Keys that have not arrived: a line under the terminal's title, and what can be done with them behind it. */
  import { untrack } from 'svelte';
  import TypingPanel from '$lib/components/TypingPanel.svelte';
  import { typingWords } from '$lib/terminal/typing-queue-words';
  import type { TerminalViewStore } from '../terminal-view.svelte';

  interface Props {
    typing: TerminalViewStore['typing'];
    /** Whom the keys are for: the agent, else the terminal's name. */
    of: string;
  }

  let { typing, of }: Props = $props();

  const late = $derived(typing.view);
  const lateWords = $derived.by(() => {
    if (!late) return null;
    const words = typingWords(late, of, typing.now);
    return late.why === 'refused' && typing.refusal ? { ...words, detail: `${typing.refusal} ${words.detail}` } : words;
  });
  let lateOpen = $state(false);
  const ask = $derived(late?.why ?? null);
  $effect(() => { lateOpen = !!ask; });
  /** Heard when it means something else, not every second. */
  let lateHeard = $state('');
  const lateMeaning = $derived(lateWords ? `${lateWords.title}|${lateWords.tone}` : '');
  $effect(() => { void lateMeaning; lateHeard = untrack(() => lateWords?.said ?? ''); });
  function onQueue<T>(act: () => T): T {
    const result = act();
    typing.changed();
    return result;
  }
</script>

<span class="heard" role="status" aria-live="polite">{lateHeard}</span>
{#if late && lateWords}
  <div class="late mobile-typing" data-tone={lateWords.tone}>
    <div class="late-line">
      <button type="button" class="late-note" aria-expanded={lateOpen} onclick={() => (lateOpen = !lateOpen)} data-testid="typing-note" data-state={late.state}
        ><span aria-hidden="true">{lateWords.mark}</span> {lateWords.said}{lateWords.age}</button>
      {#if late.thrown}
        <button type="button" class="link" data-testid="typing-undo" onclick={() => onQueue(() => typing.queue.bringBack())}>Undo</button>
        {#if late.state === 'idle'}
          <button type="button" class="link" data-panel-close data-testid="typing-forget" aria-label="Close" onclick={() => onQueue(() => typing.queue.forgetThrown())}>✕</button>
        {/if}
      {/if}
    </div>
    {#if lateOpen}
      <TypingPanel view={late} words={lateWords} onclose={() => (lateOpen = false)}
        letters={(show) => onQueue(() => typing.queue.ask(show))} edit={() => onQueue(() => typing.queue.edit())}
        drafted={(t) => onQueue(() => typing.queue.drafted(t))} edited={(t) => onQueue(() => typing.queue.edited(t))}
        send={() => onQueue(() => typing.queue.sendAnyway())} discard={() => onQueue(() => typing.queue.discard())}
        bringBack={() => onQueue(() => typing.queue.bringBack())} />
    {/if}
  </div>
{/if}

<style>
  .heard { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); white-space: nowrap; }
  .late { flex: none; display: flex; flex-direction: column; gap: 6px; font-size: 14px; }
  .late-line { display: flex; align-items: center; gap: 8px; }
  .late-note {
    flex: 1;
    min-width: 0;
    min-height: 44px;
    padding: 0 12px;
    border-radius: 10px;
    border: 1px solid var(--border-strong);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    text-align: start;
    font-variant-numeric: tabular-nums;
  }
  .late[data-tone='ask'] .late-note { border-color: var(--state-needs); font-weight: 600; }
  .late > :global(.typing-panel) { font-size: 14px; }

  .link {
    min-height: 32px;
    border: none;
    background: transparent;
    color: var(--accent);
    font: inherit;
    font-weight: 600;
  }
</style>
