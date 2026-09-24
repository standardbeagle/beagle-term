<script lang="ts">
  /**
   * One card per agent chat the overlay cannot currently reach, of every kind.
   *
   * This used to read `overlay.claude` and `overlay.copilot` — the ACTIVE chat of two kinds — so
   * a desktop's second chat of a kind had no card, /acp had none at all, and when the active
   * chat was backgrounded its siblings vanished with the layer (the switcher lives inside it).
   * The list now comes from the store (`hiddenChats`), and every kind renders through the one
   * card below; a kind differs only by its name and accent.
   */
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import StateRing from '$lib/components/StateRing.svelte';
  import { chatActivityState, chatNeedsClock } from '$lib/stores/ai-chat.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import {
    AGENT_CHAT_KINDS, AGENT_CHAT_KIND_NAME, agentChatLabel,
    type AgentChatKind, type AgentChatSlot
  } from '$lib/stores/desktop-overlay.svelte';

  interface Props {
    onCountChange: (count: number) => void;
  }

  let { onCountChange }: Props = $props();

  const overlayManager = getOverlayManager();

  const KIND_ACCENT: Record<AgentChatKind, string> = {
    claude: 'var(--accent-purple)',
    copilot: 'var(--accent-cyan)',
    acp: 'var(--accent-green)'
  };

  const hidden = $derived(overlayManager.activeOverlay?.hiddenChats() ?? []);
  const groups = $derived(
    AGENT_CHAT_KINDS
      .map((kind) => ({ kind, chats: hidden.filter((s) => s.kind === kind) }))
      .filter((g) => g.chats.length > 0)
  );

  $effect(() => {
    onCountChange(hidden.length);
  });

  // Same clock and state function as the chat's own ring and the switcher tabs.
  $effect(() => {
    if (!hidden.some((s) => chatNeedsClock(s.session))) return;
    return activityClock.acquire();
  });

  function label(slot: AgentChatSlot): string {
    const overlay = overlayManager.activeOverlay;
    const index = overlay ? overlay.chatsOf(slot.kind).findIndex((s) => s.id === slot.id) : 0;
    return agentChatLabel(slot, Math.max(index, 0));
  }

  function restore(slot: AgentChatSlot) {
    overlayManager.activeOverlay?.selectChat(slot.kind, slot.id);
  }

  function close(slot: AgentChatSlot) {
    overlayManager.activeOverlay?.closeChat(slot.kind, slot.id);
  }

  export function closeAll(): void {
    for (const slot of hidden) close(slot);
  }
</script>

