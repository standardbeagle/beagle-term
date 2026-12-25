/**
 * Typing into a terminal from the phone: the one place that sends it, reads what the session server said, and repeats a
 * refused send when the user accepts that another window has the terminal open. The terminal view, the inbox cards and
 * the Files sheet all go through here, so they say the same and offer the same "Type anyway" (`HeldNotice.svelte`).
 *
 * A held terminal is refused with the client that holds it. Accepting repeats the very request that was refused with that
 * client named (`force`): the keys go in, the window keeps the terminal and its size and shows every key. It is never an
 * attach, a resize or a takeover. The web host remembers the acceptance for this sign-in and terminal
 * (`HeldTerminalGrants`), whichever part of the phone it came from, as long as every request names the terminal by the
 * same route: nothing is remembered here.
 *
 * What can happen between the refusal and the accept is `tests/Statewalk/models/checked/phone-held-accept.kdl`.
 */
import type { RpcError, RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport } from './transport';
import { keysToBase64, refusalText } from './screen-model';

/** The terminal, and the route to the daemon that owns it (the row's `via`; null for this computer). */
export interface TypingTarget {
  processId: string;
  sessionManagerId: string | null;
}

/** Whether a terminal still asks what it asked: `unknown` while its screen is not known (a link that was lost). */
export type Asks = 'same' | 'changed' | 'unknown';

/** One send, complete: what "Type anyway" repeats. */
export interface TypingRequest {
  method: 'screen:input' | 'screen:inputAny' | 'msg:send';
  payload: Readonly<Record<string, unknown>>;
  timeoutMs?: number;
  /** What it types, as the user would name it: shown beside "Type anyway". Absent for a key or a scroll. */
  words?: string;
  /** What it was meant for may be gone by the time it is accepted: whether the terminal still asks the same. */
  stillAsked?: () => Asks | Promise<Asks>;
  /** The server took it, at once or after "Type anyway" (the compose box empties here, and nowhere earlier). */
  onTyped?: () => void;
  /** How "Type anyway" repeats it when it is more than one request: keys kept under their numbers (`typed-keys.svelte.ts`). */
  repeat?: (holderClientId: string) => Promise<TypingOutcome>;
  /** No answer says whether it went in, so it may have. */
  onUnknown?: () => void;
}

/** A send refused because a window has the terminal open: what to repeat, and who to name. */
export interface HeldSend {
  request: TypingRequest;
  holderClientId: string;
}

export interface TypingOutcome {
  /** `waiting`: kept by the phone, which sends it when the terminal can be reached. */
  kind: 'sent' | 'not-submitted' | 'waiting' | 'refused';
  text: string;
  /** The refusal's code, when it was refused. */
  code?: string;
  /** Set when the user can accept it: `acceptHeld` repeats it. */
  held: HeldSend | null;
}

interface SendReply {
  /** Typed into a terminal the computer's window holds, under this sign-in's earlier "Type anyway". */
  typedWhileHeld?: boolean | null;
  status?: string | null;
  reason?: string | null;
  holderClientId?: string | null;
}

/** Failures that do not say whether the terminal got it: a lost link, silence, a daemon lost on the way. */
const FATE_UNKNOWN: readonly string[] = ['timeout', 'disconnected', 'backend', 'delivery-uncertain'];

/** `msg:send` waits for its Enter to be confirmed. */
const MESSAGE_TIMEOUT_MS = 120_000;

const routed = (at: TypingTarget): Record<string, unknown> => (at.sessionManagerId ? { sessionManagerId: at.sessionManagerId } : {});

/** Keys at a terminal; `any` for a plain shell, which takes the Full terminal scope's request. */
export function keysRequest(at: TypingTarget, keys: string, any = false): TypingRequest {
  return { method: any ? 'screen:inputAny' : 'screen:input', payload: { processId: at.processId, data: keysToBase64(keys), ...routed(at) } };
}

/** A line for a plain shell that nobody watches go in: the session server types it only at the shell's own prompt. */
export function atPromptRequest(at: TypingTarget, line: string): TypingRequest {
  const keys = keysRequest(at, line + '\r', true);
  return { ...keys, payload: { ...keys.payload, atPrompt: true }, words: line };
}

