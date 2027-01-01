/**
 * Generic AI chat session lifecycle store.
 *
 * Manages open/close/background/foreground state for any AI chat provider
 * (Claude, ACP, the legacy Copilot transcript) using a single parameterized implementation.
 *
 * All persistent chat state (messages, sessionId, inputValue, scroll position,
 * connection/processing flags) is stored here so that it survives desktop
 * switches — the component can be destroyed and remounted without data loss.
 */

import { createOpenAsks } from './open-asks.svelte';
import { tick } from 'svelte';
import { AgentStats } from './agent-stats.svelte';
import { ChatAttachments } from './chat-attachments.svelte';
import { tryRequest } from './rpc';
import { endTurn, interruptTurn } from './chat-turns';
import { clearedAsks } from './cleared-asks.svelte';
import { EXIT_PLAN_MODE, type ClaudePermissionRequest, type ClaudeQuestion } from '$lib/utils/claude-messages';
import { resolveActivityState, type ActivityState } from '$lib/utils/activity-state';
import { cursorBefore, HERE, type RecordPoint } from './chat-record';
import type { ChatTurnFold } from './chat-turn-fold';

/** Provider-specific initial state passed when opening a session. */
export interface AiChatInit {
  initialPrompt?: string;
  /** Extra provider-specific fields (e.g. `args` for Claude, `command` for ACP). */
  [key: string]: unknown;
}

interface TranscriptEntry {
  id: string;
  content: string;
  /** When it was. Missing for what was recorded before the host kept times. */
  timestamp?: Date;
  /** The record's id for the line it begins with (chat-record.ts); missing for what this window says itself. */
  record?: string;
  isStreaming?: boolean;
  /** The last entry of a turn the agent has ended (chat-turns.ts). */
  endsTurn?: true;
  /** The user stopped the turn here, or overtook it with another message. */
  interrupted?: true;
}

/** What somebody said: the user, the agent, or this app about the chat. */
export interface ProseMessage extends TranscriptEntry {
  role: 'user' | 'assistant' | 'system';
  /** The app's word that a turn failed: it stands out. */
  failed?: true;
  /**
   * The daemon's name for the text segment this prose is (`segKey` on `acp:delta`). The turn's fold
   * says by it whether the passage is short narration folded with the work.
   */
  segKey?: string;
  /** The `/claude` CLI's id for the message this is: its later parts are added to it. */
  cliMessageId?: string;
  /** How much of `content` is certain. What follows came in pieces, and the record that says it whole takes its place. */
  recorded?: number;
  usage?: {
    inputTokens?: number;
    outputTokens?: number;
    costUsd?: number;
  };
}

/**
 * A marker, not text: where a turn's work began on the wire. AiChat draws the turn's work fold (design §4.6)
 * there, or earlier — before the first prose the fold names (chat-turn-fold.ts `layoutTranscript`).
 */
export interface WorkMarker extends TranscriptEntry {
  role: 'tools';
  /** Whose turn's fold (a key of {@link AiChatSession.turnFolds}). */
  turnKey?: string;
}

/**
 * How far a tool call or a thought is. `denied`: the user said no, so it never ran. Waiting for the user is not among
 * them: that is the prompt's to say.
 */
export type WorkState = 'running' | 'done' | 'failed' | 'interrupted' | 'denied';

/** What a call changes in a file. The lines begin with `+`, `-` or a space. */
export interface FileChange {
  path: string;
  hunks: { oldStart?: number; newStart?: number; lines: string[] }[];
  /** The texts the call put in the place of others, as the CLI says it did. Not of a call that writes a whole file. */
  texts?: { before: string; after: string; all?: true }[];
  /**
   * The whole file before the call; null where there was none. Missing where the CLI did not say: it leaves out a file of more
   * than some 10,000 characters. Kept with a chat's first edit of a file only.
   */
  original?: string | null;
}

/** The subagent a call started. Its state is the call's. */
export interface SubagentInfo {
  name: string;
  assignment: string;
  /** It works on after the call that started it is answered. */
  background?: boolean;
  /** What it does now, in its agent's words. */
  doing?: string;
}

/** A tool the agent used, in its place in the transcript: `id` is the call's, `content` what came back. */
export interface ToolCallEntry extends TranscriptEntry {
  role: 'tool';
  name: string;
  input: Record<string, unknown>;
  state: WorkState;
  endedAt?: Date;
  /** The call that started the subagent this one belongs to. */
  parentId?: string;
  subagent?: SubagentInfo;
  change?: FileChange;
  /** Of questions Claude asked: each one that was answered, with the answer. */
  answers?: { question: string; answer: string }[];
  /** Lines of a file it read. */
  fileLines?: number;
  /** How much text its input holds, for {@link MAX_CHAT_CHARS}. */
  size: number;
}

/** A stretch of thinking before the agent went on. `content` is empty where its model keeps it to itself. */
export interface ThinkingEntry extends TranscriptEntry {
  role: 'thinking';
  state: WorkState;
  endedAt?: Date;
}

/** One entry of a chat's transcript, told apart by `role`. Each kind has its own renderer (ChatTranscript). */
export type ChatMessage = ProseMessage | WorkMarker | ToolCallEntry | ThinkingEntry;

