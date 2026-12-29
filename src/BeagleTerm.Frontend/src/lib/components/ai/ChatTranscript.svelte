<script lang="ts">
  /**
   * A chat's transcript, whichever agent it is with: the messages laid out around the daemon's turn folds, painted at
   * the user's refresh rate, following the end while the reader is there, and with its links and code answering clicks.
   */
  import { onMount, tick, untrack, type Snippet } from 'svelte';
  import { time } from '$lib/utils/formats.svelte';
  import { copyClickedCode, handleMarkdownClick } from '$lib/utils/markdown-actions';
  import { linkedText, pathLinkFromEvent, resolveAgentPath } from '$lib/utils/agent-path-links';
  import { linkMenu, menuPoint } from '$lib/stores/link-open.svelte';
  import { saveToComputer } from '$lib/utils/save-local';
  import { copyText } from '$lib/utils/terminal-copy';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  // marked + KaTeX load on first use, not at app start; until then replies render as plain text.
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import { attachStickToBottom, type StickToBottom } from '$lib/utils/stick-to-bottom';
  import { getChatPaneControls } from '../chat-pane-context';
  import TurnFold from './TurnFold.svelte';
  import { layoutTranscript, type FoldRowDetail } from '$lib/stores/chat-turn-fold';
  import { chatRefresh } from '$lib/stores/chat-refresh.svelte';
  import { createPacer } from '$lib/utils/paced-value';
  import { pageVisibility } from '$lib/stores/page-visibility.svelte';
  import { splitBrief } from '$lib/utils/project-brief';
  import ProjectBriefLine from '../ProjectBrief.svelte';
  import type { AiChatProviderConfig } from '../AiChat.svelte';
  import type { AiChatSession, ChatMessage } from '$lib/stores/ai-chat.svelte';

  interface Props {
    session: AiChatSession;
    provider: AiChatProviderConfig;
    /** The tool the agent runs now, shown under the messages. */
    activeTool: { name: string; args: string } | null;
    /** The whole chat's element: nothing is painted while it cannot be seen. */
    chatRoot: HTMLElement | undefined;
    /** The host the agent runs on: a localhost address or a file in its output is that host's. */
    hostId: string | undefined;
    /** The folder the agent works in, which its relative paths start from. */
    agentDir: string | null | undefined;
    onInsertCommand?: (command: string) => void;
    /** Extra content after messages (reasoning block, compaction indicator). */
    messagesExtra?: Snippet;
    /** What this provider shows under a work-fold row (an ACP agent's terminals). */
    foldRowDetail?: FoldRowDetail;
    /** More to do in a chat nobody has written in yet. */
    emptyExtra?: Snippet;
  }

  let { session, provider, activeTool, chatRoot, hostId, agentDir, onInsertCommand, messagesExtra, foldRowDetail, emptyExtra }: Props = $props();

  // Set when the chat is a desktop process's pane (ChatPaneSlot); absent in any other host.
  const pane = getChatPaneControls();

  let messagesRef: HTMLDivElement;

  /**
   * What the transcript shows: `session.messages`, paced (chat-refresh.svelte.ts, paced-value.ts). A streaming
   * answer repaints at most at the user's refresh rate; any other change (a new message, the end of a turn) is
   * shown at once; and a panel nobody can see — minimized, on a hidden desktop, scrolled off — paints nothing until
   * it can be seen, then catches up in one paint.
   */
  let shownMessages = $state.raw<ChatMessage[]>(untrack(() => session.messages));
  const pacer = createPacer<ChatMessage[]>((messages) => { shownMessages = messages; });
  $effect(() => {
    const messages = session.messages;
    pacer.push(messages, !messages[messages.length - 1]?.isStreaming);
  });

  let onScreen = $state(true);
  $effect(() => {
    if (!chatRoot || typeof IntersectionObserver === 'undefined') return;
    const seen = new IntersectionObserver((entries) => { onScreen = entries[entries.length - 1]?.isIntersecting ?? true; });
    seen.observe(chatRoot);
    return () => seen.disconnect();
  });

  $effect(() => {
    pacer.configure({ intervalMs: chatRefresh.current.intervalMs, visible: onScreen && pageVisibility.visible });
  });

  $effect(() => () => pacer.dispose());

  /** The transcript laid out around the daemon's turn folds (chat-turn-fold.ts). */
  const transcript = $derived(layoutTranscript(shownMessages, session.turnFolds));

  // Started as the chat is created, so it is usually in before the first reply is.
  void markdownRenderer.ensure();

  // Stick to the end while the reader is there (stick-to-bottom.ts). It follows the transcript's
  // SIZE — streamed text, tool rows, folds, late-laying-out markdown, a replay — not "a message
  // arrived", and stops while the reader has scrolled up; the button below brings them back.
  let stick: StickToBottom | null = null;
  let followingEnd = $state(true);
  let unseenOutput = $state(false);

  // A prompt the user sent always jumps to the end, whichever path added it (Enter, a queue, a
  // one-shot command). Seeded with the last one at mount so a remount restores rather than jumps.
  let lastUserMessageId = untrack(() =>
    [...session.messages].reverse().find(m => m.role === 'user')?.id);
  $effect(() => {
    const last = session.messages[session.messages.length - 1];
    if (last?.role !== 'user' || last.id === lastUserMessageId) return;
    lastUserMessageId = last.id;
    tick().then(() => stick?.jumpToEnd());
  });

  // The latest assistant message content is a pure derivation of session.messages.
  const lastResponse = $derived(
    [...shownMessages].reverse().find(m => m.role === 'assistant')?.content ?? ''
  );

  // Genuine side-effect: mirror the derived preview into the shared session store,
  // which the dock's chat card (DockChatCard) (and every updateStatus caller) reads via
  // session.lastResponse. The store lives outside this component, so a $derived
  // alone cannot keep it in sync.
  $effect(() => {
    session.updateStatus(session.status, lastResponse);
  });

  /** The file a path link names on the agent's host: relative to the folder the host says the agent works in. */
  function fileOf(link: { path: string; cwd?: string }): string {
    return resolveAgentPath(link.path, link.cwd ?? agentDir);
  }

  /** A click (Shift or the middle button: in a panel beside the chat) on a path link anywhere in the transcript, as in a terminal. */
  function onPathClick(event: MouseEvent) {
    const link = pathLinkFromEvent(event);
    if (!link || event.button > 1) return;
    event.preventDefault();
    pane?.openPath(fileOf(link), event.shiftKey || event.button === 1 ? 'panel' : 'viewer');
  }

  function onPathMenu(event: MouseEvent) {
    const link = pathLinkFromEvent(event);
    if (!link || !pane) return;
    event.preventDefault();
    const at = { ...(link.line !== undefined ? { line: link.line } : {}), ...(link.column !== undefined ? { column: link.column } : {}) };
    const path = fileOf(link);
    linkMenu.showPath({ kind: 'path', path: link.path, ...at }, {
      surface: { surface: 'desktop', canType: false, hasOverlays: true, hasPanels: true, canSave: !!hostId },
      perform: async (action) => {
        switch (action) {
          case 'open-viewer': return pane.openPath(path);
          case 'open-viewer-panel': return pane.openPath(path, 'panel');
          case 'open-folder-panel': return pane.openPath(path, 'folder');
          case 'open-editor': return pane.openPath(path, 'editor', at);
          case 'copy-path': await copyText(link.path); return;
          case 'save-local': {
            const saved = await saveToComputer({ path }, hostId);
            if (saved) notificationStore.showToast('Saved to this computer', saved, 'success');
          }
        }
      }
    }, menuPoint(event, link.el), link.el);
  }

  function onContentClick(event: MouseEvent) {
    const result = handleMarkdownClick(event);
    if (!result) return;
    if (result.action === 'copy') {
      void copyClickedCode(event);
    } else if (result.action === 'insert') {
      onInsertCommand?.(result.code);
    }
  }

  function formatTime(date: Date): string {
    return time(date.getTime());
  }

  onMount(() => {
    if (messagesRef) {
      stick = attachStickToBottom(messagesRef, (s) => {
        followingEnd = s.following;
        unseenOutput = s.unseen;
      });
    }

    tick().then(() => {
      // A saved position is a reader who had scrolled up (one following the end saves 0);
      // anything else — opening, reattaching, a replay — lands at the end.
      if (session.scrollTop > 0) stick?.restore(session.scrollTop);
      else stick?.jumpToEnd();
    });

    return () => {
      if (messagesRef) {
        // 0 means "follow the end"; a reader scrolled up keeps their place (at least 1).
        session.scrollTop = stick?.following ? 0 : Math.max(1, messagesRef.scrollTop);
      }
      stick?.dispose();
      stick = null;
    };
  });
