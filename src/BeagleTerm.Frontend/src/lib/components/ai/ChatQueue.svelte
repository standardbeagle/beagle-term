<!--
  The prompts an agent chat has queued (design §6.1), as chips between the transcript and the composer.
  It renders the state the daemon sends and turns each click into an op for it — Edit, Remove, Send now,
  Continue, and for an item whose delivery is uncertain, Resend / Discard. It decides nothing itself.
-->
<script lang="ts">
  import ChatThreadResult from './ChatThreadResult.svelte';
  import { chipLabel, waitingCount, type ChatQueueOp, type ChatQueueState, type ChatThreadRow } from '$lib/stores/chat-queue';

  interface Props {
    queue: ChatQueueState;
    /** One op for the daemon. */
    onOp: (op: ChatQueueOp) => void;
    /** The last op the daemon refused, shown until the next one. */
    error?: string | null;
    /** Starts a waiting message in its own thread. Omitted by a provider whose chats have none. */
    onNewThread?: (itemId: string) => void;
    /** Brings a thread's own chat to the front. */
    onShowThread?: (thread: ChatThreadRow) => void;
    /** Shows what a finished thread changed. */
    onReviewThread?: (thread: ChatThreadRow) => void;
  }

  let { queue, onOp, error = null, onNewThread, onShowThread, onReviewThread }: Props = $props();
  const waiting = $derived(waitingCount(queue));

  /** The item being edited and its draft. Component-local: nothing outside the chip reads it. */
  let editingId = $state<string | null>(null);
  let draft = $state('');

  function startEdit(id: string, text: string) {
    editingId = id;
    draft = text;
  }

  function saveEdit() {
    if (!editingId) return;
    const text = draft.trim();
    if (text) onOp({ op: 'edit', itemId: editingId, text });
    editingId = null;
  }

  function editKey(e: KeyboardEvent) {
    if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); saveEdit(); }
    else if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); editingId = null; }
  }

  // An item that left the queue (sent, removed elsewhere) ends its edit.
  $effect(() => {
    if (editingId && !queue.items.some((i) => i.id === editingId)) editingId = null;
  });
</script>