/** The transcript with nothing in it still being written: what was streaming is finished, or will never be. */
export function endStreaming(messages: ChatMessage[]): ChatMessage[] {
  return messages.map((m) => (m.isStreaming ? { ...m, isStreaming: false } : m));
}

/** How a chat's agent ended by itself, as its host said it. */
export interface AgentExit {
  exitCode: number | null;
  command?: string;
  cwd?: string;
}

export interface AiChatSession {
  /** Whether the session is currently open (component mounted). */
  readonly active: boolean;
  /** Whether the session is backgrounded (component alive but hidden). */
  readonly backgrounded: boolean;
  /** Display status text from the AI provider. */
  readonly status: string;
  /** Last response snippet for sidebar preview. */
  readonly lastResponse: string;
  /** Init payload (null when session is closed). */
  readonly init: AiChatInit | null;
  /** Whether the session is visible in the foreground. */
  readonly isForeground: boolean;

  /** Persistent chat messages. */
  messages: ChatMessage[];
  /** Where in the chat's record what is said now stands ({@link HERE} outside of {@link reading}). */
  readonly point: RecordPoint;
  /** Runs `show`, whose entries take their ids and times from `point`. */
  reading(point: RecordPoint, show: () => void): void;
  /** The host's cursor for what stands in front of the first message, or null when nothing does that can be read. */
  olderBefore: string | null;
  /** The reader is up in the older part: nothing they came for is trimmed meanwhile. Plain: nothing renders it. */
  readingOlder: boolean;
  /** Puts an older page in front of what is shown. */
  addOlder(page: Pick<AiChatSession, 'messages' | 'turnFolds'>, before: string | null): void;
  /** Backend session identifier (set after creation). */
  sessionId: string | null;
  /** Stable correlation ID for matching backend responses to this session. */
  readonly correlationId: string;
  /**
   * Mints a new correlation id for a RETRIED create or attach and returns it. A retry that
   * reused the id could not tell the abandoned attempt's answer from its own: the daemon
   * serialises both attempts, so the first one's full replay arrives before the second's, and
   * with one id both were accepted — every message twice. With a fresh id the stale attempt's
   * created is ignored, and everything it replays is dropped because the chat is still unbound.
   */
  renewCorrelationId(): string;
  /** Current input field value. */
  inputValue: string;
  /** The files attached to the message being written. */
  readonly attachments: ChatAttachments;
  /** Whether the backend session is connected. */
  isConnected: boolean;
  /** Whether a response is being processed. */
  isProcessing: boolean;
  /**
   * Work the agent started that runs outside a turn — an ACP agent's terminals still running
   * (ACP client terminals). Nonzero is the chat working even between turns; it never reads as
   * stalled, because that output is the terminal's, shown in its own block, not the agent's.
   */
  backgroundWork: number;
  /** Whether the initial prompt has been sent. */
  initialPromptSent: boolean;
  /**
   * The create or attach this chat sent and has not seen answered (agent-chat-lifecycle.ts). On
   * the session, not the component, so a chat remounted while its start is out resumes waiting for
   * it instead of starting a second agent. A plain field: read from a teardown.
   */
  pendingStart: import('./agent-chat-lifecycle').PendingStart | null;
  /** The starts of this chat a later one replaced (agent-chat-lifecycle.ts). */
  readonly replacedAttempts: Set<string>;
  /**
   * The agent refused to resume the conversation this chat was opened to continue. The recovered chat
   * it replaced then holds the only copy, so this chat never closes it. A plain field, kept across
   * remounts and cleared by `open()`.
   */
  resumeRefused: boolean;
  /**
   * The `/claude` CLI this chat spawned has not said it is up yet. `resume`: it was asked to continue a
   * conversation, so an exit before that is a refusal. `continuation`: what the daemon said to continue it
   * with, sent once it is up. On the session, not the component: a CLI can refuse after its chat was
   * remounted, or while no chat is. A plain field, cleared by `open()`.
   */
  startingCli: { resume: boolean; continuation: string | null } | null;
  /**
   * The session daemon restarted under this chat's agent (`process:interrupted`, reason
   * `daemon-restarted`): what is on screen is now history, with nothing behind it. On the session,
   * not the component, so a remount (a desktop switch) shows the chat as it is instead of
   * rebinding a pipe that no longer exists. `agentSessionId` is the agent's own conversation id
   * when it was known (what a Resume continues). A plain field: read from setup and handlers only.
   */
  daemonRestarted: { agentSessionId?: string; resume?: unknown } | null;
  /**
   * The agent ended by itself while this chat was open: it offers to start over, also after a remount. With what the
   * host said of it. Plain, as {@link daemonRestarted}.
   */
  agentExit: AgentExit | null;
  /**
   * What the provider keeps about its agent beyond the transcript, across a remount — shaped by
   * the provider, read by nobody else (ACP: `acp-chat-state.svelte.ts`). On the session because a
   * desktop switch unmounts the chat while the agent runs on. Cleared by `open()` and `close()`.
   */
  providerState: unknown;
  /**
   * The directory the agent runs in, ON ITS HOST, once the provider knows it (Claude reports it on
   * its process, ACP from its init); null until then. What a relative path in the agent's output is
   * resolved against, and where "Terminal here" opens. Cleared by open() and close().
   */
  agentCwd: string | null;
  /** Saved scroll position for approximate restoration. */
  scrollTop: number;
  /** Total cost (Claude-specific, 0 otherwise). */
  totalCost: number;
  /**
   * Runtime, turns, time blocked on the user, tool calls, tokens, cost, context fill and quota —
   * what the chat's stats strip and its dock card show (agent-stats.svelte.ts). The clocks follow
   * this session's own `isProcessing` / `blockedOnUser`; the counts are recorded by the provider.
   */
  readonly stats: AgentStats;

