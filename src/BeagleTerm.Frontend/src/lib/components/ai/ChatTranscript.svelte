<script lang="ts">
  /**
   * A chat's transcript, whichever agent it is with: the messages laid out around the daemon's turn folds, painted at
   * the user's refresh rate, following the end while the reader is there, and with its links and code answering clicks.
   */
  import { onMount, tick, untrack, type Snippet } from 'svelte';
  import { pathLinkFromEvent, resolveAgentPath } from '$lib/utils/agent-path-links';
  import { linkMenu, menuPoint } from '$lib/stores/link-open.svelte';
  import { saveToComputer } from '$lib/utils/save-local';
  import { copyText } from '$lib/utils/terminal-copy';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  // marked + KaTeX load on first use, not at app start; until then replies render as plain text.
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import { attachStickToBottom, type StickToBottom } from '$lib/utils/stick-to-bottom';
  import { getChatPaneControls } from '../chat-pane-context';
  import { promptStep, setChatFind } from '$lib/utils/chat-find';
  import ChatFind from './ChatFind.svelte';
  import ChatProse from './ChatProse.svelte';
  import Thought from './Thought.svelte';
  import ToolCall from './ToolCall.svelte';
  import TurnFold from './TurnFold.svelte';
  import { layoutTranscript, type FoldRowDetail, type TranscriptItem } from '$lib/stores/chat-turn-fold';
  import { chatRefresh } from '$lib/stores/chat-refresh.svelte';
  import { createPacer } from '$lib/utils/paced-value';
  import { pageVisibility } from '$lib/stores/page-visibility.svelte';
  import type { AiChatProviderConfig } from '../AiChat.svelte';
  import type { AiChatSession, ChatMessage } from '$lib/stores/ai-chat.svelte';

  interface Props {
    session: AiChatSession;
    provider: AiChatProviderConfig;
    /** The whole chat's element: nothing is painted while it cannot be seen. */
    chatRoot: HTMLElement | undefined;
    /** The host the agent runs on: a localhost address or a file in its output is that host's. */
    hostId: string | undefined;
    /** The folder the agent works in, which its relative paths start from. */
    agentDir: string | null | undefined;
    onInsertCommand?: (command: string) => void;
    /** Extra content after messages (reasoning block, compaction indicator). */
    messagesExtra?: Snippet;
    /** The find bar closed: the keyboard goes back to the message box. */
    onFindClosed: () => void;
    /** What this provider shows under a work-fold row (an ACP agent's terminals). */
    foldRowDetail?: FoldRowDetail;
    /** More to do in a chat nobody has written in yet. */
    emptyExtra?: Snippet;
    /** Puts the page of the chat's record in front of the first message there. Answers why it could not, or null. */
    onLoadOlder?: () => Promise<string | null>;
  }

  let { session, provider, chatRoot, hostId, agentDir, onInsertCommand, messagesExtra, onFindClosed, foldRowDetail, emptyExtra, onLoadOlder }: Props = $props();

  // Set when the chat is a desktop process's pane (ChatPaneSlot); absent in any other host.
  const pane = getChatPaneControls();

  let messagesRef = $state<HTMLDivElement>()!;

  let finding = $state(false);
  let query = $state('');
  let findBar = $state<ReturnType<typeof ChatFind>>();
  setChatFind(() => (finding ? query : ''));

  /** Opens the find bar, or gives it the keyboard again. */
  export function find() {
    if (finding) findBar?.focus();
    else finding = true;
  }

  function endFind() {
    finding = false;
    onFindClosed();
  }

  /** Whether `el` is what {@link page} scrolls. */
  export function isView(el: Element): boolean {
    return el === messagesRef;
  }

  /** One view up or down, less a little to read on from. */
  export function page(back: boolean) {
    stick?.restore(messagesRef.scrollTop + (back ? -0.9 : 0.9) * messagesRef.clientHeight);
  }

  /** To the user's message before or after this place. After the last one: the end. */
  export function toPrompt(back: boolean) {
    const top = messagesRef.getBoundingClientRect().top;
    const tops = [...messagesRef.querySelectorAll('.message.user')].map((e) => e.getBoundingClientRect().top - top);
    const to = promptStep(tops, back);
    if (to !== null) stick?.restore(messagesRef.scrollTop + tops[to]);
    else if (!back) stick?.jumpToEnd();
  }

  /**
   * What the transcript shows: `session.messages`, paced (chat-refresh.svelte.ts, paced-value.ts). A streaming
   * answer repaints at most at the user's refresh rate; any other change (a new message, the end of a turn) is
   * shown at once; and a panel nobody can see — minimized, on a hidden desktop, scrolled off — paints nothing until
   * it can be seen, then catches up in one paint.
   */
  let shownMessages = $state.raw<ChatMessage[]>(untrack(() => session.messages));
  const pacer = createPacer<ChatMessage[]>((messages) => { shownMessages = messages; });
  let pushed = 0;
  $effect(() => {
    const messages = session.messages;
    // Not only the last one: a prompt sent meanwhile stands under the text that is still being written.
    pacer.push(messages, messages.length !== pushed || !messages.some((m) => m.isStreaming));
    pushed = messages.length;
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

  function entryOf(item: TranscriptItem): ChatMessage | null {
    switch (item.kind) {
      case 'fold': return null;
      case 'call': return item.call;
      case 'thinking': return item.thought;
      case 'message': return item.message;
    }
  }
  const keyOf = (item: TranscriptItem) => (item.kind === 'fold' ? 'fold:' + item.key : entryOf(item)!.id);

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

  let loadingOlder = $state(false);
  let olderFailed = $state<string | null>(null);

  /** How far from the top the next older page is asked for, in heights of the view: it is there before the reader is. */
  const OLDER_AHEAD = 1.5;

  function olderIfNear() {
    if (!messagesRef || olderFailed || messagesRef.scrollTop > messagesRef.clientHeight * OLDER_AHEAD) return;
    void loadOlder();
  }

  /** The first message in view, and where it stood before the page came in above it. */
  let kept: { element: Element; top: number } | null = null;
  $effect.pre(() => {
    void shownMessages;
    if (!untrack(() => loadingOlder) || !messagesRef) return;
    const top = messagesRef.getBoundingClientRect().top;
    const element = Array.from(messagesRef.children).find((c) =>
      c instanceof HTMLElement && !c.dataset.older && c.getBoundingClientRect().bottom > top);
    kept = element ? { element, top: element.getBoundingClientRect().top } : null;
  });

  /** What is on screen stays where it is while a page comes in above it. */
  async function loadOlder() {
    if (!onLoadOlder || loadingOlder || session.olderBefore === null || !messagesRef?.clientHeight) return;
    loadingOlder = true;
    olderFailed = null;
    try {
      olderFailed = await onLoadOlder();
      await tick();
      if (kept?.element.isConnected && !stick?.following) messagesRef.scrollTop += kept.element.getBoundingClientRect().top - kept.top;
    } finally {
      loadingOlder = false;
      kept = null;
    }
    // The page may be shorter than the view.
    requestAnimationFrame(olderIfNear);
  }

  // A chat read back shows its newest page. Where that does not fill the view there is nothing to scroll, so more is read at once.
  $effect(() => {
    if (session.olderBefore !== null && shownMessages.length >= 0 && onScreen) requestAnimationFrame(olderIfNear);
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

  onMount(() => {
    if (messagesRef) {
      stick = attachStickToBottom(messagesRef, (s) => {
        followingEnd = s.following;
        unseenOutput = s.unseen;
        // At the end again: what was read of the older part may go, and is read again when it is wanted.
        const wasReading = session.readingOlder;
        session.readingOlder = !s.following;
        if (wasReading && s.following) session.messages = session.messages;
      });
      messagesRef.addEventListener('scroll', olderIfNear, { passive: true });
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
      messagesRef?.removeEventListener('scroll', olderIfNear);
      stick?.dispose();
      stick = null;
    };
  });
</script>

{#if finding}
  <ChatFind bind:this={findBar} bind:query {session} items={transcript} view={messagesRef}
    scrollTo={(top) => stick?.restore(top)} onClose={endFind} />
{/if}

<!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
<div class="messages" bind:this={messagesRef} data-session-manager-id={hostId}
  onclick={onPathClick} onauxclick={onPathClick} oncontextmenu={onPathMenu}>
  {#if session.olderBefore !== null && onLoadOlder}
    <div class="older" data-older="true" data-testid="chat-older" role="status">
      {#if olderFailed}
        Earlier messages could not be read: {olderFailed}
        <button type="button" onclick={() => void loadOlder()}>Try again</button>
      {:else}
        Reading earlier messages…
      {/if}
    </div>
  {/if}
  <!-- Laid out around each turn's work fold (design §4.6, D17: your message, the work, the answer).
       The daemon reduced the turns; layoutTranscript only places what it sent. -->
  {#each transcript as item (keyOf(item))}
    {#if item.kind === 'fold'}
      <div class="message turn-fold-slot" data-entry={keyOf(item)}>
        <TurnFold
          fold={item.fold}
          folded={item.folded}
          open={session.isFoldOpen(item.key)}
          onToggle={() => session.toggleFold(item.key)}
          live={session.isProcessing}
          rowDetail={foldRowDetail}
        />
      </div>
    {:else if item.kind === 'call'}
      <div class="message work-slot">
        <ToolCall call={item.call} nested={item.nested} {session} root={agentDir} />
      </div>
    {:else if item.kind === 'thinking'}
      <div class="message work-slot">
        <Thought thought={item.thought} {session} />
      </div>
    {:else}
      <ChatProse message={item.message} assistantLabel={provider.assistantLabel} {hostId} {onInsertCommand} />
    {/if}
    {#if entryOf(item)?.interrupted}
      <div class="interrupted-mark" class:own={entryOf(item)?.role === 'user'} data-testid="chat-interrupted">Interrupted</div>
    {/if}
  {/each}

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

  .older {
    align-self: center;
    font-size: 0.8em;
    color: var(--fg-muted);
  }

  /* The agent's work between its words: lines of the flow, close together, as wide as the chat. */
  .message.work-slot {
    max-width: 100%;
    padding: 0;
    min-width: 0;
  }
  .message.work-slot + :global(.work-slot) { margin-top: calc(-1 * var(--spacing-md) + 0.1rem); }

  .interrupted-mark {
    align-self: flex-start;
    margin-top: calc(-1 * var(--spacing-md) + 0.2rem);
    padding-left: 0.4rem;
    font-size: 0.75em;
    color: var(--tx-warn);
  }
  .interrupted-mark.own { align-self: flex-end; padding: 0 0.4rem 0 0; }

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

  /* A turn's work fold is part of the flow, not a message: no bubble, no avatar column. */
  .message.turn-fold-slot {
    background: none;
    padding: 0;
    margin: 0.15rem 0;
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
    color: var(--text-muted);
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
