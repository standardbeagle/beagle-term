<script lang="ts">
  import { getChatPaneControls } from './chat-pane-context';
  import { hasCompactCommand } from '$lib/utils/chat-compaction';
  import { onMount, tick, untrack } from 'svelte';
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import { attentionStore } from '$lib/stores/attention.svelte';
  import StateRing from '$lib/components/StateRing.svelte';
  import AgentStatsStrip from '$lib/components/AgentStatsStrip.svelte';
  import { demandsAttention } from '$lib/utils/activity-state';
  import { highlightsQuestion } from '$lib/utils/question-placement';
  import { attentionReason } from '$lib/utils/attention-message';
  import { scrollersAround } from '$lib/utils/scrollers';
  import { chatActivityState, chatNeedsClock, chatStatusText, SIGNED_OUT, type AiChatSession } from '$lib/stores/ai-chat.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { focusIsLost, focusMovedSince } from '$lib/utils/center-focus';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import type { Snippet } from 'svelte';
  import AgentCarousel from './surfaces/AgentCarousel.svelte';
  import PostMarker from './posts/PostMarker.svelte';
  import ChatAnnouncer from './ai/ChatAnnouncer.svelte';
  import ChatChanges from './ai/ChatChanges.svelte';
  import ChatComposer from './ai/ChatComposer.svelte';
  import ChatTranscript from './ai/ChatTranscript.svelte';
  import { createChatStop } from '$lib/stores/chat-stop.svelte';
  import { attachToChat } from '$lib/stores/chat-attachments.svelte';
  import { createFileIntake } from '$lib/utils/file-intake.svelte';
  import type { ChatChanges as Changes } from '$lib/utils/chat-changes';
  import type { FoldRowDetail } from '$lib/stores/chat-turn-fold';
  import AgentIcon from './AgentIcon.svelte';
  import ChatPlaceChip from './ChatPlaceChip.svelte';
  import { agentFace } from '$lib/utils/dock-identity';
  import { agentAccent } from '$lib/utils/agent-accent';
  import { themeStore } from '$lib/theme/theme.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { chatPlaces } from '$lib/stores/chat-places.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { whereWords } from '$lib/stores/launch-confirm.svelte';
  import { managerConnectionKey } from '$lib/utils/connection';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { chatRefresh } from '$lib/stores/chat-refresh.svelte';
  import type { ProjectBrief } from '$lib/utils/project-brief';
  import ProjectBriefLine from './ProjectBrief.svelte';

  /** Provider display configuration. */
  export interface AiChatProviderConfig {
    title: string;
    /** The agent this chat really connects to, by its `agentFace` name: its icon and colours follow from it. */
    agent: string;
    assistantLabel: string;
    emptyStateText: string;
    /** Only a saved conversation: nothing is ever written here, so no draft is kept. */
    readOnly?: boolean;
  }

  interface Props {
    session: AiChatSession;
    provider: AiChatProviderConfig;
    /** Called in onMount; must return a cleanup function. */
    onSetup: (session: AiChatSession) => () => void;
    /** Puts an older page of the chat's record in front of the first message. Answers why it could not, or null. */
    onLoadOlder?: () => Promise<string | null>;
    /** Reads which files the chat changed, all of its record. Omitted: the chat has no list of them. */
    onReadChanges?: (signal: AbortSignal) => Promise<Changes>;
    /** Called when user presses Enter to send a message. */
    onSendMessage: (session: AiChatSession, content: string) => void;
    /**
     * Asks the agent to stop its running turn — the shell's Stop button and Escape while
     * processing. Returns the abort request's correlation id; the shell then waits on that
     * request's SILENCE (the backend's heartbeat restarts it) for the turn to end, and settles it
     * locally if it does not. Returns nothing when no request could be sent. Omitted by a provider
     * with no interrupt: its Stop only stops waiting. (Claude's is the CLI's own `interrupt`
     * control request over its stdin.)
     */
    onAbortRequest?: (session: AiChatSession) => string | null | void;
    /**
     * Called after the shell settled a turn locally (Stop not confirmed, or no interrupt), so the
     * provider can drop its own turn state — a permission card, reasoning, an abort flag. The
     * shared session has already been settled.
     */
    onStopSettled?: () => void;
    /**
     * Opts the provider into the daemon's prompt queue (design §6.1): the composer stays open while a turn
     * runs, Enter then QUEUES the prompt and Ctrl+Enter is Interrupt & send. The shell only says which; the
     * provider passes it to the daemon, which decides when it is sent and shows it as the user's message then.
     * The composer has been cleared; a provider whose request is refused puts the text back. Providers that
     * omit it keep the old behaviour (the composer is closed while a turn runs).
     */
    onQueueMessage?: (session: AiChatSession, content: string, interrupt: boolean) => void;
    /**
     * Alt+Enter: start the message in its own thread (docs/design/chat-threads.md), whether or not a turn runs. The
     * composer has been cleared, as for a queued one. Omitted: Alt+Enter is Enter.
     */
    onNewThread?: (session: AiChatSession, content: string) => void;
    /**
     * How many prompts wait in the daemon's queue for this chat (design §6.1). Shown beside the title so a
     * collapsed or scrolled chat still says work is waiting; 0 (or omitted) shows nothing.
     */
    queuedCount?: number;
    /** The ✕ (and Esc with nowhere else to go): closes the view; the shell keeps the agent running (docks it). */
    onClose?: () => void;
    /** Ends the agent: Ctrl+C twice, as in its CLI. Falls back to onClose where the shell has no separate end. */
    onEnd?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
    /**
     * Desktop this chat belongs to. Required for the attention indicators — the tab that flashes
     * is a desktop, so a chat that does not know its desktop cannot ask for attention.
     */
    desktopId?: string;
    /**
     * What the agent posts as: a /claude chat's daemon process, an /acp chat's own id (chat-caller.ts). Its questions have their
     * mark in the title bar, its notes stand above the transcript, and its host's list of paused agents knows it by this.
     */
    surfaceOwner?: string | null;
    /** What the agent was told about the project outside the conversation. One told in a message is shown there. */
    brief?: ProjectBrief | null;
    /** The session manager the agent runs under: attached files go to its host. */
    sessionManagerId?: string;
    /** Extra content in header-left (model selector). */
    headerExtra?: Snippet;
    /** Extra content in header-right before background/close buttons (abort button). */
    headerRightExtra?: Snippet;
    /** Extra content after messages (reasoning block, compaction indicator). */
    messagesExtra?: Snippet;
    /** Extra content between messages and input (reasoning toggle). */
    belowMessages?: Snippet;
    /** What this provider shows under a work-fold row (an ACP agent's terminals). */
    foldRowDetail?: FoldRowDetail;
    /** More to do in a chat nobody has written in yet. */
    emptyExtra?: Snippet;
    /** A command the provider answers itself, wherever the chat stands: true, and it goes no further. */
    onLocalCommand?: (content: string) => boolean;
    /** The agent's folder on its host, as far as the window knows it: whose files `@` offers. */
    folder?: string | null;
    /** What the agent asks the user, in words, where the session itself does not hold it. */
    asks?: string | null;
    /** The agent would refuse a message now: its status is a warning. */
    refuses?: boolean;
    /** Extra overlays (permission/question dialogs). */
    overlays?: Snippet;
    /**
     * Slash commands the agent advertises, for "/" autocomplete in the composer.
     *
     * Opt-in per provider: ACP agents report theirs via available_commands_update, and a provider
     * that reports none must not grow a "/" affordance that does nothing. Commands are sent as
     * ordinary message text — the protocol has no separate invoke method — so this only helps the
     * user type; it changes nothing about how the message travels.
     */
    slashCommands?: { name: string; description?: string; input?: { hint?: string } | null }[];
    /**
     * A reattach that never completed, and the way out of it.
     *
     * Lives in the SHELL rather than in each provider because all three chats have the same
     * failure: the attach is sent, the host answers neither a created nor an error, and the panel
     * sits on "Starting…" forever with Close — the deliberate kill — as the only control. The
     * user's escape from a stuck reattach must not be ending an agent that is probably still
     * running.
     */
    reattachFailure?: { message: string; onRetry: () => void; actionLabel?: string } | null;
    /**
     * The transcript on screen was read back from a previous session daemon's store: the agent
     * that produced it is gone, and nothing typed here can reach it. Shown as a standing notice
     * (not an alert — nothing failed just now) with Close as the act that retires the record.
     * In the shell, like reattachFailure, because all three chats recover the same way.
     */
    recoveredNotice?: {
      message: string;
      /**
       * Starts the conversation again — resumed on the provider's side when it can be (a Claude
       * `--resume`, an ACP `session/load`), a fresh one otherwise. The label
       * says which. Absent when the provider offers neither.
       */
      onRestart?: () => void;
      restartLabel?: string;
      /** Why the restart cannot run yet (the host's verdict); the button is shown disabled with this as its reason. */
      restartDisabledReason?: string | null;
    } | null;
  }

  let {
    session, surfaceOwner = null, brief = null, sessionManagerId, provider, onSetup, onLoadOlder, onReadChanges, onSendMessage, onAbortRequest, onStopSettled,
    onQueueMessage, onNewThread, queuedCount = 0,
    desktopId,
    onClose, onEnd, onBackground, onInsertCommand,
    headerExtra, headerRightExtra, messagesExtra, belowMessages, foldRowDetail, emptyExtra, onLocalCommand, asks = null, refuses = false, folder = null, overlays,
    slashCommands = [], reattachFailure = null, recoveredNotice = null
  }: Props = $props();

  /** The chat's colours, from its agent's one colour, readable on the current theme. */
  const accent = $derived(agentAccent(agentFace(provider.agent).color, themeStore.current.tokens));

  // Set when the chat is a desktop process's pane (ChatPaneSlot); absent in any other host.
  const pane = getChatPaneControls();

  // Where the agent works (§6.3), as its daemon says — keyed by the chat's daemon id, so no provider passes it.
  const place = $derived(chatPlaces.get(session.sessionId));
  /**
   * Where the agent runs, said in words beside its place chip — "in ~/work/core/agnt", with the host when it is not
   * this computer. The directory is the daemon's (the chat's place, read where the agent was spawned); the home it is
   * shortened by is that session's own.
   */
  const chatWhere = $derived.by(() => {
    if (!place?.cwd) return null;
    const smId = session.init?.sessionManagerId as string | undefined;
    const sm = smId ? sessionManagerStore.getSessionManager(smId) : undefined;
    const key = sm ? managerConnectionKey(sm) : undefined;
    return whereWords(place.cwd, {
      home: sm?.env?.home,
      platform: sm?.env?.platform,
      host: key && key !== 'local' ? hostLabelOf(key, sm?.hostLabel) : null
    });
  });

  let composer = $state<ReturnType<typeof ChatComposer>>();
  let transcript = $state<ReturnType<typeof ChatTranscript>>();

  /** The keys that move through the transcript, wherever in the chat the keyboard is. True when it was one. */
  function transcriptKey(event: KeyboardEvent): boolean {
    const from = event.target as Element;
    if (event.defaultPrevented || event.shiftKey || from.closest('[role="dialog"], [role="alertdialog"]')) return false;
    const paging = event.key === 'PageUp' || event.key === 'PageDown';
    if ((event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === 'f') transcript?.find();
    else if (paging && !event.ctrlKey && !event.metaKey) {
      // What scrolls by itself keeps its keys: the command of an approval, a long output. The message box gives them up.
      if (!event.altKey && rootRef && !(from instanceof HTMLTextAreaElement) && scrollersAround(from, rootRef).some((el) => !transcript?.isView(el))) return false;
      if (event.altKey) transcript?.toPrompt(event.key === 'PageUp');
      else transcript?.page(event.key === 'PageUp');
    } else return false;
    event.preventDefault();
    return true;
  }
  let rootRef = $state<HTMLDivElement>();

  /** The list of the files the chat changed is open. */
  let showsChanges = $state(false);
  let changesButton = $state<HTMLButtonElement>();

  /**
   * Panel state, shown as a ring and escalated to the desktop tab when it needs the user.
   *
   * Lives HERE rather than in each provider because /acp and /claude (and the legacy
   * read-only Copilot transcript) are protocols behind one shell and one set of user-visible states. The shared session already
   * carries what the states are made of — connectedness, whether a turn is in flight, the
   * activity clock, and every provider's pending prompt (`session.blockedOnUser` — ACP sets
   * `providerNeedsInput` for its permission prompt). The overlay's switcher tabs compute the same
   * state from the same session through the same function, so the two rings cannot disagree.
   */

  // The shared clock, held only while a turn is in flight and producing, so an idle or blocked
  // chat costs nothing. The switcher tabs read the same clock.
  $effect(() => {
    if (!chatNeedsClock(session)) return;
    return activityClock.acquire();
  });

  const panelState = $derived(chatActivityState(session, activityClock.now));
  /**
   * Focus is inside this chat. A question it asks lights its ring only while the user is elsewhere
   * (question-placement.ts): they are not pulled here, and once here the alarm has done its work.
   */
  let userInChat = $state(false);

  // The user opened this chat, or brought it forward (a tab, a dock card's Foreground, Split):
  // it takes the keyboard. The request lives on the session, so it also reaches a chat that is
  // mounting right now — and it is taken ONCE, so a remount (an agent's layout change moving the
  // chat between panes) does not pull the keyboard back. A chat nobody asked for (restored, or
  // opened by an agent through `bctl chat open`) never asks. Dropped when the user has put
  // focus somewhere else of their own since the request (center-focus focusMovedSince).
  $effect(() => {
    if (session.focusRequest === 0) return;
    const pending = untrack(() => session.takeFocusRequest());
    if (!pending) return;
    tick().then(() => {
      if (!rootRef?.isConnected) return;
      const active = document.activeElement;
      if (!focusIsLost(active) && focusMovedSince(pending.origin, active, rootRef)) return;
      // Mid-turn the composer is disabled and cannot take focus; the chat root can (Ctrl+C and
      // Escape are handled there), so the keyboard is still this agent's rather than the page's.
      if (!composer?.focusInput()) rootRef.focus({ preventScroll: true });
    });
  });

  // A chat that comes up again on the desktop in front (a reload, a restart of its host): nobody asked, so what is in front
  // there has the keyboard only when it is nowhere, and a text selected meanwhile stays selected.
  let wasConnected = untrack(() => session.isConnected);
  $effect(() => {
    const cameUp = session.isConnected && !wasConnected;
    wasConnected = session.isConnected;
    if (!cameUp || !desktopId || window.getSelection()?.toString()) return;
    untrack(() => { if (desktopStore.activeDesktopId === desktopId) centerFocus.offer(desktopId); });
  });

  /**
   * The user is demonstrably here: they focused the composer of this very chat. That is a
   * stronger "seen it" signal than the two that already clear attention (activating the tab,
   * refocusing the window), and neither of those fires when the desktop is ALREADY the open tab
   * in an ALREADY-focused window — which is exactly the case where the indicator kept pulsing at
   * someone who was looking straight at it and typing a reply.
   */
  function noteSeen() {
    if (!desktopId) return;
    // noteWindowFocus, not clearDesktop: clearing alone would be undone on the very next run of
    // the effect below. Suppression depends on the store's `windowFocused`, and that is only
    // maintained by window focus/blur events — which an embedded WebView does not reliably
    // deliver. A focused element inside the window is direct proof the window has focus, so this
    // corrects the flag as well as dropping the signal.
    attentionStore.noteWindowFocus(true, desktopId);
  }

  /**
   * This chat's identity in the attention store, minted once and never derived from anything that
   * moves.
   *
   * It used to be `chat:${session.sessionId ?? provider.title}`. Closing a chat nulls the session
   * id, so the key changed underneath the effect: the raise had been recorded under the session
   * key and the clear went to the title key, leaving a pending source nobody could name. Every
   * later tab switch relit it and fired the OS flash for a chat that no longer existed. The store
   * keys by (desktop, source) and the overlay holds one chat per kind per desktop, so a value
   * fixed for this component's lifetime is both stable and unique.
   */
  const attentionSource = untrack(() => `chat:${provider.title}:${crypto.randomUUID()}`);

  /**
   * Whatever this chat raised goes down when the chat goes away. Kept apart from the effect below
   * so the teardown fires on DESTROY (and on a desktop change), not before every re-run of it —
   * a clear/re-request cycle on each state tick would re-fire the OS signal.
   */
  $effect(() => {
    const id = desktopId;
    if (!id) return;
    return () => attentionStore.clear(id, attentionSource);
  });

  /**
   * Escalate to the desktop tab (and the OS) when the agent has stopped and cannot continue
   * without the user. `idleAwaitsUser` is true because an idle AGENT is waiting for your next
   * prompt — the turn ended and the ball is in your court — which is exactly as invisible from
   * another tab as an unanswered permission prompt.
   */
  $effect(() => {
    if (!desktopId) return;
    const source = attentionSource;

    // Idle with no session yet is the empty panel the user just opened, not an agent that
    // finished something. Nothing has happened, so there is nothing to be told about.
    // An ask the user cleared reads as ready, but the agent has not finished: there is no news in it.
    const cleared = session.blockedOnUser && !session.asksUser;
    const wants = !cleared && demandsAttention(panelState, { idleAwaitsUser: session.sessionId != null });

    // untrack: the trigger is THIS chat's state transition (working → idle / needs-input), not
    // whether the desktop is active or the window focused. Visibility is the store's business:
    // it is told the open tab (App's noteActiveDesktop effect) and the window focus, decides
    // whether to light the tab from those, and re-lights a still-pending source itself when the
    // user looks away. Reading them here would only re-run this effect for no new information.
    untrack(() => {
      if (wants) {
        // Only a blocking prompt is durable. An idle agent is news once: made durable it would
        // relight on every departure from this desktop for the rest of the session, and nothing
        // ever answers idleness, so nothing would ever clear it.
        // Worded by the same helper as a terminal running the same agent, so `/claude` and
        // `claude` typed at the command bar say the same thing.
        const blocked = panelState === 'needs-input';
        const kind = blocked ? 'needs-input' : 'finished';
        attentionStore.request(desktopId, source,
          attentionReason(kind, provider.title, blocked ? session.pendingInputRequest?.question : undefined), {
          durable: blocked,
          kind
        });
      } else {
        attentionStore.clear(desktopId, source);
      }
    });
  });

  const turnStop = createChatStop(untrack(() => session), {
    get onAbortRequest() { return onAbortRequest; },
    onSettled() { onStopSettled?.(); }
  });

  // Compaction is the agent's own: offered only when it advertises `/compact` (Claude, codex-acp,
  // Copilot CLI and Antigravity do; opencode does not), and performed by sending that command as
  // the user would. Its progress comes back as a transcript line (chat-compaction.ts).
  const canCompact = $derived(hasCompactCommand(slashCommands));

  $effect.pre(() => { session.attachments.sessionManagerId = sessionManagerId ?? null; });
  const intake = createFileIntake({
    takes: () => true,
    attach: (files, folders) => attachToChat(session, files, folders),
    offer: (files) => session.attachments.offer(files)
  });

  /** The host the agent runs on: a localhost address or a file in its output is that host's. */
  const hostId = $derived(sessionManagerId ?? pane?.sessionManagerId ?? undefined);

  onMount(() => {
    const cleanup = onSetup(session);

    return () => {
      turnStop.dispose();
      cleanup();
    };
  });
</script>

<!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
<div class="ai-chat" data-low-power={chatRefresh.current.lowPower || undefined} style="--provider-accent: {accent.ink}; --provider-fill: {accent.fill}; --provider-fill-hover: {accent.fillHover}; --provider-on-fill: {accent.onFill}" bind:this={rootRef} tabindex="-1" role="group" aria-label="{provider.title} chat"
  onkeydown={(e) => { if (transcriptKey(e)) composer?.disarm(); else composer?.handleChatKeydown(e); }}
  {...intake.on}
  onfocusin={() => (userInChat = true)}
  onfocusout={(e) => { if (!(e.relatedTarget instanceof Node && rootRef?.contains(e.relatedTarget))) userInChat = false; }}
  data-asking={highlightsQuestion(panelState, userInChat) ? '' : undefined}>
  <StateRing state={panelState} still announce={false} seen={!highlightsQuestion(panelState, userInChat)} />
  <ChatAnnouncer {session} state={panelState} agent={provider.assistantLabel} {asks} {refuses} />
  <div class="chat-header">
    <div class="header-left">
      <AgentIcon agent={provider.agent} />
      <span class="title">{provider.title}</span>
      <span class="status" data-testid="chat-status" class:connected={session.isConnected} class:refuses={refuses || session.status === SIGNED_OUT} title={chatStatusText(session)}>{chatStatusText(session)}</span>
      {#if surfaceOwner}<PostMarker owners={[surfaceOwner]} inTitle />{/if}
      {#if queuedCount > 0}
        <span class="queued-count" data-testid="chat-queued-count"
          title="{queuedCount} prompt{queuedCount === 1 ? '' : 's'} queued">{queuedCount} queued</span>
      {/if}
      {#if place}
        <ChatPlaceChip
          {place}
          onTerminalHere={pane ? (cwd) => pane.openTerminalBeside(cwd) : undefined}
          onGitPanel={pane ? (root) => pane.openGitPanel(root) : undefined}
          onOpenFolder={pane ? (path) => pane.openPath(path) : undefined}
          onRefresh={() => {
            if (session.sessionId) void chatPlaces.refresh(session.sessionId, session.init?.sessionManagerId as string | undefined);
          }}
        />
        {#if chatWhere}
          <span class="chat-where" data-testid="chat-where" title={place.cwd}>{chatWhere}</span>
        {/if}
      {/if}
      {#if headerExtra}
        {@render headerExtra()}
      {/if}
    </div>
    <div class="header-keep">
      {#if session.isProcessing}
        <button
          type="button"
          class="abort-btn"
          data-testid="chat-stop"
          onclick={turnStop.stop}
          title={turnStop.stopping ? 'Waiting for the agent to stop — click again to stop waiting now' : 'Stop response (Escape)'}
        >{turnStop.stopping ? 'Stopping…' : 'Stop'}</button>
      {/if}
      <!-- Always present and never waits on the host: the overlay goes at once, and the close
           itself is confirmed in the background (agent-close), with a toast when it is not. -->
      <button type="button" class="close-btn" data-testid="chat-close" data-panel-close onclick={() => onClose?.()}
        title={pane ? 'Close: the agent keeps running, on the dock' : 'Close (Escape)'}
        aria-label={pane ? 'Close the chat (the agent keeps running)' : 'Close the chat'}>
        ✕
      </button>
    </div>
    <div class="header-right" data-testid="chat-tools">
      {#if headerRightExtra}
        {@render headerRightExtra()}
      {/if}
      {#if session.messages.length > 0}
        <button type="button" class="background-btn" data-testid="chat-find-open" onclick={() => transcript?.find()}
          title="Find in this chat (Ctrl+F). Page Up and Page Down scroll; with Alt they go from one of your messages to the next"
        >Find</button>
        {#if onReadChanges}
          <button type="button" class="background-btn" data-testid="chat-changes-open" bind:this={changesButton} aria-haspopup="dialog"
            onclick={() => (showsChanges = true)} title="Every file this chat changed, with its diff"
          >Changes</button>
        {/if}
      {/if}
      {#if canCompact && session.isConnected}
        <button
          type="button"
          class="background-btn"
          data-testid="chat-compact"
          disabled={session.isProcessing}
          onclick={() => composer?.compact()}
          title="Have the agent summarize the conversation so far to free context (its own /compact)"
        >Compact</button>
      {/if}
      {#if pane}
        <button
          type="button"
          class="pane-mode-btn"
          data-testid="chat-pane-mode"
          aria-pressed={pane.split}
          onclick={() => pane.toggleSplit()}
          title={pane.split ? 'Show this chat alone' : 'Show this chat beside its terminal'}
        >{pane.split ? 'Unsplit' : 'Split'}</button>
        <button
          type="button"
          class="background-btn"
          data-testid="chat-terminal-here"
          onclick={() => pane.openTerminalBeside()}
          title={`Open a terminal beside this chat${pane.cwd ? ` in ${pane.cwd}` : ''} (or type /term)`}
        >Terminal</button>
        <!-- A docked chat can still be in front (its dock card was clicked); the button then says
             what it is and takes it off the dock, like Split/Unsplit beside it. -->
        <button type="button" class="background-btn" data-testid="chat-background"
          aria-pressed={pane.docked}
          onclick={() => (pane.docked ? pane.undock() : pane.dock())}
          title={pane.docked ? 'Take this chat off the dock' : 'Dock this chat: a card on the right, still running'}
        >{pane.docked ? 'Undock' : 'Dock'}</button>
      {:else}
        <button type="button" class="background-btn" data-testid="chat-background" onclick={() => onBackground?.()} title="Background this session">
          Background
        </button>
      {/if}
    </div>
  </div>
  <AgentStatsStrip stats={session.stats} />
  {#if markdownRenderer.error}
    <div class="markdown-error" role="status" data-testid="markdown-error">
      Formatting is unavailable ({markdownRenderer.error}); replies are shown as plain text.
    </div>
  {/if}

  <!-- The agent detail view's carousel: what this chat's agent posted for the user, one card at a time above
       the transcript, which keeps the rest of the height. -->
  {#if surfaceOwner}<AgentCarousel owners={[surfaceOwner]} {desktopId} panels />{/if}

  {#if brief}<ProjectBriefLine {brief} />{/if}
  <ChatTranscript bind:this={transcript} onFindClosed={() => { if (!composer?.focusInput()) rootRef?.focus({ preventScroll: true }); }} {session} {provider} chatRoot={rootRef} {hostId} agentDir={place?.cwd ?? pane?.cwd}
    {onInsertCommand} {messagesExtra} {foldRowDetail} {emptyExtra} {onLoadOlder} />

  {#if reattachFailure}
    <div class="reattach-failure" role="alert" data-testid="reattach-failure">
      <span>{reattachFailure.message}</span>
      <button type="button" class="reattach-retry" onclick={reattachFailure.onRetry}>{reattachFailure.actionLabel ?? 'Retry'}</button>
    </div>
  {/if}

  {#if recoveredNotice}
    <div class="recovered-notice" role="status" data-testid="recovered-transcript">
      <span class="recovered-glyph" aria-hidden="true">⟲</span>
      <span class="recovered-text">{recoveredNotice.message}</span>
      {#if recoveredNotice.onRestart}
        <button
          type="button"
          class="reattach-retry"
          data-testid="restart-recovered"
          disabled={!!recoveredNotice.restartDisabledReason}
          title={recoveredNotice.restartDisabledReason ?? undefined}
          onclick={recoveredNotice.onRestart}
        >{recoveredNotice.restartLabel ?? 'Restart'}</button>
      {/if}
    </div>
  {/if}

  {#if belowMessages}
    {@render belowMessages()}
  {/if}
  <ChatComposer bind:this={composer} {session} title={provider.title} chatRoot={rootRef}
    onStop={turnStop.stop} onUserHere={noteSeen} {canCompact} promptCacheId={surfaceOwner}
    {onSendMessage} {onAbortRequest} {onQueueMessage} {onNewThread}
    {onClose} {onEnd} {onBackground} {onLocalCommand} {slashCommands} {sessionManagerId} {folder} readOnly={provider.readOnly ?? false} />

  {#if intake.dropping}
    <div class="drop-files" data-testid="chat-drop">Drop to attach to your message</div>
  {/if}

  {#if showsChanges && onReadChanges}
    <ChatChanges read={onReadChanges} {sessionManagerId} agent={provider.assistantLabel}
      onClose={() => { showsChanges = false; changesButton?.focus(); }} />
  {/if}

  {#if overlays}
    {@render overlays()}
  {/if}
</div>

<style>
  .queued-count {
    font-size: calc(11 * var(--px));
    padding: 0 6px;
    border-radius: 8px;
    border: 1px solid var(--provider-accent);
    color: var(--text-primary);
    white-space: nowrap;
  }
  .ai-chat {
    display: flex;
    flex-direction: column;
    height: 100%;
    background-color: var(--bg-primary);
    color: var(--fg-primary);
    position: relative;
  }

  /* Two rows: what this chat is and does, then its tools. The tools never take the room of the status. */
  .chat-header {
    display: flex;
    flex-wrap: wrap;
    align-items: flex-start;
    gap: 4px var(--spacing-sm);
    padding: var(--spacing-sm) var(--spacing-md);
    background: linear-gradient(90deg, var(--bg-tertiary) 0%, color-mix(in srgb, var(--provider-accent) 15%, var(--bg-tertiary)) 100%);
    border-bottom: 1px solid var(--provider-accent);
    flex-shrink: 0;
  }

  /* What does not fit whole goes to the next line; only what is longer than a line is cut. */
  .header-left {
    display: flex;
    flex: 1 1 0;
    flex-wrap: wrap;
    align-items: center;
    gap: 4px var(--spacing-sm);
    min-width: 0;
  }

  .header-left > :global(*) {
    max-width: 100%;
  }

  .header-keep {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
  }

  .title {
    font-weight: 600;
    color: var(--provider-accent);
    white-space: nowrap;
  }

  .status {
    font-size: 0.8em;
    color: var(--fg-muted);
    padding: 2px 8px;
    border-radius: 10px;
    background: var(--bg-secondary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .status.connected {
    color: var(--tx-done);
    background: color-mix(in srgb, var(--accent-green) 15%, var(--bg-secondary));
  }

  .status.refuses {
    color: var(--tx-warn);
    background: color-mix(in srgb, var(--intent-warning) 15%, var(--bg-secondary));
  }

  .header-right {
    display: flex;
    flex: 1 0 100%;
    align-items: center;
    flex-wrap: wrap;
    gap: 4px 6px;
  }

  .abort-btn {
    padding: 4px 12px;
    background-color: color-mix(in srgb, var(--intent-error) 80%, black);
    border: none;
    border-radius: 4px;
    color: white;
    font-size: 0.8em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }

  .abort-btn:hover {
    background-color: color-mix(in srgb, var(--intent-error) 70%, black);
  }

  .background-btn,
  .pane-mode-btn {
    padding: 4px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    cursor: pointer;
  }

  .background-btn:hover,
  .pane-mode-btn:hover {
    color: var(--fg-primary);
  }

  .pane-mode-btn:focus-visible,
  .background-btn:focus-visible {
    outline: 2px solid var(--accent, var(--fg-secondary));
    outline-offset: 1px;
  }

  .close-btn {
    background: transparent;
    border: none;
    color: var(--fg-muted);
    cursor: pointer;
    padding: 4px 8px;
    font-size: 1em;
    border-radius: 4px;
    transition: all 0.15s;
  }

  .close-btn:hover {
    background: var(--bg-hover);
    color: var(--fg-primary);
  }
  .markdown-error {
    margin: var(--spacing-xs) var(--spacing-sm) 0;
    padding: var(--spacing-xs) var(--spacing-sm);
    border: 1px solid var(--intent-warning, #b58900);
    border-radius: 4px;
    background: var(--bg-tertiary);
    font-size: 0.85em;
  }
  .reattach-failure {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--spacing-sm);
    margin: 0 var(--spacing-sm) var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    border: 1px solid var(--intent-warning, #b58900);
    border-radius: 4px;
    background: var(--bg-tertiary);
    font-size: 0.85em;
  }

  .reattach-retry {
    background: var(--bg-secondary);
    color: var(--text-primary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    padding: 2px 10px;
    cursor: pointer;
    font: inherit;
  }

  .reattach-retry:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  .recovered-notice {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    margin: 0 var(--spacing-sm) var(--spacing-xs);
    padding: var(--spacing-xs) var(--spacing-sm);
    border: 1px dashed var(--fg-muted, var(--text-muted));
    border-radius: 4px;
    background: var(--bg-tertiary);
    color: var(--text-muted);
    font-size: 0.85em;
  }

  .recovered-glyph {
    font-size: 1.1em;
    line-height: 1;
  }

  .recovered-text {
    flex: 1;
  }

  .ai-chat:focus { outline: none; }
  .drop-files {
    position: absolute;
    inset: 0;
    z-index: 5;
    display: grid;
    place-items: center;
    pointer-events: none;
    background: color-mix(in srgb, var(--bg-primary) 80%, transparent);
    border: 2px dashed var(--provider-accent);
    border-radius: 8px;
    color: var(--fg-primary);
    font-weight: 600;
  }

  /* Low-power (Settings → Agent chats → Refresh rate): no decorative motion in the chat. */
  .ai-chat[data-low-power] :global(*),
  .ai-chat[data-low-power] :global(*::before),
  .ai-chat[data-low-power] :global(*::after) {
    animation: none !important;
    transition: none !important;
  }

  /* Where the agent runs, in words, beside its place chip: muted, and the first to give up room. */
  .chat-where {
    flex: 1 1 14rem;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--text-muted);
    font-size: 0.8em;
  }
</style>