  /**
   * The permission request on screen, or null (Claude-specific). Set, it waits behind what was asked before it
   * (open-asks.svelte.ts); null drops every one there is, and {@link settleAsk} only the one that was answered.
   */
  pendingPermission: ClaudePermissionRequest | null;
  /** The same for a question of Claude's. */
  pendingQuestion: ClaudeQuestion | null;
  settleAsk(requestId: string): void;
  /** A question the agent asked mid-turn, waiting on the user (none of today's providers set it). */
  pendingInputRequest: { question: string } | null;
  /**
   * A provider's own blocking prompt that has no typed field above — ACP's permission request.
   * The provider sets it; nobody else reads it directly. Read {@link blockedOnUser}.
   */
  providerNeedsInput: boolean;
  /**
   * The ONE answer to "is this chat stopped until the user acts?" — every pending prompt of
   * every provider. The chat's own ring (AiChat) and the overlay's tab rings both read this, so
   * they cannot disagree about a prompt one of them was never told about (the tabs used to miss
   * ACP's permission prompt; the main ring used to miss Claude's).
   */
  readonly blockedOnUser: boolean;
  /** The id of the provider's own prompt ({@link providerNeedsInput}), when it has one. */
  providerAskId: string | null;
  /** Names the one ask it is stopped on, for a clear; null when it is not. The next ask has another. */
  readonly askKey: string | null;
  /** {@link blockedOnUser}, unless the user cleared this ask: what the ring, the tab and the Inbox raise. */
  readonly asksUser: boolean;
  /**
   * Bumped by {@link requestFocus}. AiChat moves keyboard focus into its composer whenever it
   * changes — a request in the store, not a DOM query, so it reaches a chat that is only just
   * mounting (a tab switch unhides it; a restart remounts it).
   */
  readonly focusRequest: number;
  requestFocus(): void;
  /**
   * The request {@link requestFocus} made, once: where focus was when it was made, so the chat can
   * tell whether the user has moved on since. A remount does not re-run an old request — a chat
   * moved between panes by an agent's layout change used to pull the keyboard back every time.
   */
  takeFocusRequest(): { origin: Element | null } | null;
  /**
   * Bumped by {@link requestRecheck}: the chat's daemon may no longer hold the agent this chat is bound to (a reconnect's
   * re-verify found it only as a recovered transcript — the daemon was restarted or replaced under it). A chat that
   * still shows itself live re-attaches, so the daemon's own answer (`*:attached {recovered}`) puts it right.
   * `sessionManagerId`: the manager that has the agent now, when the reconnect made a new one.
   */
  readonly recheckRequest: number;
  requestRecheck(sessionManagerId?: string): void;
  /** The session the chat was started on was replaced by this one on the same host: what the chat asks goes there. */
  moveTo(sessionManagerId: string): void;
  /** The manager the last {@link requestRecheck} named. */
  readonly recheckManager: string | undefined;
  /** A request {@link requestRecheck} made that nobody has acted on. A plain field. */
  readonly recheckPending: boolean;
  /** The request {@link requestRecheck} made, once — so a remount does not re-run an old one. */
  takeRecheck(): boolean;
  /**
   * When the agent last produced ANYTHING, of any kind. Shared across /acp and /claude
   * so "has this gone quiet?" is one question with one answer, rather than three
   * providers each inventing their own clock. Advanced by updateStatus (which every provider
   * already calls on output) and by noteActivity for anything that does not change status.
   */
  readonly lastActivityAt: number;
  /** Records agent output that did not change the status text. */
  noteActivity(): void;

  /** Bridge failure info when remote session creation failed (user can choose local fallback). */
  bridgeFailure: { provider: string; reason: string } | null;

  /**
   * Each turn's work fold as the daemon last sent it (design §4.6), keyed by turn. Rendered by AiChat;
   * never computed here. On the session so a desktop switch keeps it.
   */
  readonly turnFolds: Record<string, ChatTurnFold>;
  /**
   * Applies one fold snapshot — the whole turn, replacing what was held — and puts the turn's marker
   * in the transcript the first time the turn has work to show.
   */
  applyTurnFold(fold: ChatTurnFold): void;
  /** Which folds the user opened. On the session, not the DOM: a desktop switch must not close them. */
  readonly openFolds: Record<string, boolean>;
  toggleFold(key: string): void;
  /** Whether a fold is open: a turn's work (by its key), a tool call or a thought (by its id). */
  isFoldOpen(key: string): boolean;
  /** Opens every fold, those still to come too, or folds them all again (Ctrl+O). */
  toggleAllFolds(): void;

