<script lang="ts">
  /**
   * The permission level of the chat on screen, in its settings (ChatView's `permission` slot): the control, the change
   * on its way, and a refusal in words. The level shown is the one the chat's watch reports.
   */
  import type { AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';
  import type { MobileTransport } from '../transport';
  import { ALLOW_ALL_NEEDS_TERMINAL, canAllowAll, setChatLevel } from '../chat-permission';
  import MobilePermissionLevel from './MobilePermissionLevel.svelte';

  interface Props {
    transport: Pick<MobileTransport, 'request'>;
    chatId: string;
    /** The chat's host (null: this computer). */
    via: string | null;
    level: AcpPermissionLevel;
    scopes: readonly string[];
    disabled: boolean;
    agent?: string;
  }

  let { transport, chatId, via, level, scopes, disabled, agent }: Props = $props();
  let busy = $state(false);
  let error = $state<string | null>(null);
  const allowAll = $derived(canAllowAll(scopes));

  async function change(next: AcpPermissionLevel): Promise<void> {
    busy = true;
    error = null;
    const outcome = await setChatLevel(transport, { sessionId: chatId, sessionManagerId: via }, next);
    busy = false;
    if (!outcome.ok) error = outcome.text;
  }
</script>

<div class="chat-permission" data-testid="chat-permission">
  <span class="label">Permissions</span>
  <MobilePermissionLevel {level} canAllowAll={allowAll} busy={busy || disabled} {agent} onchange={change} />
  {#if error}<p class="error" role="alert" data-testid="chat-permission-error">{error}</p>{/if}
  {#if !allowAll}<p class="note">{ALLOW_ALL_NEEDS_TERMINAL}</p>{/if}
</div>

<style>
  .chat-permission { display: flex; flex-direction: column; gap: 6px; }
  .label, .note { font-size: 14px; color: var(--text-muted); }
  .note, .error { margin: 0; }
  .error { font-size: 14px; color: var(--intent-error, #dc2626); }
</style>
