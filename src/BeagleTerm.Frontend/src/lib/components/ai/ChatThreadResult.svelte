<!--
  What a finished thread leaves in the chat that started it (docs/design/chat-threads.md): its last message, the files
  it changed and the branch they are on. Review changes shows them; Tell this chat has the daemon add two lines to the
  user's next message. Neither merges anything or starts a turn.
-->
<script lang="ts">
  import { chipLabel, type ChatThreadRow } from '$lib/stores/chat-queue';

  interface Props {
    thread: ChatThreadRow;
    onTell: () => void;
    onReview?: () => void;
  }

  let { thread, onTell, onReview }: Props = $props();
  const result = $derived(thread.result!);
  const heading = $derived(result.outcome === 'done' ? 'Finished' : result.outcome === 'failed' ? 'Ended with an error'
    : result.outcome === null ? 'Its turn ended' : 'Stopped');
  const changes = $derived(result.files === null ? `Its work is on branch ${thread.branch}.`
    : result.files === 0 ? 'No files changed.'
    : `${result.files} ${result.files === 1 ? 'file' : 'files'} changed on branch ${thread.branch}. Not merged.`);
</script>

<div class="result" data-outcome={result.outcome} data-testid="chat-thread-result">
  <span class="heading">{heading}</span>
  {#if result.message}
    <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
    <div class="message" role="region" tabindex="0" aria-label={`Last message of ${chipLabel(thread.text, 40)}`}>{result.message}</div>
  {/if}
  <div class="foot">
    <span class="changes" title={result.names.join('\n')}>{changes}</span>
    {#if result.review && onReview}
      <button type="button" class="q-btn" aria-label={`Review changes: ${chipLabel(thread.text, 40)}`} onclick={onReview}>Review changes</button>
    {/if}
    {#if thread.telling}
      <span class="note" role="status">Claude will be told with your next message</span>
    {:else if thread.told}
      <span class="note" role="status">Claude was told</span>
    {:else}
      <button type="button" class="q-btn" aria-label={`Tell this chat: ${chipLabel(thread.text, 40)}`}
        title="Adds two lines about this result to your next message. Sends nothing now." onclick={onTell}>Tell this chat</button>
    {/if}
  </div>
</div>

<style>
  .result { flex-basis: 100%; display: flex; flex-direction: column; gap: 4px; padding: 4px 0 2px 8px; border-left: 2px solid var(--intent-success); }
  .result[data-outcome='failed'] { border-left-color: var(--intent-error); }
  .result:not([data-outcome='failed'], [data-outcome='done']) { border-left-color: var(--border-color); }
  .heading { font-weight: 600; }
  .message { max-height: 8rem; overflow-y: auto; white-space: pre-wrap; overflow-wrap: anywhere; }
  .foot { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  .changes, .note { color: var(--text-muted); }
  .q-btn {
    padding: 1px 8px;
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    font-size: 0.95em;
    cursor: pointer;
  }
  .q-btn:hover { filter: brightness(1.15); }
</style>