  /**
   * Ends the running turn HERE, without the agent's word: the user pressed Stop and the agent did
   * not confirm in time (or has no interrupt at all). Not processing, no prompt pending, nothing
   * streaming, and `message` in the transcript saying what happened.
   *
   * This is the way out of a chat stuck on "working" when the host never answers. It changes
   * nothing on the host, which is why the turn is then {@link turnAbandoned}: whatever the agent
   * still sends for it must not flip the chat back to working.
   */
  settleTurnLocally(message: string): void;
  /**
   * True from {@link settleTurnLocally} until a new turn begins ({@link beginTurn}) or the agent
   * itself ends the abandoned one. Providers drop that turn's late output while it is set —
   * the user was told it stopped, and a chat that came back to life on its own would be lying.
   */
  readonly turnAbandoned: boolean;
  /** A new turn starts (the user sent a prompt): late output of an abandoned one is now live. */
  beginTurn(): void;
  /** The agent ended the abandoned turn on its own (an idle / result arrived for it). */
  endAbandonedTurn(): void;

  /** Open a new session with the given init payload. */
  open(init: AiChatInit): void;
  /**
   * End the session: reset all state here, and signal that the BACKEND session should be closed
   * too.
   *
   * That second half is indirect and load-bearing. This only clears `init`, which unmounts the
   * chat component; the component's cleanup is what actually sends `acp:close`, and it decides
   * by checking `session.active`. So calling `close()` kills the agent, while the component
   * being destroyed for any other reason (a re-render, a page teardown) leaves it running and
   * detached on its host. Reversing that — closing the agent on every unmount — is how a reload
   * used to destroy a running agent. See AcpChat.svelte's cleanup and
   * .claude/rules/cleanup-on-destroy.md.
   */
  close(): void;
  /**
   * True once `close()` has been called for the current session; cleared by `open()`.
   *
   * This is what a chat component's teardown must check to decide whether to close the
   * backend session — NOT `active`, and not `sessionId`. Svelte runs an effect's teardown with
   * every signal reverted to its value from before the batch that destroyed it (the batch's
   * "previous" snapshot), so from inside the teardown `active` is still true and `sessionId`
   * still set even though `close()` has just nulled both. A guard on `!active` was therefore
   * unreachable: no chat ever sent its `*:close`, agents ran on after their panel was closed,
   * and the layout record brought the closed chat back on the next reload. A plain field is
   * not a signal and is not reverted, which is the whole reason this one is not `$state`.
   */
  readonly closing: boolean;
  /**
   * The close under way only takes the chat off the desktop: what its host keeps of the conversation stays there
   * (`agentProcesses.dismissChat`). A plain field, as {@link closing} is; cleared by `open()`.
   */
  keepOnHost: boolean;
  /**
   * This chat is not connected to its agent, which may run all the same: in a terminal ("Open in terminal"), held by another
   * window, or silent. So the chat is not disconnected for good. Over once it connects, or its agent is seen to end.
   */
  agentMayRun: boolean;
  /** Its create or attach is out ({@link pendingStart}), for what is drawn from it. */
  readonly isStarting: boolean;
  /** Background the session (hide but keep alive). */
  background(onDone?: () => void): void;
  /** Bring a backgrounded session to the foreground. */
  foreground(): void;
  /** Update status and last response (called by the chat component). */
  updateStatus(status: string, lastResponse: string): void;
  /** No-op session created handler (session ID tracked internally by component). */
  sessionCreated(sessionId: string): void;

  /**
   * Whether a reply or error on the wire belongs to THIS chat.
   *
   * Bound (we have a session id): the payload's session id must match. Unbound: only a payload
   * answering our own create (its correlationId) or our own reattach (`attachSessionId`, the
   * session being restored) — never "any error while I have no id yet", which is how every
   * unbound chat used to display every other chat's failure (`.claude/rules/correlation-ids`:
   * null matches null). One rule for /acp and /claude, kept here so they cannot
   * drift apart again.
   */
  isOurReply(
    payload: { sessionId?: string | null; correlationId?: string },
    attachSessionId?: string | null
  ): boolean;
}

/**
 * Ceilings on what one chat keeps on screen, by count and by text. A chat lives as long as its
 * agent, which is days on a page left open; every message and tool call stayed in `messages` (and in the
 * DOM, a node for each) for all of it, and a provider's per-token work — finding the streaming message,
 * closing it at turn end — walked the whole list. The OLDEST go, behind one marker that says how
 * many; the newest message is always kept, however large.
 *
 * What goes stays in the record on the agent's host, and is read from there when the reader scrolls up
 * (`olderBefore`). The marker stands only where the host cannot be asked: it stamped none of these entries.
 */
export const MAX_CHAT_MESSAGES = 3_000;
/** Folds kept past which those whose turn is no longer on screen are dropped. */
export const MAX_TURN_FOLDS = 200;
export const MAX_CHAT_CHARS = 4_000_000;

/** The id of the marker standing where trimmed messages were; at most one per chat, always first. */
export const TRIMMED_MARKER_ID = 'ai-chat-trimmed-marker';

function trimmedMarker(count: number): ChatMessage {
  return {
    id: TRIMMED_MARKER_ID,
    role: 'system',
    content: `${count} earlier message${count === 1 ? '' : 's'} trimmed from this view.`,
    timestamp: new Date()
  };
}

const textSize = (m: ChatMessage): number => m.content.length + (m.role === 'tool' ? m.size : 0);

