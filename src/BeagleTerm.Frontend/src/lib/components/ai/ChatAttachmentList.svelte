<script lang="ts">
  /** The files on a chat's next message, above its composer: name, size, how far each is, and what can be done about it. */
  import type { ChatAttachment, ChatAttachments } from '$lib/stores/chat-attachments.svelte';
  import { formatBytes } from '$lib/utils/format-bytes';
  import { count } from '$lib/utils/formats.svelte';

  interface Props {
    attachments: ChatAttachments;
  }
  let { attachments }: Props = $props();

  function stateText(item: ChatAttachment): string {
    switch (item.state) {
      case 'waiting': return `${formatBytes(item.size)} · waiting`;
      case 'sending': return `${count(percent(item))}% of ${formatBytes(item.size)}`;
      case 'reconnecting': return `Connection lost at ${count(percent(item))}%, trying again…`;
      case 'complete': return formatBytes(item.size);
      case 'failed': return item.error ?? 'It could not be sent.';
    }
  }

  const percent = (item: ChatAttachment) => (item.size ? Math.floor((item.sent / item.size) * 100) : 0);
</script>

{#if attachments.items.length || attachments.offered.length || attachments.note}
  <div class="attachments" data-testid="chat-attachments">
    {#if attachments.items.length}
      <ul aria-label="Attached files">
        {#each attachments.items as item (item.id)}
          <li data-testid="chat-attachment" data-state={item.state}>
            <span class="name" title={item.file?.path ?? item.name}>{item.name}</span>
            <span class="state" role={item.state === 'failed' ? 'alert' : undefined}>{stateText(item)}</span>
            {#if item.state === 'failed'}
              <button type="button" class="retry" onclick={() => attachments.retry(item.id)}>Retry</button>
            {/if}
            <button
              type="button"
              class="remove"
              aria-label={item.state === 'complete' || item.state === 'failed' ? `Remove ${item.name}` : `Cancel ${item.name}`}
              title={item.state === 'complete' || item.state === 'failed' ? 'Remove' : 'Cancel'}
              onclick={() => attachments.remove(item.id)}
            >✕</button>
            {#if item.state === 'sending' || item.state === 'reconnecting'}
              <progress max="100" value={percent(item)} aria-label={`Sending ${item.name}`}></progress>
            {/if}
          </li>
        {/each}
      </ul>
    {/if}
    {#if attachments.offered.length}
      <div class="offer" data-testid="chat-attachment-offer">
        <span>{attachments.offered.length === 1 ? 'The clipboard also holds a picture or file.' : `The clipboard also holds ${attachments.offered.length} files.`}</span>
        <button type="button" class="retry" onclick={() => attachments.takeOffer()}>Attach</button>
        <button type="button" class="remove" aria-label="Do not attach it" title="Do not attach it" onclick={() => attachments.offer([])}>✕</button>
      </div>
    {/if}
    {#if attachments.note}
      <div class="note" role="status" data-testid="chat-attachment-note">{attachments.note}</div>
    {/if}
  </div>
{/if}

<style>
  .attachments {
    flex-shrink: 0;
    max-height: 12rem;
    overflow-y: auto;
    padding: var(--spacing-sm) var(--spacing-md) 0;
    background: var(--bg-secondary);
    border-top: 1px solid var(--border-color);
    font-size: 0.85em;
  }

  ul {
    display: flex;
    flex-wrap: wrap;
    gap: 6px;
    margin: 0;
    padding: 0;
    list-style: none;
  }

  li,
  .offer {
    position: relative;
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    max-width: 100%;
    padding: 4px 4px 4px 10px;
    overflow: hidden;
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
  }

  li[data-state='failed'] {
    border-color: var(--intent-error);
  }

  .offer {
    width: fit-content;
    margin-top: 6px;
    border-style: dashed;
  }

  .name {
    max-width: 22rem;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--fg-primary);
  }

  .state,
  .note {
    color: var(--fg-muted);
  }

  .note {
    padding-top: 4px;
  }

  li[data-state='failed'] .state {
    color: var(--fg-primary);
  }

  progress {
    position: absolute;
    left: 0;
    right: 0;
    bottom: 0;
    width: 100%;
    height: 3px;
    appearance: none;
    border: 0;
    background: transparent;
    accent-color: var(--accent-green);
  }

  progress::-webkit-progress-bar {
    background: transparent;
  }

  progress::-webkit-progress-value {
    background: var(--accent-green);
  }

  button {
    font: inherit;
    cursor: pointer;
    border-radius: 4px;
  }

  button:focus-visible {
    outline: 2px solid var(--focus-ring, var(--accent-green));
    outline-offset: 1px;
  }

  .retry {
    padding: 2px 8px;
    color: var(--fg-primary);
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
  }

  .remove {
    padding: 2px 8px;
    color: var(--fg-muted);
    background: transparent;
    border: 0;
  }

  .remove:hover {
    color: var(--fg-primary);
  }
</style>
