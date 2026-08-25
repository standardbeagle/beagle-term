/**
 * Generic AI chat session lifecycle store.
 *
 * Manages open/close/background/foreground state for any AI chat provider
 * (Claude, Copilot, etc.) using a single parameterized implementation.
 *
 * All persistent chat state (messages, sessionId, inputValue, scroll position,
 * connection/processing flags) is stored here so that it survives desktop
 * switches — the component can be destroyed and remounted without data loss.
 */

import { tick } from 'svelte';
import type { ClaudePermissionRequest, ClaudeQuestion } from '$lib/utils/claude-messages';

/** Provider-specific initial state passed when opening a session. */
export interface AiChatInit {
  initialPrompt?: string;
  /** Extra provider-specific fields (e.g. `args` for Claude, `model` for Copilot). */
  [key: string]: unknown;
}

/** Chat message stored in the session state. */
export interface ChatMessage {
  id: string;
  /**
   * `tools` is a marker, not text: it holds the place in the transcript where a run of tool
   * calls happened, and the provider renders it through AiChat's `toolBatch` snippet. Keeping
   * it in the message list is what makes tools interleave with the prose they produced instead
   * of collecting in a panel underneath it.
   */
  role: 'user' | 'assistant' | 'system' | 'tools';
  content: string;
  timestamp: Date;
  isStreaming?: boolean;
  /** Set on `tools` messages: which batch to render at this point in the transcript. */
  toolBatchId?: string;
  usage?: {
    inputTokens?: number;
    outputTokens?: number;
    costUsd?: number;
  };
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
  /** Backend session identifier (set after creation). */
  sessionId: string | null;
  /** Stable correlation ID for matching backend responses to this session. */
  readonly correlationId: string;
  /** Current input field value. */
  inputValue: string;
  /** Whether the backend session is connected. */
  isConnected: boolean;
  /** Whether a response is being processed. */
  isProcessing: boolean;
  /** Whether the initial prompt has been sent. */
  initialPromptSent: boolean;
  /** Saved scroll position for approximate restoration. */
  scrollTop: number;
  /** Total cost (Claude-specific, 0 for Copilot). */
  totalCost: number;

  /** Pending Claude permission request (Claude-specific). */
  pendingPermission: ClaudePermissionRequest | null;
  /** Pending Claude question (Claude-specific). */
  pendingQuestion: ClaudeQuestion | null;
  /** Pending Copilot input request (Copilot-specific). */
  pendingInputRequest: { question: string } | null;
  /**
   * When the agent last produced ANYTHING, of any kind. Shared across /acp, /claude and
   * /copilot so "has this gone quiet?" is one question with one answer, rather than three
   * providers each inventing their own clock. Advanced by updateStatus (which every provider
   * already calls on output) and by noteActivity for anything that does not change status.
   */
  readonly lastActivityAt: number;
  /** Records agent output that did not change the status text. */
  noteActivity(): void;

  /** Bridge failure info when remote session creation failed (user can choose local fallback). */
  bridgeFailure: { provider: string; reason: string } | null;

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
  /** Background the session (hide but keep alive). */
  background(onDone?: () => void): void;
  /** Bring a backgrounded session to the foreground. */
  foreground(): void;
  /** Update status and last response (called by the chat component). */
  updateStatus(status: string, lastResponse: string): void;
  /** No-op session created handler (session ID tracked internally by component). */
  sessionCreated(sessionId: string): void;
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
  let _backgrounded = $state(false);
  let _status = $state(defaultStatus);
  let _lastResponse = $state('');

  let _messages: ChatMessage[] = $state([]);
  let _sessionId: string | null = $state(null);
  // Regenerated on every open() — a single reused id let a late reply from a previously-closed
  // chat bind a freshly-opened chat to the dead session. See .claude/rules/correlation-ids.md.
  let _correlationId = crypto.randomUUID();
  let _inputValue = $state('');
  let _isConnected = $state(false);
  let _isProcessing = $state(false);
  let _initialPromptSent = $state(false);
  let _scrollTop = $state(0);
  let _totalCost = $state(0);

  let _pendingPermission: ClaudePermissionRequest | null = $state(null);
  let _pendingQuestion: ClaudeQuestion | null = $state(null);
  let _pendingInputRequest: { question: string } | null = $state(null);
  let _lastActivityAt = $state(Date.now());
  let _bridgeFailure: { provider: string; reason: string } | null = $state(null);

  function reset() {
    _init = null;
    _backgrounded = false;
    _status = defaultStatus;
    _lastResponse = '';
    _messages = [];
    _sessionId = null;
    _inputValue = '';
    _isConnected = false;
    _isProcessing = false;
    _initialPromptSent = false;
    _scrollTop = 0;
    _totalCost = 0;
    _pendingPermission = null;
    _pendingQuestion = null;
    _pendingInputRequest = null;
    _lastActivityAt = Date.now();
    _bridgeFailure = null;
  }

  return {
    get active() { return _init !== null; },
    get backgrounded() { return _backgrounded; },
    get status() { return _status; },
    get lastResponse() { return _lastResponse; },
    get init() { return _init; },
    get isForeground() { return _init !== null && !_backgrounded; },

    get messages() { return _messages; },
    set messages(v) { _messages = v; },
    get sessionId() { return _sessionId; },
    set sessionId(v) { _sessionId = v; },
    get correlationId() { return _correlationId; },
    get inputValue() { return _inputValue; },
    set inputValue(v) { _inputValue = v; },
    get isConnected() { return _isConnected; },
    set isConnected(v) { _isConnected = v; },
    get isProcessing() { return _isProcessing; },
    set isProcessing(v) { _isProcessing = v; },
    get initialPromptSent() { return _initialPromptSent; },
    set initialPromptSent(v) { _initialPromptSent = v; },
    get scrollTop() { return _scrollTop; },
    set scrollTop(v) { _scrollTop = v; },
    get totalCost() { return _totalCost; },
    set totalCost(v) { _totalCost = v; },

    get pendingPermission() { return _pendingPermission; },
    set pendingPermission(v) { _pendingPermission = v; },
    get pendingQuestion() { return _pendingQuestion; },
    set pendingQuestion(v) { _pendingQuestion = v; },
    get pendingInputRequest() { return _pendingInputRequest; },
    get lastActivityAt() { return _lastActivityAt; },
    set pendingInputRequest(v) { _pendingInputRequest = v; },

    get bridgeFailure() { return _bridgeFailure; },
    set bridgeFailure(v) { _bridgeFailure = v; },

    open(init: AiChatInit) {
      // Fresh correlation id per session so a late event from a prior (closed) session can't
      // match this new one and bind it to a dead backend session.
      _correlationId = crypto.randomUUID();
      _init = init;
      _backgrounded = false;
      _status = defaultStatus;
      _lastResponse = '';
      _messages = [];
      _sessionId = null;
      _inputValue = '';
      _isConnected = false;
      _isProcessing = false;
      _initialPromptSent = false;
      _scrollTop = 0;
      _totalCost = 0;
      _pendingPermission = null;
      _pendingQuestion = null;
      _pendingInputRequest = null;
      _bridgeFailure = null;
    },

    close() {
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
    }
  };
}
