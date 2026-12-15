<script lang="ts">
  /** One `/acp` chat in a list: its ring, agent and place, and what it is doing. */
  import StateRing from '$lib/components/StateRing.svelte';
  import { agentName, summaryActivity, type ChatSummary } from '../chat-model';

  interface Props {
    chat: ChatSummary;
    onopen: () => void;
  }

  let { chat, onopen }: Props = $props();

  const ring = $derived(summaryActivity(chat));
  const where = $derived([chat.place?.folder ?? chat.place?.project, chat.place?.branch].filter(Boolean).join(' · '));
  const doing = $derived(
    chat.exited
      ? chat.recovered ? 'Recovered · Resume to continue' : 'Ended'
      : chat.waiting > 0
        ? chat.waiting === 1 ? 'Asks you something' : `${chat.waiting} questions for you`
        : chat.busy ? 'Working' : 'Ready for a prompt'
  );
</script>

<button type="button" class="row" onclick={onopen} data-testid="mobile-chat-row" data-chat-id={chat.chatId} data-state={ring}>
  <StateRing state={ring} announce={false} />
  <span class="text">
    <strong>{agentName(chat.agent)}</strong>{#if where}<span class="where">{` · ${where}`}</span>{/if}
    <span class="doing" data-waiting={chat.waiting > 0 || undefined}>{doing}{chat.attached ? ' · open on a computer' : ''}</span>
  </span>
  {#if chat.permission === 'allow-all'}<span class="allow-all" data-testid="mobile-chat-allow-all">Allow all</span>{/if}
  <span class="chev" aria-hidden="true">›</span>
</button>

<style>
  .row {
    display: flex;
    align-items: center;
    gap: 10px;
    width: 100%;
    min-height: 60px;
    padding: 10px 12px;
    border-radius: 14px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    text-align: left;
  }

  .row[data-state='needs-input'] {
    border-color: var(--intent-warning, var(--accent));
  }

  .text {
    flex: 1;
    min-width: 0;
    overflow: hidden;
  }

  .where {
    color: var(--text-muted);
  }

  .doing {
    display: block;
    font-size: 14px;
    color: var(--text-muted);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .doing[data-waiting] {
    color: var(--text-primary);
    font-weight: 600;
  }

  .allow-all {
    padding: 2px 8px;
    border-radius: 999px;
    background: var(--intent-warning, #b45309);
    color: var(--bg-primary);
    font-size: 12px;
    font-weight: 700;
    white-space: nowrap;
  }

  .chev {
    color: var(--text-muted);
    font-size: 22px;
  }
</style>
