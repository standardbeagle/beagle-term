<script lang="ts">
  /**
   * The Chats tab: every host's `/acp` agent chats, by project, each with its state ring — the ones waiting on the
   * user first. Tapping one opens it (`ChatView`). Kept fresh while it is on screen (`MobileChats.hold`).
   */
  import { untrack } from 'svelte';
  import ChatRow from './ChatRow.svelte';
  import { groupChats } from '../chat-model';
  import ChatsOff from './ChatsOff.svelte';
  import type { Approvals } from '../approvals';
  import { CHATS_SCOPE, type MobileChats } from '../chats.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';

  interface Props {
    chats: MobileChats;
    scopes: readonly string[];
    /** A routing id's host name (null: this computer). */
    hostName?: (via: string | null) => string | null;
    /** For turning agent chats on from here; and called when that may have changed what this phone may do. */
    approvals?: Approvals | null;
    onscopes?: () => void;
  }

  let { chats, scopes, approvals = null, onscopes, hostName = (via) => (via ? hostLabelOf(via.replace(/^host:/, '')) : null) }: Props = $props();

  const allowed = $derived(scopes.includes(CHATS_SCOPE));
  // Listed while on screen, and only with the scope (the web host refuses the list without it anyway).
  $effect(() => {
    if (!allowed) return;
    return untrack(() => chats.hold());
  });
  const groups = $derived(groupChats(chats.chats));
</script>

<section class="chats" data-testid="mobile-chats" aria-label="Agent chats">
  {#if !allowed}
    <ChatsOff {approvals} {scopes} onchanged={onscopes} />
  {:else}
  {#each chats.errors as e (e)}
    <p class="banner" role="alert" data-testid="mobile-chats-error">{e}</p>
  {/each}
  {#if !groups.length}
    <p class="empty muted">{chats.listed ? 'No agent chats are open. Start one from a project.' : 'Looking…'}</p>
  {/if}
  {#each groups as g (g.key)}
    <div class="group" data-testid="mobile-chat-group">
      <h2>{g.name}{#if g.chats[0] && hostName(g.chats[0].via)}<span class="muted">{' '}· {hostName(g.chats[0].via)}</span>{/if}</h2>
      {#each g.chats as c (c.chatId)}
        <ChatRow chat={c} onopen={() => chats.open({ chatId: c.chatId, via: c.via, agent: c.agent })} />
      {/each}
    </div>
  {/each}
  {/if}
</section>

<style>
  .chats {
    display: flex;
    flex-direction: column;
    gap: 14px;
    padding: 12px 12px 24px;
  }

  .group {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  h2 {
    font-size: 15px;
    font-weight: 650;
    margin: 4px 4px 0;
  }

  .muted {
    color: var(--text-muted);
    font-weight: 400;
  }

  .empty {
    text-align: center;
    margin-top: 32px;
  }

  .banner {
    padding: 10px 12px;
    border-radius: 10px;
    background: var(--surface-raised);
    border: 1px solid var(--border);
    font-size: 14px;
  }
</style>