/** A line to an agent as the user's own words, with its Enter: typed now, whatever the agent is doing (a busy TUI queues it itself). */
export function messageRequest(at: TypingTarget, line: string): TypingRequest {
  return { method: 'msg:send', payload: { processId: at.processId, text: line, ...routed(at) }, words: line, timeoutMs: MESSAGE_TIMEOUT_MS };
}

/** The server's refusal code (`secret-prompt`, `held`, …), else the transport's own failure word. */
export function refusalCode(error: RpcError): string {
  const code = refusalData(error).code;
  return typeof code === 'string' ? code : error.code;
}

function refusalData(error: RpcError): Record<string, unknown> {
  return error.payload && typeof error.payload === 'object' ? (error.payload as Record<string, unknown>) : {};
}

/** A refusal in the phone's words. Held asks a question, so only a refusal that can be accepted is worded as one. */
export function refused(request: TypingRequest, code: string | null | undefined, message: string | undefined, holder: unknown): TypingOutcome {
  const held = code === 'held' && typeof holder === 'string' && holder ? { request, holderClientId: holder } : null;
  return { kind: 'refused', text: refusalText(code === 'held' && !held ? 'user-held' : code, message), code: code ?? undefined, held };
}

export function sent(whileHeld: boolean | null | undefined): TypingOutcome {
  return { kind: 'sent', text: whileHeld ? 'Sent. Your computer’s window has it open too, and shows what you type.' : 'Sent.', held: null };
}

async function send(transport: MobileTransport, request: TypingRequest, force?: string): Promise<TypingOutcome> {
  const outcome: RpcOutcome<SendReply | null> = await transport.request<SendReply | null>(
    request.method,
    { ...request.payload, ...(force ? { force } : {}) },
    request.timeoutMs ? { timeoutMs: request.timeoutMs } : undefined
  );
  if (!outcome.ok && FATE_UNKNOWN.includes(refusalCode(outcome.error))) request.onUnknown?.();
  if (!outcome.ok) return refused(request, refusalCode(outcome.error), outcome.error.message, refusalData(outcome.error).holderClientId);
  const reply = outcome.value;
  // A message's refusal can come as the outcome of its delivery, inside an answer that is no error.
  if (request.method === 'msg:send' && reply?.status !== 'delivered') return refused(request, reply?.reason, undefined, reply?.holderClientId);
  request.onTyped?.();
  if (request.method === 'msg:send' && reply?.reason === 'not-submitted') {
    return { kind: 'not-submitted', text: 'Typed, but its Enter did not take. Press Enter below.', held: null };
  }
  return sent(reply?.typedWhileHeld);
}

/** Sends it. When a window has the terminal open, the outcome's `held` is what `acceptHeld` takes. */
export function sendTyping(transport: MobileTransport, request: TypingRequest): Promise<TypingOutcome> {
  return send(transport, request);
}

/**
 * "Type anyway": repeats exactly what was refused, naming the window that had the terminal open. Another window may have
 * it by now, which refuses it again with that one to accept; what was meant for another question is not sent at all.
 * Without a link nothing is sent either: a message would be queued, and typed into whatever is asked when it is back.
 */
export async function acceptHeld(transport: MobileTransport, held: HeldSend): Promise<TypingOutcome> {
  const notYet = (text: string): TypingOutcome => ({ kind: 'refused', text, held });
  const offline = () => transport.linkStatus() !== 'connected';
  const asks = offline() ? 'unknown' : ((await held.request.stillAsked?.()) ?? 'same');
  if (offline()) return notYet('Not connected, so nothing was sent. Type it once the phone is connected again?');
  if (asks === 'unknown') return notYet('Nothing was sent: the terminal’s screen is not here yet. Try again in a moment.');
  if (asks === 'changed') return { kind: 'refused', text: 'Nothing was sent. The terminal asks something else now.', code: 'changed', held: null };
  return held.request.repeat?.(held.holderClientId) ?? send(transport, held.request, held.holderClientId);
}
