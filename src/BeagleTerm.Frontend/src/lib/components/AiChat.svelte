<script lang="ts">
  import { time } from '$lib/utils/formats.svelte';
  import { getChatPaneControls } from './chat-pane-context';
  import { hasCompactCommand } from '$lib/utils/chat-compaction';
  import { expandOneShot, oneShotCommands } from '$lib/utils/chat-one-shots';
  import { onMount, tick, untrack, flushSync } from 'svelte';
  import { copyClickedCode, handleMarkdownClick } from '$lib/utils/markdown-actions';
  import { linkedText, pathLinkFromEvent, resolveAgentPath } from '$lib/utils/agent-path-links';
  import { linkMenu, menuPoint } from '$lib/stores/link-open.svelte';
  import { saveToComputer } from '$lib/utils/save-local';
  import { copyText } from '$lib/utils/terminal-copy';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  // marked + KaTeX load on first use, not at app start; until then replies render as plain text.
  import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
  import { attachStickToBottom, type StickToBottom } from '$lib/utils/stick-to-bottom';
  import { attentionStore } from '$lib/stores/attention.svelte';
  import StateRing from '$lib/components/StateRing.svelte';
  import AgentStatsStrip from '$lib/components/AgentStatsStrip.svelte';
  import { demandsAttention } from '$lib/utils/activity-state';
  import { highlightsQuestion } from '$lib/utils/question-placement';
  import { attentionReason } from '$lib/utils/attention-message';
  import { resolveChatEscapeAction, resolveChatCtrlC, CTRL_C_EXIT_WINDOW_MS } from '$lib/utils/chat-escape';
  import { chatActivityState, chatNeedsClock, type AiChatSession } from '$lib/stores/ai-chat.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { focusIsIdle, focusIsLost, focusMovedSince } from '$lib/utils/center-focus';
  import { startPendingAttempt } from '$lib/stores/agent-attempt';
  import type { Snippet } from 'svelte';
  import AgentCarousel from './surfaces/AgentCarousel.svelte';
  import PostMarker from './posts/PostMarker.svelte';
  import { composerSendAction } from '$lib/stores/chat-queue';
  import ChatAttachmentList from './ai/ChatAttachmentList.svelte';
  import { attachToChat, messageWithFiles } from '$lib/stores/chat-attachments.svelte';
  import { createFileIntake } from '$lib/utils/file-intake.svelte';
  import TurnFold from './ai/TurnFold.svelte';
  import { layoutTranscript, type FoldRowDetail } from '$lib/stores/chat-turn-fold';
  import AgentIcon from './AgentIcon.svelte';
  import ChatPlaceChip from './ChatPlaceChip.svelte';
  import { agentFace } from '$lib/utils/dock-identity';
  import { agentAccent } from '$lib/utils/agent-accent';
  import { themeStore } from '$lib/theme/theme.svelte';
  import { chatPlaces } from '$lib/stores/chat-places.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { whereWords } from '$lib/stores/launch-confirm.svelte';
  import { managerConnectionKey } from '$lib/utils/connection';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { chatRefresh } from '$lib/stores/chat-refresh.svelte';
  import { createPacer } from '$lib/utils/paced-value';
  import { pageVisibility } from '$lib/stores/page-visibility.svelte';
  import type { ChatMessage } from '$lib/stores/ai-chat.svelte';
  import { splitBrief, type ProjectBrief } from '$lib/utils/project-brief';
  import ProjectBriefLine from './ProjectBrief.svelte';
  import AgentCacheNote from './AgentCacheNote.svelte';

  /** Provider display configuration. */
  export interface AiChatProviderConfig {
    title: string;
    /** The agent this chat really connects to, by its `agentFace` name: its icon and colours follow from it. */
    agent: string;
    assistantLabel: string;
    emptyStateText: string;
  }

  /** Helpers exposed to the setup callback for driving shared UI state. */
  export interface AiChatHelpers {
    setActiveTool: (tool: { name: string; args: string } | null) => void;
  }

  interface Props {
    session: AiChatSession;
    provider: AiChatProviderConfig;
    /** Called in onMount; must return a cleanup function. */
    onSetup: (session: AiChatSession, helpers: AiChatHelpers) => () => void;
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
    /** Whether the input should be enabled during processing (an agent asking a question mid-turn). */
    inputEnabledDuringProcessing?: boolean;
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
    /** Placeholder override when processing. */
    processingPlaceholder?: string;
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
     * The daemon process the agent runs as, when the chat has one (/claude): what that agent posts —
     * an interview round, a plan to approve — is drawn above the transcript, as above a terminal.
     */
    surfaceOwner?: string | null;
    /** The chat's id in its host's list of paused agents (prompt-cache.svelte.ts), when that is not `surfaceOwner`. */
    promptCacheId?: string | null;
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
    session, surfaceOwner = null, promptCacheId = null, brief = null, sessionManagerId, provider, onSetup, onSendMessage, onAbortRequest, onStopSettled,
    inputEnabledDuringProcessing = false, onQueueMessage, onNewThread, queuedCount = 0, processingPlaceholder,
    desktopId,
    onClose, onEnd, onBackground, onInsertCommand,
    headerExtra, headerRightExtra, messagesExtra, belowMessages, foldRowDetail, emptyExtra, onLocalCommand, overlays,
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

  let inputRef: HTMLTextAreaElement;
  let messagesRef: HTMLDivElement;

  let activeTool: { name: string; args: string } | null = $state(null);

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
    if (!rootRef || typeof IntersectionObserver === 'undefined') return;
    const seen = new IntersectionObserver((entries) => { onScreen = entries[entries.length - 1]?.isIntersecting ?? true; });
    seen.observe(rootRef);
    return () => seen.disconnect();
  });
  $effect(() => {
    pacer.configure({ intervalMs: chatRefresh.current.intervalMs, visible: onScreen && pageVisibility.visible });
  });
  $effect(() => () => pacer.dispose());

  /** The transcript laid out around the daemon's turn folds (chat-turn-fold.ts). */
  const transcript = $derived(layoutTranscript(shownMessages, session.turnFolds));

  const helpers: AiChatHelpers = {
    setActiveTool: (tool) => { activeTool = tool; },
  };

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
      if (inputRef && !inputRef.disabled) inputRef.focus();
      else rootRef.focus({ preventScroll: true });
    });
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

  // --- Stop ----------------------------------------------------------------------------------
  // One Stop for all three chats, here in the shell, because the failure is the same in each: a
  // turn the agent never ends leaves the panel on "working" for good. Stop asks the agent to
  // abort; the agent's own end of the turn (idle / result) is the confirmation. If none comes
  // within STOP_CONFIRM_MS of the abort request going SILENT (the backend heartbeats it while it
  // is being handled, so a slow abort is not a failed one) or the link drops, the turn is settled
  // locally and the transcript says the agent did not confirm. A second click settles at once.

  /** How long a stop waits on the agent before settling the turn locally. */
  const STOP_CONFIRM_MS = 5_000;

  const STOP_UNCONFIRMED_MESSAGE =
    'Stopped — the agent did not confirm. It may still be finishing that turn on its host; '
    + 'anything more it sends for that turn is ignored.';
  const STOP_NOT_SENT_MESSAGE =
    'Stopped waiting — the stop could not be sent to the agent. It may still be working on that turn.';
  const STOP_NO_INTERRUPT_MESSAGE =
    'Stopped waiting. This agent has no interrupt over this connection, so it may still be working '
    + 'on that turn; anything more it sends for it is ignored. Close the chat to end it.';

  let stopping = $state(false);
  let disposeStopWait: (() => void) | null = null;

  function clearStopWait() {
    disposeStopWait?.();
    disposeStopWait = null;
    stopping = false;
  }

  /** Settles the running turn here, with `message` in the transcript. */
  function settleStopped(message: string) {
    clearStopWait();
    if (!session.isProcessing && !session.blockedOnUser) return;
    session.settleTurnLocally(message);
    activeTool = null;
    onStopSettled?.();
    // Reached from a deadline timer as well as a click: paint now (mutate first, then flush —
    // see .claude/rules/flush-sync.md).
    flushSync();
  }

  function stop() {
    if (!session.isProcessing) return;
    // No interrupt to ask for, or already asked and the user is not waiting any longer.
    if (!onAbortRequest) { settleStopped(STOP_NO_INTERRUPT_MESSAGE); return; }
    if (stopping) { settleStopped(STOP_UNCONFIRMED_MESSAGE); return; }

    const correlationId = onAbortRequest(session);
    if (!correlationId) { settleStopped(STOP_NOT_SENT_MESSAGE); return; }
    stopping = true;
    disposeStopWait = startPendingAttempt({
      correlationId,
      timeoutMs: STOP_CONFIRM_MS,
      onSilence: () => settleStopped(STOP_UNCONFIRMED_MESSAGE)
    });
  }

  // The agent ended the turn itself — that is the stop confirmed (or a turn that ended anyway).
  $effect(() => {
    if (session.isProcessing) return;
    untrack(() => { if (stopping || disposeStopWait) clearStopWait(); });
  });

  /**
   * Commands the SHELL answers, never sent to the agent. Exact matches only, so an agent's own
   * slash command that merely starts the same way still reaches it.
   */
  function runLocalCommand(content: string): boolean {
    if (onLocalCommand?.(content)) {
      session.inputValue = '';
      return true;
    }
    if (!pane) return false;
    if (/^\/term(inal)?-?here$|^\/term$/i.test(content)) {
      session.inputValue = '';
      pane.openTerminalBeside();
      return true;
    }
    return false;
  }

  // Compaction is the agent's own: offered only when it advertises `/compact` (Claude, codex-acp,
  // Copilot CLI and Antigravity do; opencode does not), and performed by sending that command as
  // the user would. Its progress comes back as a transcript line (chat-compaction.ts).
  const canCompact = $derived(hasCompactCommand(slashCommands));

  function compact() {
    if (session.isProcessing || !session.isConnected) return;
    const draft = session.inputValue;
    session.inputValue = '/compact';
    void sendMessage(false, false, false);
    // The button borrowed the composer: what was being typed there is still the user's.
    session.inputValue = draft;
  }

  // --- Attached files (chat-attachments.svelte.ts) ---------------------------------------------
  const attachments = $derived(session.attachments);
  $effect.pre(() => { session.attachments.sessionManagerId = sessionManagerId ?? null; });
  let filePicker: HTMLInputElement;

  function attach(files: readonly File[], folders = 0) {
    attachToChat(session, files, folders);
  }

  const intake = createFileIntake({ takes: () => true, attach, offer: (files) => attachments.offer(files) });

  /**
   * @param modifier Ctrl/Cmd held: Interrupt & send, for a provider with a queue.
   * @param newThread Alt held: its own thread.
   * @param withFiles False for a command the shell sends itself: the attached files are the user's next message's.
   */
  async function sendMessage(modifier = false, newThread = false, withFiles = true) {
    const typed = session.inputValue.trim();
    if (typed && runLocalCommand(typed)) return;
    const hasFiles = withFiles && attachments.items.length > 0;
    if ((!typed && !hasFiles) || !session.sessionId) return;
    if (session.isProcessing && !openDuringTurn) return;
    if (hasFiles && attachments.blocked) {
      attachments.note = attachments.blocked;
      return;
    }
    const content = hasFiles ? messageWithFiles(typed, attachments.take() ?? []) : typed;
    if (onQueueMessage) {
      const action = composerSendAction(session.isProcessing, modifier, newThread && onNewThread != null);
      if (action === 'thread') {
        session.inputValue = '';
        onNewThread!(session, content);
        return;
      }
      if (action !== 'send') {
        session.inputValue = '';
        onQueueMessage(session, content, action === 'interrupt');
        return;
      }
    }
    if (session.isProcessing && !inputEnabledDuringProcessing) return;
    const oneShot = expandOneShot(content, slashCommands);
    if (oneShot?.kind === 'empty') {
      // Nothing to work on: say so where the user is typing, and keep what they typed.
      session.updateStatus(oneShot.message, session.lastResponse);
      return;
    }

    // A new turn: from here the agent's output is about THIS prompt, not a stopped one.
    session.beginTurn();

    session.messages = [...session.messages, {
      id: crypto.randomUUID(),
      role: 'user',
      content: content,
      timestamp: new Date()
    }];

    session.inputValue = '';
    session.isProcessing = true;
    session.updateStatus('Thinking...', session.lastResponse);
    // A one-shot template (/summarize, /explain, ...) is shown as typed and sent expanded.
    onSendMessage(session, oneShot?.kind === 'prompt' ? oneShot.prompt : content);
  }

  function handleKeyDownInner(event: KeyboardEvent) {
    if (event.key === 'Enter' && !event.shiftKey) {
      event.preventDefault();
      sendMessage(event.ctrlKey || event.metaKey, event.altKey);
    }
    if (event.key === 'Escape') {
      // resolveChatEscapeAction: abort > background > close. A processing turn with no
      // interrupt behind it (a provider that passes no onAbortRequest) must background, never
      // close: closing kills the agent and forgets its transcript, so one "get me out"
      // keystroke would destroy running work.
      switch (resolveChatEscapeAction(session.isProcessing, onAbortRequest != null, onBackground != null)) {
        case 'abort':
          // Through the shell's stop, so Escape gets the same confirmation deadline as the button.
          stop();
          break;
        case 'background':
          if (pane) pane.leave();
          else onBackground?.();
          break;
        default:
          // A chat on a pane never ends its agent on Escape: it leaves for the terminal (the other
          // pane, or the process it came from). Closing stays the ✕'s deliberate act.
          if (pane) pane.leave();
          else onClose?.();
      }
    }
  }

  /** Set by a first Ctrl+C on an idle, empty chat; a second within the window exits. */
  let ctrlCArmed = $state(false);
  let ctrlCTimer: ReturnType<typeof setTimeout> | null = null;

  function disarmCtrlC() {
    if (ctrlCTimer) clearTimeout(ctrlCTimer);
    ctrlCTimer = null;
    ctrlCArmed = false;
  }
  $effect(() => () => { if (ctrlCTimer) clearTimeout(ctrlCTimer); });

  function hasSelectedText(): boolean {
    if (inputRef && document.activeElement === inputRef && inputRef.selectionStart !== inputRef.selectionEnd) return true;
    const sel = typeof window !== 'undefined' ? window.getSelection() : null;
    return !!sel && !sel.isCollapsed && sel.toString() !== '';
  }

  /**
   * Keys for the whole chat, not only its input: the input is disabled while a turn runs, so a
   * handler on it alone could never stop one. Ctrl+C (resolveChatCtrlC) everywhere; Escape here
   * only when the input did not already answer it.
   */
  function handleChatKeydown(event: KeyboardEvent) {
    const ctrlC = event.ctrlKey && !event.altKey && !event.metaKey && !event.shiftKey && event.key.toLowerCase() === 'c';
    if (ctrlC) {
      const action = resolveChatCtrlC({
        hasSelection: hasSelectedText(),
        isProcessing: session.isProcessing,
        hasInput: session.inputValue !== '',
        armed: ctrlCArmed
      });
      if (action === 'copy') return;
      event.preventDefault();
      event.stopPropagation();
      switch (action) {
        case 'abort': disarmCtrlC(); stop(); break;
        case 'clear': disarmCtrlC(); session.inputValue = ''; handleInput(); break;
        case 'arm':
          ctrlCArmed = true;
          if (ctrlCTimer) clearTimeout(ctrlCTimer);
          ctrlCTimer = setTimeout(() => { ctrlCTimer = null; ctrlCArmed = false; flushSync(); }, CTRL_C_EXIT_WINDOW_MS);
          break;
        case 'exit': disarmCtrlC(); (onEnd ?? onClose)?.(); break;
      }
      return;
    }
    // Ctrl pressed anew for the second Ctrl+C is a keydown of its own: a lone modifier keeps the first press.
    const loneModifier = ['Control', 'Shift', 'Alt', 'Meta'].includes(event.key);
    if (ctrlCArmed && !loneModifier) disarmCtrlC();
    if (event.key === 'Escape' && event.target !== inputRef) handleKeyDownInner(event);
  }

  // A turn disables the input, and a disabled element drops focus to the page: keep it in the
  // chat so Ctrl+C and Escape still reach this panel mid-turn.
  let rootRef = $state<HTMLDivElement>();
  /** The composer had the keyboard and lost it only to being disabled (a turn starting). */
  let composerHadFocus = false;
  $effect(() => {
    if (!inputDisabled || !rootRef || !inputRef) return;
    // Only when the composer HAD the keyboard. From the body it took focus for any turn that
    // started — an agent's own turn, or a restore replaying a conversation — which made the
    // startup focus land on whichever chat replayed last.
    const active = document.activeElement;
    if (active === inputRef || (focusIsIdle(active) && composerHadFocus)) {
      untrack(() => rootRef?.focus({ preventScroll: true }));
    }
  });

  function handleInput() {
    if (inputRef) {
      inputRef.style.height = 'auto';
      inputRef.style.height = Math.min(inputRef.scrollHeight, 200) + 'px';
    }
  }

  /** The host the agent runs on: a localhost address or a file in its output is that host's. */
  const hostId = $derived(sessionManagerId ?? pane?.sessionManagerId ?? undefined);

  /** The file a path link names on the agent's host: relative to the folder the host says the agent works in. */
  function fileOf(link: { path: string; cwd?: string }): string {
    return resolveAgentPath(link.path, link.cwd ?? place?.cwd ?? pane?.cwd);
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
    const cleanup = onSetup(session, helpers);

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
      if (inputRef && session.inputValue) {
        inputRef.style.height = 'auto';
        inputRef.style.height = Math.min(inputRef.scrollHeight, 200) + 'px';
      }
      // No focus here: every mount used to take the keyboard — each chat a restore brought back,
      // and a chat an agent opened while the user typed in a terminal. Focus comes only from a
      // request (the effect above), which only the user's own actions make.
    });

    return () => {
      if (messagesRef) {
        // 0 means "follow the end"; a reader scrolled up keeps their place (at least 1).
        session.scrollTop = stick?.following ? 0 : Math.max(1, messagesRef.scrollTop);
      }
      stick?.dispose();
      stick = null;
      // This page's wait on a stop goes with it; the turn's state lives on the session.
      disposeStopWait?.();
      disposeStopWait = null;
      cleanup();
    };
  });

  /** The composer stays open during a turn: the provider takes input then (Copilot's requests, a queue). */
  const openDuringTurn = $derived(inputEnabledDuringProcessing || onQueueMessage != null);

  const inputDisabled = $derived(
    !session.isConnected || (session.isProcessing && !openDuringTurn)
  );

  const placeholder = $derived(
    session.isProcessing && !openDuringTurn
      ? (processingPlaceholder ?? 'Waiting for response...')
      : session.isProcessing && onQueueMessage
        ? 'Enter queues · Ctrl+Enter interrupts and sends'
        : `Type a message...`
  );

  const sendDisabled = $derived(
    (!session.inputValue.trim() && !attachments.items.length) || inputDisabled || attachments.blocked !== null
  );

  // --- slash command autocomplete -------------------------------------------------------------
  // Active only while the input is a leading "/word" with no space yet: once the user types an
  // argument the command is chosen, and a popover that keeps interrupting is worse than none.
  const slashQuery = $derived.by(() => {
    const v = session.inputValue ?? '';
    const m = /^\/([\w:-]*)$/.exec(v);
    return m ? m[1].toLowerCase() : null;
  });

  // The agent's own commands, then BeagleTerm's one-shot templates it does not answer itself.
  const allSlashCommands = $derived([...slashCommands, ...oneShotCommands(slashCommands)]);

  const slashMatches = $derived.by(() => {
    if (slashQuery === null || allSlashCommands.length === 0) return [];
    return allSlashCommands
      .filter((c) => c.name.toLowerCase().includes(slashQuery))
      .sort((a, b) => {
        const ap = a.name.toLowerCase().startsWith(slashQuery) ? 0 : 1;
        const bp = b.name.toLowerCase().startsWith(slashQuery) ? 0 : 1;
        return ap - bp || a.name.localeCompare(b.name);
      })
      .slice(0, 8);
  });

  let slashIndex = $state(0);
  $effect(() => { void slashQuery; slashIndex = 0; });

  function applySlash(command: { name: string; input?: { hint?: string } | null }) {
    // Trailing space when the command takes an argument, so the user keeps typing rather than
    // having to clear a selection first.
    session.inputValue = '/' + command.name + (command.input ? ' ' : '');
    inputRef?.focus();
  }

  /** Returns true when the key was consumed by the popover. */
  function handleSlashKey(e: KeyboardEvent): boolean {
    if (slashMatches.length === 0) return false;
    switch (e.key) {
      case 'ArrowDown':
        e.preventDefault(); slashIndex = (slashIndex + 1) % slashMatches.length; return true;
      case 'ArrowUp':
        e.preventDefault();
        slashIndex = (slashIndex - 1 + slashMatches.length) % slashMatches.length; return true;
      case 'Tab':
      case 'Enter': {
        const command = slashMatches[slashIndex];
        // Typed in full, with nothing left to add: Enter sends it, as it sends any message.
        if (e.key === 'Enter' && !command.input && session.inputValue === '/' + command.name) return false;
        e.preventDefault(); applySlash(command); return true;
      }
      case 'Escape':
        e.preventDefault(); e.stopPropagation(); session.inputValue = ''; return true;
      default:
        return false;
    }
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
<div class="ai-chat" data-low-power={chatRefresh.current.lowPower || undefined} style="--provider-accent: {accent.ink}; --provider-fill: {accent.fill}; --provider-fill-hover: {accent.fillHover}; --provider-on-fill: {accent.onFill}" bind:this={rootRef} tabindex="-1" role="group" aria-label="{provider.title} chat"
  onkeydown={handleChatKeydown}
  {...intake.on}
  onfocusin={() => (userInChat = true)}
  onfocusout={(e) => { if (!(e.relatedTarget instanceof Node && rootRef?.contains(e.relatedTarget))) userInChat = false; }}
  data-asking={highlightsQuestion(panelState, userInChat) ? '' : undefined}>
  <StateRing state={panelState} still seen={!highlightsQuestion(panelState, userInChat)} />
  <div class="chat-header">
    <div class="header-left">
      <AgentIcon agent={provider.agent} />
      <span class="title">{provider.title}</span>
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
      <span class="status" class:connected={session.isConnected} title={session.status}>{session.status}</span>
    </div>
    <div class="header-right">
      {#if headerRightExtra}
        {@render headerRightExtra()}
      {/if}
      {#if canCompact && session.isConnected}
        <button
          type="button"
          class="background-btn"
          data-testid="chat-compact"
          disabled={session.isProcessing}
          onclick={compact}
          title="Have the agent summarize the conversation so far to free context (its own /compact)"
        >Compact</button>
      {/if}
      {#if session.isProcessing}
        <button
          type="button"
          class="abort-btn"
          data-testid="chat-stop"
          onclick={stop}
          title={stopping ? 'Waiting for the agent to stop — click again to stop waiting now' : 'Stop response (Escape)'}
        >{stopping ? 'Stopping…' : 'Stop'}</button>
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
      <!-- Always present and never waits on the host: the overlay goes at once, and the close
           itself is confirmed in the background (agent-close), with a toast when it is not. -->
      <button type="button" class="close-btn" data-testid="chat-close" data-panel-close onclick={() => onClose?.()}
        title={pane ? 'Close: the agent keeps running, on the dock' : 'Close (Escape)'}
        aria-label={pane ? 'Close the chat (the agent keeps running)' : 'Close the chat'}>
        ✕
      </button>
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
  {#if surfaceOwner}<AgentCarousel owners={[surfaceOwner]} {desktopId} />{/if}

  {#if brief}<ProjectBriefLine {brief} />{/if}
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

  {#if slashMatches.length > 0}
    <div class="slash-popover" role="listbox" aria-label="Agent commands">
      {#each slashMatches as cmd, i (cmd.name)}
        <button
          type="button"
          class="slash-item"
          role="option"
          aria-selected={i === slashIndex}
          data-highlighted={i === slashIndex}
          onmouseenter={() => (slashIndex = i)}
          onmousedown={(e) => { e.preventDefault(); applySlash(cmd); }}
        >
          <span class="slash-name">/{cmd.name}</span>
          {#if cmd.input?.hint}<span class="slash-hint">{cmd.input.hint}</span>{/if}
          {#if cmd.description}<span class="slash-desc">{cmd.description}</span>{/if}
        </button>
      {/each}
    </div>
  {/if}

  {#if ctrlCArmed}
    <div class="ctrl-c-hint" data-testid="chat-ctrl-c-hint" role="status">Press Ctrl+C again to exit (ends the agent)</div>
  {/if}
  {#if session.isConnected && !session.isProcessing}
    <AgentCacheNote agentId={promptCacheId ?? surfaceOwner} forMessage inset onCompact={canCompact ? compact : undefined} />
  {/if}
  <ChatAttachmentList {attachments} />
  <div class="input-area">
    <input bind:this={filePicker} type="file" multiple hidden data-testid="chat-attach-input"
      onchange={() => { attach([...(filePicker.files ?? [])]); filePicker.value = ''; inputRef?.focus(); }} />
    <button
      type="button"
      class="attach-btn"
      data-testid="chat-attach"
      aria-label="Attach files"
      title="Attach files (or paste or drop them here)"
      disabled={!session.isConnected}
      onclick={() => filePicker.click()}
    >
      <svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
        <path d="M21 11.5l-8.8 8.8a5.6 5.6 0 0 1-8-8l9-9a3.8 3.8 0 0 1 5.4 5.4l-9 9a1.9 1.9 0 0 1-2.7-2.7l8.2-8.2" />
      </svg>
    </button>
    <textarea
      bind:this={inputRef}
      bind:value={session.inputValue}
      oninput={handleInput}
      onfocus={() => { composerHadFocus = true; noteSeen(); }}
      onblur={(e) => { if (e.relatedTarget || !inputRef?.disabled) composerHadFocus = false; }}
      onkeydown={(e) => { if (!handleSlashKey(e)) handleKeyDownInner(e); }}
      placeholder={placeholder}
      aria-label="Message {provider.title}"
      disabled={inputDisabled}
      rows="1"
    ></textarea>
    <button
      type="button"
      class="send-btn"
      aria-label={session.isProcessing && onQueueMessage ? 'Queue the message' : 'Send the message'}
      onclick={() => sendMessage()}
      disabled={sendDisabled}
      title={attachments.blocked ?? (session.isProcessing && onQueueMessage ? 'Queue (Enter) · Interrupt and send (Ctrl+Enter)' : 'Send (Enter)')
        + (onNewThread ? ' · New thread (Alt+Enter)' : '')}
    >
      {#if session.isProcessing && !openDuringTurn}
        <span class="spinner"></span>
      {:else}
        &#10148;
      {/if}
    </button>
  </div>

  {#if intake.dropping}
    <div class="drop-files" data-testid="chat-drop">Drop to attach to your message</div>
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

  .slash-popover {
    margin: 0 0.5rem;
    max-height: 14rem;
    overflow-y: auto;
    background: var(--surface-base, #181818);
    border: 1px solid var(--border, #3a3a3a);
    border-radius: 6px;
    padding: 0.2rem;
  }
  .slash-item {
    display: grid;
    grid-template-columns: auto auto 1fr;
    gap: 0.5rem;
    align-items: baseline;
    width: 100%;
    font: inherit;
    font-size: 0.78rem;
    text-align: left;
    background: none;
    border: 0;
    color: var(--text-primary, #ddd);
    padding: 0.25rem 0.5rem;
    border-radius: 4px;
    cursor: pointer;
  }
  .slash-item[data-highlighted='true'] { background: var(--surface-selected, #2a3f5f); }
  .slash-name { font-weight: 600; }
  .slash-hint { opacity: 0.7; font-style: italic; }
  .slash-desc {
    opacity: 0.6;
    overflow: hidden;
    text-overflow: ellipsis;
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

  .chat-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: var(--spacing-sm) var(--spacing-md);
    background: linear-gradient(90deg, var(--bg-tertiary) 0%, color-mix(in srgb, var(--provider-accent) 15%, var(--bg-tertiary)) 100%);
    border-bottom: 1px solid var(--provider-accent);
    flex-shrink: 0;
  }

  .header-left {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    /* The place chip shrinks (ellipsis) before the header's controls do. */
    min-width: 0;
  }

  .title {
    font-weight: 600;
    color: var(--provider-accent);
  }

  .status {
    font-size: 0.8em;
    color: var(--fg-muted);
    padding: 2px 8px;
    border-radius: 10px;
    background: var(--bg-secondary);
    min-width: 3.5em;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .status.connected {
    color: var(--accent-green);
    background: color-mix(in srgb, var(--accent-green) 15%, var(--bg-secondary));
  }

  .header-right {
    display: flex;
    align-items: center;
    /* Two rows before the controls run over the status. */
    flex-wrap: wrap;
    justify-content: flex-end;
    gap: 4px var(--spacing-sm);
  }

  .abort-btn {
    padding: 4px 12px;
    background-color: var(--intent-error);
    border: none;
    border-radius: 4px;
    color: white;
    font-size: 0.8em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }

  .abort-btn:hover {
    background-color: color-mix(in srgb, var(--intent-error) 85%, white);
  }

  .background-btn {
    padding: 4px 12px;
    background-color: var(--intent-warning);
    border: none;
    border-radius: 4px;
    color: var(--bg-primary);
    font-size: 0.8em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }

  .background-btn:hover {
    background-color: color-mix(in srgb, var(--intent-warning) 85%, white);
  }

  .background-btn:active {
    transform: scale(0.98);
  }

  .pane-mode-btn {
    padding: 4px 10px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    cursor: pointer;
  }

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

  .markdown-error {
    margin: var(--spacing-xs) var(--spacing-sm) 0;
    padding: var(--spacing-xs) var(--spacing-sm);
    border: 1px solid var(--intent-warning, #b58900);
    border-radius: 4px;
    background: var(--bg-tertiary);
    font-size: 0.85em;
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

  .ctrl-c-hint {
    padding: 2px 12px;
    font-size: calc(11 * var(--px));
    color: var(--text-muted);
  }

  .input-area {
    display: flex;
    gap: var(--spacing-sm);
    padding: var(--spacing-md);
    background: var(--bg-secondary);
    border-top: 1px solid var(--border-color);
    flex-shrink: 0;
  }

  .input-area textarea {
    flex: 1;
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 8px;
    color: var(--fg-primary);
    font-family: var(--font-mono);
    font-size: var(--font-size);
    padding: var(--spacing-sm) var(--spacing-md);
    resize: none;
    min-height: 40px;
    max-height: 200px;
    line-height: 1.4;
  }

  .input-area textarea:focus {
    outline: none;
    border-color: var(--provider-accent);
  }

  /* The keyboard's focus is drawn, not only tinted: a border colour alone is easy to miss. */
  .input-area textarea:focus-visible {
    outline: 2px solid var(--focus-ring, var(--provider-accent));
    outline-offset: 1px;
  }

  .input-area textarea:disabled {
    opacity: 0.6;
    cursor: not-allowed;
  }

  .input-area textarea::placeholder {
    color: var(--fg-muted);
  }

  .attach-btn {
    width: 40px;
    height: 40px;
    display: flex;
    align-items: center;
    justify-content: center;
    flex-shrink: 0;
    align-self: flex-end;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 8px;
    color: var(--fg-secondary);
    cursor: pointer;
  }

  .attach-btn:hover:not(:disabled) {
    color: var(--fg-primary);
    border-color: var(--provider-accent);
  }

  .attach-btn:focus-visible {
    outline: 2px solid var(--focus-ring, var(--provider-accent));
    outline-offset: 1px;
  }

  .attach-btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  /* Over the whole chat, and never in the way of the drag it announces. */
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

  .send-btn {
    width: 40px;
    height: 40px;
    background: var(--provider-fill);
    border: none;
    border-radius: 8px;
    color: var(--provider-on-fill);
    cursor: pointer;
    display: flex;
    align-items: center;
    justify-content: center;
    font-size: 1.2em;
    transition: all 0.15s;
    flex-shrink: 0;
    align-self: flex-end;
  }

  .send-btn:hover:not(:disabled) {
    background: var(--provider-fill-hover);
  }

  .send-btn .spinner {
    border-color: color-mix(in srgb, var(--provider-on-fill) 30%, transparent);
    border-top-color: var(--provider-on-fill);
  }

  .send-btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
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

  /* Low-power (Settings → Agent chats → Refresh rate): no decorative motion in the chat. */
  .ai-chat[data-low-power] :global(*),
  .ai-chat[data-low-power] :global(*::before),
  .ai-chat[data-low-power] :global(*::after) {
    animation: none !important;
    transition: none !important;
  }
  /* Where the agent runs, in words, beside its place chip: muted, and the first to give up room. */
  .chat-where {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--text-muted);
    font-size: 0.8em;
  }
</style>
