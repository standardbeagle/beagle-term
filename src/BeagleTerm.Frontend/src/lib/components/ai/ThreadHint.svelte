<!--
  A line above the composer while the user types: this text looks like separate work, and Alt+Enter gives it a thread
  of its own. The chat's host asks its judge once the typing has paused; nothing waits for the answer, and Enter sends
  here as always. Mounted only where the user switched it on, since it sends text not sent yet to the model.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import { askThreadHint, type ChatQueueTarget } from '$lib/stores/chat-queue';

  /** A pause this long means the user has stopped to look at what is typed. */
  const PAUSE_MS = 1000;

  let { target, draft }: { target: ChatQueueTarget | null; draft: string } = $props();

  const text = $derived(draft.trim()); // a space more at the end asks nothing new
  let title = $state<string | null>(null);

  $effect(() => {
    const asked = text;
    title = null;
    if (!asked) return;
    const gone = new AbortController();
    const timer = setTimeout(async () => {
      const chat = untrack(() => target);
      if (!chat) return;
      const outcome = await askThreadHint(chat, asked, gone.signal);
      if (!gone.signal.aborted && outcome.ok) title = outcome.value.title ?? null;
    }, PAUSE_MS);
    return () => { clearTimeout(timer); gone.abort(); };
  });
</script>

<div class="thread-hint-line" role="status">
  {#if title}
    <span class="thread-hint" data-testid="thread-hint">Looks separate: {title}. <kbd>Alt+Enter</kbd> runs it in its own thread.</span>
  {/if}
</div>

<style>
  .thread-hint {
    display: block;
    padding: 0.1rem 0.6rem;
    font-size: calc(11 * var(--px));
    color: var(--text-muted);
    overflow-wrap: anywhere;
  }
</style>