</script>

<!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
<div class="messages" bind:this={messagesRef} data-session-manager-id={hostId}
  onclick={onPathClick} onauxclick={onPathClick} oncontextmenu={onPathMenu}>
  <!-- Laid out around each turn's work fold (design §4.6, D17: your message, the work, the answer).
       The daemon reduced the turns; layoutTranscript only places what it sent. -->
  {#each transcript as item (item.kind === 'fold' ? 'fold:' + item.key : item.message.id)}
    {#if item.kind === 'fold'}
      <div class="message turn-fold-slot">
        <TurnFold
          fold={item.fold}
          folded={item.folded}
          open={!!session.openFolds[item.key]}
          onToggle={() => session.toggleFold(item.key)}
          live={session.isProcessing}
          rowDetail={foldRowDetail}
        />
      </div>
    {:else}
    {@const message = item.message}
    <div class="message {message.role}" class:streaming={message.isStreaming}>
      <div class="message-header">
        <span class="role">
          {#if message.role === 'user'}
            You
          {:else if message.role === 'assistant'}
            {provider.assistantLabel}
          {:else}
            System
          {/if}
        </span>
        <span class="time">{formatTime(message.timestamp)}</span>
      </div>
      <!-- svelte-ignore a11y_click_events_have_key_events -->
      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <div
        class="message-content"
        onclick={message.role === 'assistant' ? onContentClick : undefined}
      >
        {#if message.role === 'assistant'}
          {#if markdownRenderer.render}
            {@html markdownRenderer.render(message.content)}
          {:else}
            <span class="markdown-pending" {@attach linkedText(message.content)}></span>
          {/if}
        {:else}
          {@const told = message.role === 'user' ? splitBrief(message.content) : null}
          {told?.before ?? message.content}{#if told}<ProjectBriefLine brief={told.brief} />{/if}
        {/if}
        {#if message.isStreaming}
          <span class="cursor">&#9610;</span>
        {/if}
      </div>
      {#if message.usage}
        <div class="message-usage">
          {message.usage.inputTokens}&#8595; {message.usage.outputTokens}&#8593;
        </div>
      {/if}
    </div>
    {/if}
  {/each}

  {#if activeTool}
    <div class="message tool transient">
      <div class="tool-message">
        <span class="spinner small"></span>
        <span class="tool-name">{activeTool.name}</span>
        {#if activeTool.args}
          <span class="tool-detail">{activeTool.args}</span>
        {/if}
      </div>
    </div>
  {/if}

  {#if messagesExtra}
    {@render messagesExtra()}
  {/if}

  {#if session.messages.length === 0 && session.isConnected}
    <div class="empty-state">
      <p>{provider.emptyStateText}</p>
      <p class="hint">Type a message below and press Enter to send.</p>
      {@render emptyExtra?.()}
    </div>
  {/if}
</div>

{#if !followingEnd}
  <!-- Zero-height anchor so the button floats over the transcript's bottom edge. -->
  <div class="jump-latest-anchor">
    <button
      type="button"
      class="jump-latest"
      data-testid="chat-jump-latest"
      onclick={() => stick?.jumpToEnd(true)}
    >↓ {unseenOutput ? 'New output' : 'Jump to latest'}</button>
  </div>
{/if}

<style>
  .messages {
    flex: 1;
    overflow-y: auto;
    padding: var(--spacing-md);
    display: flex;
    flex-direction: column;
    gap: var(--spacing-md);
  }

  .message {
    max-width: 85%;
    padding: var(--spacing-sm) var(--spacing-md);
    border-radius: 12px;
    animation: fadeIn 0.2s ease-out;
  }

  @keyframes fadeIn {
    from {
      opacity: 0;
      transform: translateY(8px);
    }
    to {
      opacity: 1;
      transform: translateY(0);
    }
  }

  .message.user {
    align-self: flex-end;
    background: var(--provider-fill);
    color: var(--provider-on-fill);
    border-bottom-right-radius: 4px;
  }

  .message.assistant {
    align-self: flex-start;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-bottom-left-radius: 4px;
  }

  .message.system {
    align-self: center;
    background: transparent;
    color: var(--fg-muted);
    font-size: 0.85em;
    text-align: center;
    padding: var(--spacing-xs) var(--spacing-sm);
  }

  .message.tool {
    align-self: flex-start;
    max-width: 100%;
    padding: var(--spacing-xs) var(--spacing-md);
    background: transparent;
  }

  .tool-message {
    display: flex;
    align-items: center;
    gap: var(--spacing-xs);
    font-size: 0.8em;
    color: var(--intent-warning);
    font-family: var(--font-mono);
  }

  .tool-name {
    font-weight: 600;
  }

  .tool-detail {
    color: var(--fg-muted);
    font-weight: 400;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .message-header {
    display: flex;
    justify-content: space-between;
    align-items: center;
    margin-bottom: var(--spacing-xs);
    font-size: 0.75em;
  }

  .message.user .message-header {
    color: inherit;
  }

  .message.assistant .message-header {
    color: var(--fg-muted);
  }

  .role {
    font-weight: 600;
  }

  .message-content {
    word-break: break-word;
    line-height: 1.5;
  }

  .message.user .message-content,
  .markdown-pending {
    white-space: pre-wrap;
  }

  .message-content :global(p) {
    margin: 0.4em 0;
  }

  .message-content :global(p:first-child) {
    margin-top: 0;
  }

  .message-content :global(p:last-child) {
    margin-bottom: 0;
  }

  .message-content :global(h1),
  .message-content :global(h2),
  .message-content :global(h3),
  .message-content :global(h4) {
    margin: 0.6em 0 0.3em;
    line-height: 1.3;
    color: var(--fg-primary);
  }

  .message-content :global(h1) { font-size: 1.3em; }
  .message-content :global(h2) { font-size: 1.15em; }
  .message-content :global(h3) { font-size: 1.05em; }

  .message-content :global(ul),
  .message-content :global(ol) {
    margin: 0.4em 0;
    padding-left: 1.5em;
  }

  .message-content :global(li) {
    margin: 0.15em 0;
  }

  .message-content :global(strong) {
    font-weight: 600;
    color: var(--fg-primary);
  }

  .message-content :global(em) {
    font-style: italic;
  }

  .message-content :global(code) {
    background: var(--bg-tertiary);
    padding: 0.15em 0.4em;
    border-radius: 3px;
    font-family: var(--font-mono);
    font-size: 0.9em;
  }

  .message-content :global(blockquote) {
    border-left: 3px solid var(--provider-accent);
    margin: 0.4em 0;
    padding: 0.2em 0.8em;
    color: var(--fg-muted);
  }

  .messages :global(a) {
    color: var(--accent-blue);
    text-decoration: underline;
  }

  /* A file path the agent named: opens in the viewer. Dotted, so it reads as "a file" not "a URL". */
  .messages :global(a.path-link) {
    text-decoration-style: dotted;
    text-underline-offset: 2px;
    cursor: pointer;
  }

  .message-content :global(hr) {
    border: none;
    border-top: 1px solid var(--border-color);
    margin: 0.6em 0;
  }

  .message-content :global(del) {
    text-decoration: line-through;
    color: var(--fg-muted);
  }

  .message-content :global(.task-list-item) {
    list-style: none;
    margin-left: -1.2em;
  }

  .message-content :global(.task-list-item input[type="checkbox"]) {
    margin-right: 0.4em;
    vertical-align: middle;
    accent-color: var(--provider-accent);
  }

  .message-content :global(.math-display) {
    margin: 0.6em 0;
    overflow-x: auto;
    text-align: center;
  }

  .message-content :global(.math-error) {
    color: var(--intent-error);
  }

  .message-content :global(table) {
    border-collapse: collapse;
    margin: 0.4em 0;
    font-size: 0.9em;
  }

  .message-content :global(th),
  .message-content :global(td) {
    border: 1px solid var(--border-color);
    padding: 0.3em 0.6em;
  }

  .message-content :global(th) {
    background: var(--bg-tertiary);
    font-weight: 600;
  }

  .message-content :global(.code-block) {
    position: relative;
    margin: 0.5em 0;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 6px;
    overflow: hidden;
  }

  .message-content :global(.code-toolbar) {
    display: flex;
    justify-content: flex-end;
    align-items: center;
    gap: var(--spacing-xs);
    padding: 4px 8px;
    background: color-mix(in srgb, var(--bg-tertiary) 80%, black);
    border-bottom: 1px solid var(--border-color);
  }

  .message-content :global(.code-lang) {
    margin-right: auto;
    font-size: 0.75em;
    color: var(--fg-muted);
    font-family: var(--font-mono);
  }

  .message-content :global(.code-btn) {
    padding: 2px 8px;
    font-size: 0.75em;
    background: var(--bg-secondary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    cursor: pointer;
    transition: all 0.15s;
  }

  .message-content :global(.code-btn:hover) {
    background: var(--bg-hover);
    color: var(--provider-accent);
    border-color: var(--provider-accent);
  }

  .message-content :global(.code-block pre) {
    margin: 0;
    padding: var(--spacing-sm) var(--spacing-md);
    overflow-x: auto;
    font-family: var(--font-mono);
    font-size: calc(var(--font-size) * 0.9);
    line-height: 1.4;
  }

  .message-content :global(.code-block code) {
    background: transparent;
    padding: 0;
    border-radius: 0;
    color: var(--fg-primary);
  }

  .cursor {
    display: inline-block;
    animation: blink 1s step-end infinite;
    color: var(--provider-accent);
  }

  @keyframes blink {
    50% {
      opacity: 0;
    }
  }

  .spinner {
    width: 16px;
    height: 16px;
    border: 2px solid var(--border);
    border-top-color: var(--accent);
    border-radius: 50%;
    animation: spin 0.8s linear infinite;
  }

  .spinner.small {
    width: 12px;
    height: 12px;
    border-width: 1.5px;
    border-color: color-mix(in srgb, var(--intent-warning) 30%, transparent);
    border-top-color: var(--intent-warning);
  }

  /* A turn's work fold is part of the flow, not a message: no bubble, no avatar column. */
  .message.turn-fold-slot {
    background: none;
    padding: 0;
    margin: 0.15rem 0;
  }

  .message-usage {
    margin-top: var(--spacing-xs);
    font-size: 0.7em;
    color: var(--fg-muted);
    text-align: right;
    font-family: var(--font-mono);
  }

  .empty-state {
    text-align: center;
    color: var(--fg-muted);
    margin: auto;
    padding: var(--spacing-lg);
  }

  .empty-state p {
    margin: var(--spacing-sm) 0;
  }

  .empty-state .hint {
    font-size: 0.85em;
    opacity: 0.7;
  }

  .jump-latest-anchor {
    position: relative;
    height: 0;
    display: flex;
    justify-content: center;
  }

  .jump-latest {
    position: absolute;
    bottom: var(--spacing-sm);
    z-index: 1;
    padding: 0.25rem 0.75rem;
    border-radius: 999px;
    border: 1px solid var(--border-color);
    background: var(--bg-secondary);
    color: var(--text-primary);
    font-size: 0.8rem;
    cursor: pointer;
    box-shadow: 0 2px 8px rgba(0, 0, 0, 0.25);
    animation: fadeIn 0.15s ease-out;
  }

  .jump-latest:hover {
    border-color: var(--provider-accent);
  }

  @media (prefers-reduced-motion: reduce) {
    .jump-latest { animation: none; }
  }

  @keyframes spin {
    to {
      transform: rotate(360deg);
    }
  }
  .messages::-webkit-scrollbar {
    width: var(--scrollbar-width, 10px);
  }

  .messages::-webkit-scrollbar-track {
    background: var(--bg-primary);
  }

  .messages::-webkit-scrollbar-thumb {
    background: var(--scrollbar-thumb);
    border-radius: 5px;
  }

  .messages::-webkit-scrollbar-thumb:hover {
    background: var(--scrollbar-thumb-hover);
  }
</style>