/**
 * Applies {@link MAX_CHAT_MESSAGES} / {@link MAX_CHAT_CHARS} to a transcript. `alreadyTrimmed` is
 * how many earlier trims removed; the result's `trimmed` is the new running total. Returns the
 * same array when nothing needs to go.
 */
export function trimChatMessages(
  messages: ChatMessage[],
  alreadyTrimmed: number,
  limits: { maxMessages?: number; maxChars?: number } = {}
): { messages: ChatMessage[]; trimmed: number; before?: string } {
  const maxMessages = limits.maxMessages ?? MAX_CHAT_MESSAGES;
  const maxChars = limits.maxChars ?? MAX_CHAT_CHARS;
  const body = messages[0]?.id === TRIMMED_MARKER_ID ? messages.slice(1) : messages;
  let chars = 0;
  for (const m of body) chars += textSize(m);
  let drop = 0;
  // The newest is never dropped: it may be the one streaming.
  while (body.length - drop > 1 && (body.length - drop > maxMessages || chars > maxChars)) {
    chars -= textSize(body[drop]);
    drop++;
  }
  if (drop === 0) return { messages, trimmed: alreadyTrimmed };
  // Cut where the record can be asked for what is in front.
  const from = body.findIndex((m, i) => i >= drop && m.record !== undefined);
  if (from >= 0) {
    const kept = body.slice(from);
    return { messages: kept, trimmed: 0, before: cursorBefore(kept) };
  }
  const trimmed = alreadyTrimmed + drop;
  return { messages: [trimmedMarker(trimmed), ...body.slice(drop)], trimmed };
}

/**
 * Says, in the transcript, that `count` of the oldest events the agent sent while this chat was
 * unmounted were not kept (the lifecycle's hold overflowed — agent-chat-lifecycle.ts). Called
 * before what WAS kept is delivered, so the notice sits where the hole is; the message being
 * streamed is closed first, so what follows the hole is not glued onto what preceded it.
 */
export function noteHeldDropped(session: Pick<AiChatSession, 'messages'>, count: number): void {
  session.messages = [
    ...endStreaming(session.messages),
    {
      ...HERE.mark(),
      role: 'system',
      content: `Part of what the agent sent while this chat was hidden was not kept (${count} updates).`
    }
  ];
}

/** The status of a chat whose agent needs a sign-in before it does anything. */
export const SIGNED_OUT = 'Signed out';

/**
 * The status as the chat's header says it: while the agent waits for the user it does nothing else, whatever it said
 * last. Signed out is such a wait too, and says what for.
 */
export function chatStatusText(session: Pick<AiChatSession, 'status' | 'blockedOnUser' | 'pendingPermission'>): string {
  if (!session.blockedOnUser || session.status === SIGNED_OUT) return session.status;
  const tool = session.pendingPermission?.tool;
  return tool ? `Waiting for you: ${tool === EXIT_PLAN_MODE ? 'plan' : tool}` : 'Waiting for you';
}

/** Says something in the transcript that neither the user nor the agent wrote. */
export function systemNote(session: Pick<AiChatSession, 'messages'> & Partial<Pick<AiChatSession, 'point'>>, content: string, failed = false): void {
  session.messages = [...session.messages, { ...(session.point ?? HERE).mark(), role: 'system', content, ...(failed ? { failed: true as const } : {}) }];
}

/**
 * The activity state of one chat, from the shared session alone. Used by the chat's own ring
 * (AiChat) and by the overlay's tab rings, so a tab and the chat it opens always agree.
 * `now` comes from the caller's clock (the shared `activityClock`, or a test's fixed time).
 */
export function chatActivityState(
  session: Pick<AiChatSession, 'isConnected' | 'isProcessing' | 'blockedOnUser' | 'lastActivityAt'>
    & Partial<Pick<AiChatSession, 'backgroundWork' | 'asksUser'>>,
  now: number
): ActivityState {
  const background = (session.backgroundWork ?? 0) > 0;
  // The user cleared what it asks: it is stopped, so neither working nor stalled, and raises nothing.
  if (session.isConnected && session.blockedOnUser && session.asksUser === false) return 'ready';
  return resolveActivityState({
    connected: session.isConnected,
    busy: session.isProcessing || background,
    blockedOnUser: session.blockedOnUser,
    // A running terminal's silence is not the agent's: with no turn in flight it is working, never stalled.
    lastActivityAt: !session.isProcessing && background ? now : session.lastActivityAt,
    now
  });
}

/**
 * Whether a chat's state could still change with nothing but the passage of time — a turn in
 * flight and not waiting on the user may go from working to stalled. Only then does anything
 * showing its state need a ticking clock.
 */
export function chatNeedsClock(session: Pick<AiChatSession, 'isProcessing' | 'blockedOnUser'>): boolean {
  return session.isProcessing && !session.blockedOnUser;
}

/**
 * Create a reactive AI chat session manager.
 *
 * @param defaultStatus - Initial status text shown while the provider starts.
 * @param onBackground - Optional callback invoked after backgrounding (e.g. show sidebar).
 */
