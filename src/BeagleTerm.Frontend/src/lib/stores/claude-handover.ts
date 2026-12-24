/**
 * A `/claude` chat handed over to a terminal and back (design §4.5, D8), as the window sees it.
 *
 * The session daemon owns the sequence: whether a handover may begin (not mid-turn unless the user confirmed a
 * Stop), ending the chat's CLI, starting `claude --resume` in a terminal, and whether "Back to chat" may run (only
 * once that terminal has exited — `canReturn`). The window passes the intent (`process:handover {to}`) and renders
 * the state it is sent (the reply, `process:handover` notifications, and `handover` on `process:transcript`).
 */
import { tryRequest, type RpcOutcome } from '$lib/stores/rpc';

export type ClaudeHandoverState = 'stopping' | 'terminal' | 'terminal-exited' | 'returning';

export interface ClaudeHandover {
  state: ClaudeHandoverState;
  sessionId: string | null;
  cwd: string | null;
  /** The daemon process of the terminal running `claude --resume`; null when it could not be started. */
  terminalProcessId: string | null;
  terminalLive: boolean;
  /** Why the terminal could not be started, when it could not. */
  terminalError: string | null;
  /** The daemon's verdict: Back to chat may run now. */
  canReturn: boolean;
  /** Why Back to chat cannot run yet, as the daemon words it. */
  returnBlocked: string | null;
}

const STATES: ReadonlySet<string> = new Set(['stopping', 'terminal', 'terminal-exited', 'returning']);

const str = (v: unknown): string | null => (typeof v === 'string' && v ? v : null);

/** The handover from its wire shape; null when none (an older daemon, or the chat is not handed over). */
export function parseHandover(raw: unknown): ClaudeHandover | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.state !== 'string' || !STATES.has(r.state)) return null;
  return {
    state: r.state as ClaudeHandoverState,
    sessionId: str(r.sessionId),
    cwd: str(r.cwd),
    terminalProcessId: str(r.terminalProcessId),
    terminalLive: r.terminalLive === true,
    terminalError: str(r.terminalError),
    canReturn: r.canReturn === true,
    returnBlocked: str(r.returnBlocked)
  };
}

/** What the "Open in terminal" action shows: enabled, or why not. */
export function openInTerminalBlocked(opts: {
  sessionId: string | null;
  connected: boolean;
  handedOver: boolean;
  busy: boolean;
  /** A finished thread its host stopped: no process holds the conversation to hand over. */
  resting?: boolean;
}): string | null {
  if (opts.handedOver) return 'This chat is already continuing in a terminal.';
  if (opts.busy) return 'Handing over…';
  if (opts.resting) return 'This thread is stopped. Send it a message to start it again first.';
  if (!opts.connected) return 'Claude is not running in this chat.';
  if (!opts.sessionId) return 'Claude has not started its conversation yet — wait for it to connect.';
  return null;
}

/** The standing notice a handed-over chat shows, with Back to chat (enabled by the daemon's verdict). */
export function handoverNotice(h: ClaudeHandover, onBack: () => void): {
  message: string;
  onRestart: () => void;
  restartLabel: string;
  restartDisabledReason: string | null;
} {
  let message: string;
  if (h.terminalError) {
    message = `The terminal could not be opened (${h.terminalError}). Back to chat resumes the conversation here.`;
  } else if (h.state === 'terminal' || h.state === 'stopping') {
    message = 'Continuing in a terminal. Exit Claude there (/exit) to come back to this chat.';
  } else if (h.state === 'returning') {
    message = 'Coming back to the chat…';
  } else {
    message = 'Continuing in a terminal — the terminal has exited. Back to chat resumes the conversation here.';
  }
  return {
    message,
    onRestart: onBack,
    restartLabel: 'Back to chat',
    restartDisabledReason: h.canReturn ? null : (h.returnBlocked ?? 'Not yet.')
  };
}

export interface HandoverReply {
  processId?: string;
  sessionManagerId?: string;
  handover?: unknown;
  /** Back to chat: the new chat process, which replays the whole conversation when attached. */
  chatProcessId?: string;
  sessionId?: string;
  cwd?: string;
}

/** Silence budget: a confirmed Stop waits for the turn to end (up to the daemon's own bound), then a spawn. */
const HANDOVER_SILENCE_MS = 30_000;

/** Asks the daemon to hand the chat over (`to: 'terminal'`) or bring it back (`to: 'chat'`). */
export function requestHandover(params: {
  processId: string;
  sessionManagerId?: string;
  to: 'terminal' | 'chat';
  confirmStop?: boolean;
  cols?: number;
  rows?: number;
}): Promise<RpcOutcome<HandoverReply>> {
  return tryRequest<HandoverReply>('process:handover', {
    processId: params.processId,
    to: params.to,
    ...(params.sessionManagerId ? { sessionManagerId: params.sessionManagerId } : {}),
    ...(params.confirmStop ? { confirmStop: true } : {}),
    ...(params.cols ? { cols: params.cols } : {}),
    ...(params.rows ? { rows: params.rows } : {})
  }, { timeoutMs: HANDOVER_SILENCE_MS });
}

/** The daemon's reason on a refused handover (`code` on the error reply), or null. */
export function handoverRefusalCode(error: { payload?: unknown }): string | null {
  const p = error.payload as { code?: unknown } | undefined;
  return typeof p?.code === 'string' ? p.code : null;
}

/** The stream-json `system` subtype of the line the daemon writes where a chat came back from a terminal. */
export const HANDOVER_MARKER_SUBTYPE = 'beagleterm_handover';

/** What "Open as chat panel" needs from the window: the request, a yes/no question, and opening the chat. */
export interface TerminalToChatDeps {
  request?: typeof requestHandover;
  /** Asked with the daemon's own words (what will be stopped); true goes ahead. */
  confirm: (question: string) => boolean | Promise<boolean>;
  /** Opens the /claude chat attached to the daemon's new chat process. */
  open: (chatProcessId: string, sessionManagerId: string | undefined) => void;
  /** Tells the user why nothing happened. */
  notify: (message: string) => void;
}

/**
 * "Open as chat panel" on a terminal running Claude: the daemon ends the CLI there and resumes the same conversation
 * in a /claude chat (ProcessRpcHandler.ClaudeTerminalToChat). Everything is the daemon's verdict — this only asks the
 * user when the daemon says background work would be stopped, in the daemon's words, and opens what it started.
 * Resolves to the chat's process id, or null when nothing was opened.
 */
export async function openTerminalAsChat(
  terminal: { processId: string; sessionManagerId?: string },
  deps: TerminalToChatDeps
): Promise<string | null> {
  const request = deps.request ?? requestHandover;
  let outcome = await request({ processId: terminal.processId, sessionManagerId: terminal.sessionManagerId, to: 'chat' });
  if (!outcome.ok && handoverRefusalCode(outcome.error) === 'background-work') {
    if (!(await deps.confirm(`${outcome.error.message}\n\nOpen it as a chat panel anyway?`))) return null;
    outcome = await request({ processId: terminal.processId, sessionManagerId: terminal.sessionManagerId, to: 'chat', confirmStop: true });
  }
  if (!outcome.ok) {
    deps.notify(outcome.error.message);
    return null;
  }
  const chatId = outcome.value.chatProcessId;
  if (!chatId) {
    deps.notify('Claude did not start in a chat.');
    return null;
  }
  deps.open(chatId, outcome.value.sessionManagerId ?? terminal.sessionManagerId);
  return chatId;
}