{#if queue.items.length > 0 || queue.threads.length > 0 || error}
  <section class="chat-queue" aria-label="Queued prompts" data-testid="chat-queue">
    {#if waiting > 0}
      <div class="queue-head">
        <span class="queue-count">{queue.paused ? `${waiting} ${waiting === 1 ? 'prompt' : 'prompts'} waiting` : `${waiting} queued`}</span>
        {#if queue.paused}
          <span class="queue-paused" role="status" data-testid="chat-queue-paused">{queue.paused}</span>
          {#if queue.canSendUnsaved}
            <button type="button" class="q-btn" onclick={() => onOp({ op: 'sendUnsaved' })} data-testid="chat-queue-send-unsaved"
              title="Sends without saving first, until saving works again. After a restart, a prompt sent this way can be listed again.">Send anyway</button>
          {/if}
          <button type="button" class="q-btn" onclick={() => onOp({ op: 'resume' })} data-testid="chat-queue-resume">Continue</button>
        {:else if queue.heldForUpgrade}
          <span class="queue-paused" role="status">Waiting for the session server update</span>
        {/if}
      </div>
    {/if}
    {#if queue.canSendUnsaved}
      <p class="queue-paused queue-unsaved" role="status" data-testid="chat-queue-not-saved">
        Not saved: {queue.saveProblem ?? 'the file could not be written'}. BeagleTerm keeps trying.
        Send anyway doesn't wait for that; after a restart, check for prompts that are missing or listed again.
      </p>
    {:else if queue.notSaved && queue.items.length > 0}
      <p class="queue-paused queue-unsaved" role="status" data-testid="chat-queue-not-saved">
        These prompts aren't saved to disk yet{queue.saveProblem ? ` (${queue.saveProblem})` : ''}, so a restart would lose them. BeagleTerm keeps trying.
      </p>
    {/if}
    <ul class="queue-items">
      {#each queue.items as item (item.id)}
        {@const suggested = item.state === 'queued' && onNewThread ? item.suggested : undefined}
        <li class="chip" class:suggested data-state={item.state} data-testid="chat-queue-item">
          {#if editingId === item.id}
            <textarea
              class="chip-edit"
              aria-label="Edit queued prompt"
              bind:value={draft}
              onkeydown={editKey}
              rows="2"
            ></textarea>
            <button type="button" class="q-btn" onclick={saveEdit}>Save</button>
            <button type="button" class="q-btn" onclick={() => (editingId = null)}>Cancel</button>
          {:else}
            <span class="chip-text" title={item.text}>{chipLabel(item.text)}</span>
            {#if item.state === 'uncertain'}
              <span class="chip-note" role="status">Delivery uncertain</span>
              <button type="button" class="q-btn" onclick={() => onOp({ op: 'resend', itemId: item.id })}>Resend</button>
              <button type="button" class="q-btn" onclick={() => onOp({ op: 'discard', itemId: item.id })}>Discard</button>
            {:else if item.state === 'moving'}
              <span class="chip-note" role="status">
                {item.auto ? `Looks separate: ${item.auto}. ` : ''}{item.waiting ? `Starts its own thread when there is room: ${item.waiting}` : 'Starting its own thread…'}
              </span>
              <button type="button" class="q-btn" aria-label={`Undo: ${chipLabel(item.text, 40)}`}
                onclick={() => onOp({ op: 'threadUndo', itemId: item.id })}>Undo</button>
            {:else if item.state === 'dispatching' || queue.interrupting === item.id}
              <span class="chip-note" role="status">Sending…</span>
            {:else}
              {#if suggested}
                <span class="chip-note" role="status">Looks separate: {suggested}</span>
              {/if}
              <button type="button" class="q-btn" aria-label={`Edit: ${chipLabel(item.text, 40)}`}
                onclick={() => startEdit(item.id, item.text)}>Edit</button>
              <button type="button" class="q-btn" aria-label={`Remove: ${chipLabel(item.text, 40)}`}
                onclick={() => onOp({ op: 'remove', itemId: item.id })}>Remove</button>
              <button type="button" class="q-btn" aria-label={`Send now: ${chipLabel(item.text, 40)}`}
                onclick={() => onOp({ op: 'sendNow', itemId: item.id })}>Send now</button>
              {#if onNewThread}
                <button type="button" class="q-btn" aria-label={`New thread: ${chipLabel(item.text, 40)}`}
                  title="Run this in its own chat, with its own copy of the project"
                  onclick={() => onNewThread(item.id)}>New thread</button>
              {/if}
              {#if suggested}
                <button type="button" class="q-btn" aria-label={`Keep here: ${chipLabel(item.text, 40)}`}
                  title="Sends it in this chat when its turn comes"
                  onclick={() => onOp({ op: 'keepHere', itemId: item.id })}>Keep here</button>
              {/if}
            {/if}
          {/if}
        </li>
      {/each}
    </ul>
    {#if queue.threads.length > 0}
      <ul class="queue-items threads" aria-label="Threads of this chat">
        {#each queue.threads as thread (thread.id)}
          <li class="chip" data-testid="chat-thread">
            <span class="chip-note">In its own thread:</span>
            <span class="chip-text" title={`${thread.text}\n\nBranch ${thread.branch}`}>{chipLabel(thread.text)}</span>
            {#if thread.uncommitted > 0}
              <span class="chip-note">without your {thread.uncommitted} uncommitted {thread.uncommitted === 1 ? 'file' : 'files'}</span>
            {/if}
            {#if onShowThread}
              <button type="button" class="q-btn" aria-label={`Open: ${chipLabel(thread.text, 40)}`}
                onclick={() => onShowThread(thread)}>Open</button>
            {/if}
            <button type="button" class="q-btn" aria-label={`Stop and send here: ${chipLabel(thread.text, 40)}`}
              title={`Stops the thread and puts the message back here. Its work stays on the branch ${thread.branch}.`}
              onclick={() => onOp({ op: 'threadBack', itemId: thread.id })}>Stop and send here</button>
            <button type="button" class="q-btn" aria-label={`Hide: ${chipLabel(thread.text, 40)}`}
              title="Takes the thread off this list. It runs on."
              onclick={() => onOp({ op: 'threadHide', itemId: thread.id })}>Hide</button>
            {#if thread.result}
              <ChatThreadResult {thread} onTell={() => onOp({ op: 'threadTell', itemId: thread.id })}
                onReview={onReviewThread ? () => onReviewThread(thread) : undefined} />
            {/if}
          </li>
        {/each}
      </ul>
    {/if}
    {#if error}
      <div class="queue-error" role="alert" data-testid="chat-queue-error">{error}</div>
    {/if}
  </section>
{/if}

<style>
  .chat-queue {
    display: flex;
    flex-direction: column;
    gap: 4px;
    margin: 0 var(--spacing-sm);
    padding: 4px 6px;
    border-top: 1px solid var(--border-color);
    font-size: 0.8em;
    flex-shrink: 0;
  }
  .queue-head { display: flex; align-items: center; gap: 8px; color: var(--text-muted); }
  .queue-paused { color: var(--intent-warning); }
  .queue-items { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 3px; max-height: 9rem; overflow-y: auto; }
  .queue-items.threads { max-height: 16rem; }
  .threads .chip { flex-wrap: wrap; }
  .chip {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 3px 6px;
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background: var(--bg-secondary);
    color: var(--text-primary);
  }
  .chip.suggested { flex-wrap: wrap; border-color: var(--accent-blue); }
  .chip[data-state='uncertain'] { border-color: var(--intent-warning); }
  .chip-text { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .chip-note { color: var(--text-muted); font-style: italic; }
  .chip-edit {
    flex: 1;
    resize: vertical;
    background: var(--bg-tertiary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    font: inherit;
  }
  .queue-unsaved { margin: 0; }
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
  .queue-error { color: var(--intent-error); }
</style>