{#each groups as group (group.kind)}
  <div class="section-header">
    <span class="section-title">{AGENT_CHAT_KIND_NAME[group.kind]} Sessions</span>
    <span class="section-count">{group.chats.length}</span>
  </div>

  {#each group.chats as slot (slot.id)}
    {@const state = chatActivityState(slot.session, activityClock.now)}
    {@const text = label(slot)}
    {@const preview = slot.session.lastResponse}
    <article
      class="process-card chat-card {group.kind}-card"
      class:running={state === 'working' || state === 'stalled'}
      data-chat-slot={slot.id}
      style="--chat-accent: {KIND_ACCENT[group.kind]}"
    >
      <StateRing {state} announce={false} />
      <div class="card-header">
        <div class="card-info">
          <code class="command">{text}</code>
          <div class="meta">
            <span class="chat-badge">{AGENT_CHAT_KIND_NAME[group.kind]}</span>
            <span class="chat-status-text">{slot.session.status}</span>
          </div>
        </div>

        <button
          type="button"
          class="close-btn"
          onclick={() => close(slot)}
          title="Close {AGENT_CHAT_KIND_NAME[group.kind]} session"
        >
          &times;
        </button>
      </div>

      <div class="card-body">
        <div class="output-toolbar">
          <button
            type="button"
            class="toolbar-btn foreground-btn"
            onclick={() => restore(slot)}
            title="Bring to foreground"
          >
            &#x25B6; Foreground
          </button>
          <button
            type="button"
            class="toolbar-btn danger"
            onclick={() => close(slot)}
            title="Close {AGENT_CHAT_KIND_NAME[group.kind]} session"
          >
            &times; Close
          </button>
        </div>

        {#if preview}
          <div class="output-content chat-preview">
            <div class="chat-last-response">{preview.length > 200 ? preview.slice(0, 200) + '...' : preview}</div>
          </div>
        {/if}
      </div>
    </article>
  {/each}
{/each}

<style>
  .section-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: var(--spacing-xs) var(--spacing-sm);
    margin-top: var(--spacing-sm);
    color: var(--fg-muted);
    font-size: 0.75em;
    text-transform: uppercase;
    letter-spacing: 0.5px;
  }

  .section-header:first-child {
    margin-top: 0;
  }

  .section-title {
    font-weight: 600;
  }

  .section-count {
    background-color: var(--bg-tertiary);
    padding: 1px 6px;
    border-radius: 8px;
  }

  .process-card {
    /* StateRing is absolutely positioned over its host. */
    position: relative;
    background-color: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-left: 3px solid var(--chat-accent);
    border-radius: 6px;
    overflow: hidden;
    transition: border-color 0.15s;
  }

  .process-card:hover {
    border-color: var(--fg-muted);
    border-left-color: var(--chat-accent);
  }

  .chat-badge {
    background-color: var(--chat-accent);
    color: white;
    padding: 0 4px;
    border-radius: 3px;
    font-size: 0.85em;
  }

  .chat-status-text {
    color: var(--fg-muted);
    font-size: 0.9em;
  }

  .process-card.running .chat-status-text {
    color: var(--chat-accent);
  }

  .chat-preview {
    font-size: 0.85em;
    max-height: 120px;
  }

  .chat-last-response {
    color: var(--fg-secondary);
    white-space: pre-wrap;
    word-break: break-word;
    line-height: 1.4;
  }

  .card-header {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    width: 100%;
    padding: var(--spacing-sm) var(--spacing-md);
    background: transparent;
    border: none;
    text-align: left;
    color: var(--fg-primary);
    transition: background-color 0.1s;
  }

  .card-header:hover {
    background-color: var(--bg-hover);
  }

  .card-info {
    flex: 1;
    min-width: 0;
  }

  .command {
    display: block;
    font-family: var(--font-mono);
    font-size: 0.9em;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    color: var(--fg-primary);
  }

  .meta {
    display: flex;
    gap: var(--spacing-sm);
    margin-top: 2px;
    color: var(--fg-muted);
    font-size: 0.8em;
  }

  .close-btn {
    padding: 0 6px;
    background: transparent;
    border: none;
    color: var(--fg-muted);
    font-size: 1.1em;
    cursor: pointer;
    transition: all 0.1s;
    line-height: 1;
  }

  .close-btn:hover {
    color: var(--accent-red);
  }

  .card-body {
    border-top: 1px solid var(--border-color);
  }

  .output-toolbar {
    display: flex;
    justify-content: flex-end;
    gap: var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
  }

  .toolbar-btn {
    padding: 3px 8px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    cursor: pointer;
    transition: all 0.1s;
  }

  .toolbar-btn:hover {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  .toolbar-btn.danger:hover {
    border-color: var(--accent-red);
    color: var(--accent-red);
  }

  .foreground-btn {
    color: white;
    background-color: var(--chat-accent);
    border-color: var(--chat-accent);
  }

  .foreground-btn:hover {
    color: white;
    background-color: color-mix(in srgb, var(--chat-accent) 85%, white);
    border-color: color-mix(in srgb, var(--chat-accent) 85%, white);
  }

  .output-content {
    max-height: 300px;
    overflow-y: auto;
    padding: var(--spacing-sm);
    font-family: var(--font-mono);
    font-size: 0.85em;
    background-color: var(--bg-secondary);
  }
</style>
