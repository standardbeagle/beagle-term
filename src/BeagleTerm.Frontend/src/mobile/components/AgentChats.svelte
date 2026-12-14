<script lang="ts">
  /**
   * The phone's "Agent chats" list (`agent-chats.svelte.ts`): each running `/acp` chat with its permission level, as
   * a {@link MobilePermissionLevel} control. Shown on the Terminals view only while there are chats. The level shown
   * is always the one the host answered with.
   */
  import { hostLabelOf } from '$lib/utils/host-name';
  import type { AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';
  import { ALLOW_ALL_NEEDS_TERMINAL, chatPlace, type AcpChatRow, type AgentChats } from '../agent-chats.svelte';
  import MobilePermissionLevel from './MobilePermissionLevel.svelte';

  interface Props {
    chats: AgentChats;
    /** The device has Full terminal, which Allow all needs. */
    canAllowAll: boolean;
  }

  let { chats, canAllowAll }: Props = $props();
  const rows = $derived(chats.chats);
  const multiHost = $derived(new Set(rows.map((r) => r.hostKey)).size > 1);
  let errors = $state<Record<string, string>>({});

  async function change(row: AcpChatRow, level: AcpPermissionLevel): Promise<void> {
    const key = `${row.via ?? ''}|${row.sessionId}`;
    const { [key]: _old, ...rest } = errors;
    errors = rest;
    const refused = await chats.setLevel(row, level);
    if (refused) errors = { ...errors, [key]: refused };
  }
</script>

{#if rows.length}
  <section class="chats" data-testid="mobile-agent-chats" aria-label="Agent chats">
    <h2 class="head">Agent chats</h2>
    {#each rows as row (`${row.via ?? ''}|${row.sessionId}`)}
      {@const place = chatPlace(row)}
      <div class="chat" data-testid="mobile-agent-chat" data-session={row.sessionId} data-level={row.level}>
        <div class="title">
          <span class="agent">{row.agent}</span>
          {#if place}<span class="place">{place}</span>{/if}
          {#if multiHost}<span class="place">· {row.hostKey === 'local' ? 'Your computer' : hostLabelOf(row.hostKey, row.hostLabel)}</span>{/if}
          {#if row.waiting}<span class="waiting" data-testid="mobile-agent-chat-waiting">{row.waiting} waiting</span>{/if}
        </div>
        <MobilePermissionLevel level={row.level} {canAllowAll} busy={chats.busy(row)} agent={row.agent}
          onchange={(level) => change(row, level)} />
        {#if errors[`${row.via ?? ''}|${row.sessionId}`]}
          <p class="error" role="alert" data-testid="mobile-agent-chat-error">{errors[`${row.via ?? ''}|${row.sessionId}`]}</p>
        {/if}
      </div>
    {/each}
    {#if !canAllowAll}
      <p class="note" data-testid="mobile-agent-chats-scope">{ALLOW_ALL_NEEDS_TERMINAL}</p>
    {/if}
  </section>
{/if}

<style>
  .chats {
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  .head {
    font-size: 13px;
    font-weight: 700;
    letter-spacing: 0.04em;
    text-transform: uppercase;
    color: var(--text-muted);
  }

  .chat {
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: 12px 14px;
    border-radius: 14px;
    background: var(--surface-raised);
    border: 1px solid var(--border);
  }

  .chat[data-level='allow-all'] {
    border-color: var(--intent-warning, var(--border));
  }

  .title {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    font-size: 15px;
  }

  .agent {
    font-weight: 700;
  }

  .place {
    color: var(--text-muted);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    max-width: 50vw;
  }

  .waiting {
    font-size: 13px;
    font-weight: 600;
    color: var(--intent-warning);
  }

  .error {
    font-size: 14px;
    color: var(--intent-error);
  }

  .note {
    font-size: 13px;
    color: var(--text-muted);
  }
</style>