export function createAiChatSession(
  defaultStatus = 'Starting...',
  onBackground?: () => void
): AiChatSession {
  let _init: AiChatInit | null = $state(null);
  // Deliberately NOT $state. Read from a component's teardown, which runs while Svelte has
  // reverted every signal to its pre-batch value — see the interface remarks on `closing`.
  let _closing = false;
  let _keepOnHost = false;
  let _agentMayRun = $state(false);
  // Plain for the same reason: the lifecycle reads and writes it from teardowns and handlers.
  let _pendingStart: import('./agent-chat-lifecycle').PendingStart | null = null;
  let _isStarting = $state(false);
  const _replacedAttempts = new Set<string>();
  let _resumeRefused = false;
  let _startingCli: { resume: boolean; continuation: string | null } | null = null;
  let _daemonRestarted: { agentSessionId?: string; resume?: unknown } | null = null;
  let _agentExit: AgentExit | null = null;
  // Plain: the provider's own (reactive) object, swapped only by open/close.
  let _providerState: unknown = null;
  let _backgrounded = $state(false);
  let _status = $state(defaultStatus);
  let _lastResponse = $state('');

  // Raw: an entry is replaced, never written to, so an unchanged one is known by its identity and not painted again.
  let _messages: ChatMessage[] = $state.raw([]);
  // Plain: how many messages the cap has trimmed so far (the marker's count).
  let _trimmed = 0;
  let _olderBefore: string | null = $state(null);
  let _readingOlder = false;
  // Plain: calls let go of whose result came behind the cut. The page that brings one back does not have it.
  const _endedBehindCut = new Map<string, ToolCallEntry>();
  let _point: RecordPoint = HERE;
  function setMessages(v: ChatMessage[]) {
    if (_readingOlder) { _messages = v; return; }
    const result = trimChatMessages(v, _trimmed);
    _trimmed = result.trimmed;
    if (result.before) {
      _olderBefore = result.before;
      const cutAt = result.messages[0].timestamp;
      for (const m of v.slice(0, v.length - result.messages.length))
        if (m.role === 'tool' && m.endedAt && cutAt && m.endedAt >= cutAt) _endedBehindCut.set(m.id, m);
    }
    _messages = result.messages;
  }
  let _sessionId: string | null = $state(null);
  // Regenerated on every open() — a single reused id let a late reply from a previously-closed
  // chat bind a freshly-opened chat to the dead session. See .claude/rules/correlation-ids.md.
  let _correlationId = crypto.randomUUID();
  let _inputValue = $state('');
  let _isConnected = $state(false);
  let _isProcessing = $state(false);
  let _backgroundWork = $state(0);
  let _initialPromptSent = $state(false);
  let _scrollTop = $state(0);
  let _agentCwd: string | null = $state(null);
  let _totalCost = $state(0);

  const _asks = createOpenAsks<{ requestId: string; permission?: ClaudePermissionRequest; question?: ClaudeQuestion }>();
  let _pendingInputRequest: { question: string } | null = $state(null);
  let _providerNeedsInput = $state(false);
  let _providerAskId: string | null = $state(null);
  // An ask with no id of its own is named by its place in this session's run of them.
  const _askScope = crypto.randomUUID();
  let _askCount = $state(0);
  let _wasBlocked = false;
  let _focusRequest = $state(0);
  let _recheckRequest = $state(0);
  // Plain: consumed once by the chat (takeRecheck).
  let _recheckPending = false;
  let _recheckManager: string | undefined;
  // Plain: where focus was at the request, consumed once by AiChat.
  let _pendingFocus: { origin: Element | null } | null = null;
  let _lastActivityAt = $state(Date.now());
  let _bridgeFailure: { provider: string; reason: string } | null = $state(null);
  let _turnFolds: Record<string, ChatTurnFold> = $state({});
  let _openFolds: Record<string, boolean> = $state({});
  let _allFoldsOpen = $state(false);
  // Plain: read by message handlers, never rendered.
  let _turnAbandoned = false;
  const _stats = new AgentStats();
  const _attachments = new ChatAttachments(tryRequest);
  /** Every write to processing or to a pending prompt goes past here, so the clocks follow it. */
  function syncStats() {
    const blocked = isBlocked();
    if (blocked && !_wasBlocked) _askCount++;
    _wasBlocked = blocked;
    _stats.observe(_isProcessing, blocked);
  }

  function isBlocked(): boolean {
    return _providerNeedsInput || _pendingInputRequest != null ||
      _asks.shown != null;
  }

  function askKey(): string | null {
    if (!isBlocked()) return null;
    // Several can be pending at once: the first not cleared yet, so clearing one never hides another.
    const ids = [
      ..._asks.ids,
      _providerNeedsInput ? _providerAskId : null,
      _pendingInputRequest || (_providerNeedsInput && !_providerAskId) ? `${_askScope}:${_askCount}` : null
    ].flatMap((id) => (id ? [`chat:${id}`] : []));
    return ids.find((key) => !clearedAsks.has(key)) ?? ids[0] ?? null;
  }

  function reset() {
    _agentMayRun = false;
    _pendingStart = null;
    _isStarting = false;
    _replacedAttempts.clear();
    _daemonRestarted = null;
    _agentExit = null;
    _providerState = null;
    _turnAbandoned = false;
    _init = null;
    _backgrounded = false;
    _status = defaultStatus;
    _lastResponse = '';
    _messages = [];
    _trimmed = 0;
    _olderBefore = null;
    _readingOlder = false;
    _sessionId = null;
    _inputValue = '';
    _isConnected = false;
    _isProcessing = false;
    _backgroundWork = 0;
    _initialPromptSent = false;
    _scrollTop = 0;
    _agentCwd = null;
    _totalCost = 0;
    _asks.clear();
    _pendingInputRequest = null;
    _providerNeedsInput = false;
    _providerAskId = null;
    _wasBlocked = false;
    _lastActivityAt = Date.now();
    _bridgeFailure = null;
    _turnFolds = {};
    _openFolds = {};
    _allFoldsOpen = false;
    _stats.reset();
    _attachments.clear();
  }

  return {
    get active() { return _init !== null; },
    get backgrounded() { return _backgrounded; },
    get status() { return _status; },
    get lastResponse() { return _lastResponse; },
    get init() { return _init; },
    get isForeground() { return _init !== null && !_backgrounded; },

    get messages() { return _messages; },
    set messages(v) { setMessages(v); },
    get point() { return _point; },
    reading(point, show) {
      const outer = _point;
      _point = point;
      if (point.past && point.at) _stats.readingAt(point.at.getTime());
      try { show(); } finally { _point = outer; }
    },
    get olderBefore() { return _olderBefore; },
    set olderBefore(v) { _olderBefore = v; },
    get readingOlder() { return _readingOlder; },
    set readingOlder(v) { _readingOlder = v; },
    addOlder(page, before) {
      // A message cut in two by the page's end is there twice, under one id.
      const shown = new Set(_messages.map((m) => m.id));
      const whole = page.messages.map((m) => {
        const ended = m.role === 'tool' ? _endedBehindCut.get(m.id) : undefined;
        if (ended) _endedBehindCut.delete(m.id);
        return ended ?? m;
      });
      _messages = [...whole.map((m) => (shown.has(m.id) ? { ...m, id: `${m.id}<${before ?? ''}` } : m)), ..._messages];
      _turnFolds = { ...page.turnFolds, ..._turnFolds };
      _olderBefore = before;
    },
    get sessionId() { return _sessionId; },
    set sessionId(v) { _sessionId = v; },
    get correlationId() { return _correlationId; },
    renewCorrelationId() {
      _correlationId = crypto.randomUUID();
      return _correlationId;
    },
    get inputValue() { return _inputValue; },
    set inputValue(v) { _inputValue = v; },
    attachments: _attachments,
    get isConnected() { return _isConnected; },
    set isConnected(v) { _isConnected = v; if (v) _agentMayRun = false; },
    get isProcessing() { return _isProcessing; },
    set isProcessing(v) { _isProcessing = v; syncStats(); },
    get backgroundWork() { return _backgroundWork; },
    set backgroundWork(v) { _backgroundWork = Math.max(0, v); },
    get initialPromptSent() { return _initialPromptSent; },
    set initialPromptSent(v) { _initialPromptSent = v; },
    get pendingStart() { return _pendingStart; },
    set pendingStart(v) { _pendingStart = v; _isStarting = v !== null; },
    get isStarting() { return _isStarting; },
    replacedAttempts: _replacedAttempts,
    get resumeRefused() { return _resumeRefused; },
    set resumeRefused(v) { _resumeRefused = v; },
    get startingCli() { return _startingCli; },
    set startingCli(v) { _startingCli = v; },
    get daemonRestarted() { return _daemonRestarted; },
    set daemonRestarted(v) { _daemonRestarted = v; },
    get agentExit() { return _agentExit; },
    set agentExit(v) { _agentExit = v; },
    get providerState() { return _providerState; },
    set providerState(v) { _providerState = v; },
    get scrollTop() { return _scrollTop; },
    set scrollTop(v) { _scrollTop = v; },
    get agentCwd() { return _agentCwd; },
    set agentCwd(v) { _agentCwd = v; },
    get totalCost() { return _totalCost; },
    set totalCost(v) { _totalCost = v; },
    get stats() { return _stats; },

    get pendingPermission() { return _asks.shown?.permission ?? null; },
    set pendingPermission(v) {
      if (v) _asks.add({ requestId: v.requestId, permission: v });
      else _asks.clear((ask) => !!ask.permission);
      syncStats();
    },
    get pendingQuestion() { return _asks.shown?.question ?? null; },
    set pendingQuestion(v) {
      if (v) _asks.add({ requestId: v.requestId, question: v });
      else _asks.clear((ask) => !!ask.question);
      syncStats();
    },
    settleAsk(requestId: string) { _asks.settle(requestId); syncStats(); },
    get pendingInputRequest() { return _pendingInputRequest; },
    get lastActivityAt() { return _lastActivityAt; },
    set pendingInputRequest(v) {
      // It has no id: a question that takes another's place while the chat stays blocked is a new ask.
      if (v && _pendingInputRequest && v.question !== _pendingInputRequest.question) _askCount++;
      _pendingInputRequest = v;
      syncStats();
    },
    get providerNeedsInput() { return _providerNeedsInput; },
    set providerNeedsInput(v) { _providerNeedsInput = v; syncStats(); },
    get blockedOnUser() { return isBlocked(); },
    get providerAskId() { return _providerAskId; },
    set providerAskId(v) { _providerAskId = v; },
    get askKey() { return askKey(); },
    get asksUser() {
      const key = askKey();
      return key !== null && !clearedAsks.has(key);
    },
    get focusRequest() { return _focusRequest; },
    requestFocus() {
      _pendingFocus = { origin: typeof document === 'undefined' ? null : document.activeElement };
      _focusRequest++;
    },
    takeFocusRequest() {
      const pending = _pendingFocus;
      _pendingFocus = null;
      return pending;
    },
    get recheckRequest() { return _recheckRequest; },
    get recheckManager() { return _recheckManager; },
    get recheckPending() { return _recheckPending; },
    moveTo(sessionManagerId) {
      if (_init) _init = { ..._init, sessionManagerId };
    },
    requestRecheck(sessionManagerId) {
      _recheckPending = true;
      _recheckManager = sessionManagerId;
      _recheckRequest++;
    },
    takeRecheck() {
      const pending = _recheckPending;
      _recheckPending = false;
      return pending;
    },

    get bridgeFailure() { return _bridgeFailure; },
    set bridgeFailure(v) { _bridgeFailure = v; },

    get turnFolds() { return _turnFolds; },
    applyTurnFold(fold: ChatTurnFold) {
      const key = String(fold.ordinal);
      const next: Record<string, ChatTurnFold> = { ..._turnFolds, [key]: fold };
      // Bounded like the transcript: a fold whose turn has been trimmed off the view goes with it.
      const keys = Object.keys(next);
      if (keys.length > MAX_TURN_FOLDS && !_readingOlder) {
        const shown = new Set(_messages.flatMap((m) => (m.role === 'tools' && m.turnKey ? [m.turnKey] : [])));
        for (const k of keys) if (k !== key && !shown.has(k)) delete next[k];
      }
      _turnFolds = next;
      if (fold.hasFold && !_messages.some((m) => m.role === 'tools' && m.turnKey === key)) {
        setMessages([..._messages, { ..._point.mark(), role: 'tools', content: '', turnKey: key }]);
      }
    },
    get openFolds() { return _openFolds; },
    isFoldOpen(key: string) { return _openFolds[key] ?? _allFoldsOpen; },
    toggleFold(key: string) {
      _openFolds = { ..._openFolds, [key]: !(_openFolds[key] ?? _allFoldsOpen) };
    },
    toggleAllFolds() {
      _allFoldsOpen = !_allFoldsOpen;
      _openFolds = {};
    },

    settleTurnLocally(message: string) {
      _isProcessing = false;
      _asks.clear();
      _pendingInputRequest = null;
      _providerNeedsInput = false;
      _turnAbandoned = true;
      syncStats();
      setMessages([
        ...endTurn(interruptTurn(_messages, _point.at), _point.at),
        { ..._point.mark(), role: 'system', content: message }
      ]);
      _status = 'Stopped';
      _lastActivityAt = Date.now();
    },
    get turnAbandoned() { return _turnAbandoned; },
    beginTurn() { _turnAbandoned = false; },
    endAbandonedTurn() { _turnAbandoned = false; },

    open(init: AiChatInit) {
      // Fresh correlation id per session so a late event from a prior (closed) session can't
      // match this new one and bind it to a dead backend session.
      _correlationId = crypto.randomUUID();
      _closing = false;
      _keepOnHost = false;
      _agentMayRun = false;
      _pendingStart = null;
      _isStarting = false;
      _replacedAttempts.clear();
      _resumeRefused = false;
      _startingCli = null;
      _daemonRestarted = null;
      _agentExit = null;
      _providerState = null;
      _turnAbandoned = false;
      _init = init;
      _backgrounded = false;
      _status = defaultStatus;
      _lastResponse = '';
      _messages = [];
      _trimmed = 0;
      _olderBefore = null;
      _readingOlder = false;
      _sessionId = null;
      _inputValue = '';
      _isConnected = false;
      _isProcessing = false;
      _initialPromptSent = false;
      _scrollTop = 0;
      _agentCwd = null;
      _totalCost = 0;
      _asks.clear();
      _pendingInputRequest = null;
      _providerNeedsInput = false;
      _providerAskId = null;
      _wasBlocked = false;
      _bridgeFailure = null;
      _turnFolds = {};
      _openFolds = {};
      _allFoldsOpen = false;
      _stats.reset();
      _attachments.clear();
    },

    get closing() { return _closing; },
    get keepOnHost() { return _keepOnHost; },
    set keepOnHost(v) { _keepOnHost = v; },
    get agentMayRun() { return _agentMayRun; },
    set agentMayRun(v) { _agentMayRun = v; },

    close() {
      // Set BEFORE reset, on a plain field — see the interface remarks on `closing`.
      _closing = true;
      reset();
    },

    background(onDone?: () => void) {
      _backgrounded = true;
      onBackground?.();
      if (onDone) tick().then(onDone);
    },

    foreground() {
      _backgrounded = false;
    },

    updateStatus(status: string, lastResponse: string) {
      _status = status;
      _lastResponse = lastResponse;
      _lastActivityAt = Date.now();
    },

    noteActivity() {
      _lastActivityAt = Date.now();
    },

    sessionCreated(_sessionId: string) {
      // Session ID tracked via the sessionId property.
    },

    isOurReply(payload, attachSessionId) {
      if (_sessionId !== null) return payload.sessionId === _sessionId;
      if (payload.correlationId && payload.correlationId === _correlationId) return true;
      return !!attachSessionId && payload.sessionId === attachSessionId;
    }
  };
}
