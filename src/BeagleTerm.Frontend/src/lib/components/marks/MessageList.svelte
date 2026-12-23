<script lang="ts">
  /**
   * Messages waiting in an agent's mailbox, as the user reads them: who sent each, when, and its text as plain text.
   * The window's popover and the phone's sheet draw this one list. Reading here tells the agent nothing and takes
   * nothing from it; one the agent reads meanwhile stays, and says so.
   */
  import { full } from '$lib/utils/formats.svelte';
  import { ago } from '$lib/utils/review-list';
  import type { ShownMessage } from '$lib/utils/unread-messages';

  interface Props {
    messages: readonly (ShownMessage & { to?: string | null })[];
    now: number;
    loading?: boolean;
    error?: string | null;
  }
  let { messages, now, loading = false, error = null }: Props = $props();
</script>

{#if error}<p class="note err" role="alert">{error}</p>{/if}
{#if messages.length}
  <ul class="messages" data-testid="message-list">
    {#each messages as m ((m.to ?? '') + m.messageId)}
      <li class="message" class:read={m.readSince} data-testid="message" data-message-id={m.messageId} data-read={m.readSince || undefined}>
        <span class="head">
          <span class="from" data-testid="message-from">{m.from}</span>
          {#if m.alert}<span class="kind">alert</span>{/if}
          {#if m.to}<span class="to">to {m.to}</span>{/if}
          {#if m.sentAt !== null}<time class="when" datetime={new Date(m.sentAt).toISOString()} title={full(m.sentAt)}>{ago(new Date(m.sentAt).toISOString(), now)}</time>{/if}
        </span>
        <span class="text">{m.text}</span>
        {#if m.readSince}<span class="state" data-testid="message-read">Read by the agent</span>{/if}
      </li>
    {/each}
  </ul>
{:else if loading}
  <p class="note">Reading the messages…</p>
{:else if !error}
  <p class="note" data-testid="messages-none">Nothing unread: the agent has read its messages.</p>
{/if}

<style>
  .messages { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 8px; }
  .message { display: flex; flex-direction: column; gap: 3px; padding-bottom: 8px; border-bottom: 1px solid var(--border); }
  .message:last-child { border-bottom: none; padding-bottom: 0; }
  .head { display: flex; align-items: baseline; gap: 6px; min-width: 0; }
  .from { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; color: var(--text-primary); }
  .kind { flex: none; padding: 0 5px; border: 1px solid var(--st-needs); border-radius: 8px; font-size: 0.85em; color: var(--text-primary); }
  .to, .when, .state, .note { color: var(--text-muted); }
  .to { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0; }
  .when { flex: none; margin-left: auto; }
  .text { white-space: pre-wrap; overflow-wrap: anywhere; color: var(--text-primary); }
  .message.read .text { color: var(--text-muted); }
  .note { margin: 0; }
  .err { color: var(--accent-red); }
</style>
