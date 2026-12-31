/**
 * The daemon-owned prompt queue of an agent chat (design §6.1, D2) as the window sees it.
 *
 * The queue is the session daemon's: it decides when an item is sent (one per turn that ends normally),
 * when the queue pauses, and when a pending upgrade holds it. The window only passes facts — the user's
 * ops — and renders the state it is sent. Nothing here decides what is sent.
 *
 * One store for both adapters. An ACP chat's queue is addressed by its session id (`acp:queue`, its state on
 * `acp:attached` and `acp:queue` notifications); a `/claude` chat's by its process id (`process:queue`, its state
 * on `process:attached` / `process:transcript` and `process:queue` notifications). Only the target differs.
 */
import { tryRequest, type RpcOutcome } from '$lib/stores/rpc';

export type ChatQueueItemState = 'queued' | 'dispatching' | 'delivered' | 'uncertain' | 'moving';

export interface ChatQueueItem {
  id: string;
  text: string;
  state: ChatQueueItemState;
  createdAt: number;
  /** Added by Interrupt & send (or Send now while a turn ran). */
  interrupt: boolean;
  /** `moving` and its folder is made: the window that asked for the thread starts it now. */
  threadReady: boolean;
  /** `moving`, and why its thread cannot start yet: too many agents run on that host. */
  waiting?: string;
  /** It looks like separate work, says the host's judge: a short title for it. The user decides. */
  suggested?: string;
  /** `moving` by itself, not asked for by a window: the host's title for it. */
  auto?: string;
}

/** What a project does with waiting messages that look like separate work: mark them, move them, or nothing. */
export type ThreadMode = 'ask' | 'auto' | 'off';

export function isThreadMode(value: unknown): value is ThreadMode {
  return value === 'ask' || value === 'auto' || value === 'off';
}

export const THREAD_MODES: readonly { value: ThreadMode; label: string; hint: string }[] = [
  { value: 'ask', label: 'Ask me', hint: 'Marks the message; you start the thread' },
  { value: 'auto', label: 'Move by themselves', hint: 'Starts the thread, with Undo' },
  { value: 'off', label: 'Off', hint: 'Nothing is checked or sent to a model' }
];

/** The host's judge of waiting messages, for this chat's project. */
export interface ChatJudge {
  mode: ThreadMode;
  /** It failed several times: nothing is checked until then (epoch ms). */
  restsUntil: number | null;
}

/** A thread this chat started (docs/design/chat-threads.md), as the daemon lists it. */
export interface ChatThreadRow {
  /** The id of the message it was started for; every op on the thread names it. */
  id: string;
  /** That message, word for word. */
  text: string;
  /** The process of the thread's own `/claude` chat. */
  chatId: string;
  branch: string;
  /** Files of the project folder with uncommitted changes, which the thread's copy does not have. */
  uncommitted: number;
  /** How its last turn ended; null while it works, and before it first finished. */
  result: ChatThreadResult | null;
  /** The user asked that Claude hear of the result: it goes with the next message sent here. */
  telling: boolean;
  /** Claude has heard of this result. */
  told: boolean;
}

export interface ChatThreadResult {
  /** `done`, `failed`, `cancelled` or `exited`; null when its end said neither success nor failure. */
  outcome: string | null;
  /** The last thing the thread's agent said; null when it said nothing. */
  message: string | null;
  /** How many files it changed; null when that could not be read. */
  files: number | null;
  /** The first of them. */
  names: string[];
  /** The host can show the changes. */
  review: boolean;
}

/** Claude did not take a message, which is in the queue again and waits for this. */
export interface ChatRefusal {
  why: 'signed-out' | 'limit';
  /** When the limit ends (epoch ms); null when Claude did not say. */
  until: number | null;
  /** The user chose that the queue goes on by itself then. */
  goesOn: boolean;
}

export interface ChatQueueState {
  items: ChatQueueItem[];
  /** Why the queue is not draining, composed by the daemon; null while it drains. */
  paused: string | null;
  /** A pending upgrade or shutdown holds it at turn end. */
  heldForUpgrade: boolean;
  /** The item an Interrupt & send is waiting to send, once the turn ends. */
  interrupting: string | null;
  /** The threads this chat started and still lists. */
  threads: ChatThreadRow[];
  /**
   * A result waits to go with the next message: that message must be sent by the daemon, which adds it. True also when
   * the thread itself was hidden since.
   */
  telling: boolean;
  /** Absent when the host judges nothing. */
  judge?: ChatJudge;
  /** The daemon could not write these prompts to disk and keeps trying: a restart now would lose them. */
  notSaved?: boolean;
  /** Why the last save failed, composed by the daemon. */
  saveProblem?: string;
  /** A prompt waits only because it can't be saved: the user may send it all the same. */
  canSendUnsaved?: boolean;
  /** Absent when nothing was refused, or what it waited for is there. */
  refusal?: ChatRefusal;
}

export const EMPTY_QUEUE: ChatQueueState = Object.freeze({
  items: [], paused: null, heldForUpgrade: false, interrupting: null, threads: [], telling: false
}) as ChatQueueState;

const STATES: ReadonlySet<string> = new Set(['queued', 'dispatching', 'delivered', 'uncertain', 'moving']);

function readItem(raw: unknown): ChatQueueItem | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.id !== 'string' || !r.id || typeof r.text !== 'string') return null;
  return {
    id: r.id,
    text: r.text,
    state: typeof r.state === 'string' && STATES.has(r.state) ? r.state as ChatQueueItemState : 'queued',
    createdAt: typeof r.createdAt === 'number' ? r.createdAt : 0,
    interrupt: r.interrupt === true,
    threadReady: !!r.thread && typeof r.thread === 'object',
    ...(typeof r.waiting === 'string' && r.waiting ? { waiting: r.waiting } : {}),
    ...(typeof r.suggested === 'string' && r.suggested ? { suggested: r.suggested } : {}),
    ...(typeof r.auto === 'string' && r.auto ? { auto: r.auto } : {})
  };
}

function readRefusal(raw: unknown): ChatRefusal | null {
  const r = raw as { why?: unknown; until?: unknown; goesOn?: unknown } | null | undefined;
  if (r?.why !== 'signed-out' && r?.why !== 'limit') return null;
  return { why: r.why, until: typeof r.until === 'number' ? r.until : null, goesOn: r.goesOn === true };
}

function readJudge(raw: unknown): ChatJudge | null {
  const r = raw as { mode?: unknown; restsUntil?: unknown } | null | undefined;
  return isThreadMode(r?.mode) ? { mode: r.mode, restsUntil: typeof r.restsUntil === 'number' ? r.restsUntil : null } : null;
}

function readThread(raw: unknown): ChatThreadRow | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.id !== 'string' || !r.id || typeof r.text !== 'string' || typeof r.chatId !== 'string' || !r.chatId) return null;
  return {
    id: r.id,
    text: r.text,
    chatId: r.chatId,
    branch: typeof r.branch === 'string' ? r.branch : '',
    uncommitted: typeof r.uncommitted === 'number' ? r.uncommitted : 0,
    result: readResult(r.result),
    telling: r.telling === true,
    told: r.told === true
  };
}

function readResult(raw: unknown): ChatThreadResult | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  return {
    outcome: typeof r.outcome === 'string' ? r.outcome : null,
    message: typeof r.message === 'string' && r.message ? r.message : null,
    files: typeof r.files === 'number' ? r.files : null,
    names: Array.isArray(r.names) ? r.names.filter((n): n is string => typeof n === 'string') : [],
    review: r.review === true
  };
}

/** The queue from its wire shape; null when the payload carries none (an older daemon). */
export function parseChatQueue(raw: unknown): ChatQueueState | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const judge = readJudge(r.judge);
  const refusal = readRefusal(r.refusal);
  const items = Array.isArray(r.items) ? r.items.map(readItem).filter((i): i is ChatQueueItem => i !== null) : [];
  return {
    items,
    paused: typeof r.paused === 'string' && r.paused ? r.paused : null,
    heldForUpgrade: r.heldForUpgrade === true,
    interrupting: typeof r.interrupting === 'string' && r.interrupting ? r.interrupting : null,
    threads: Array.isArray(r.threads) ? r.threads.map(readThread).filter((t): t is ChatThreadRow => t !== null) : [],
    telling: r.telling === true,
    ...(judge ? { judge } : {}),
    ...(r.notSaved === true ? { notSaved: true } : {}),
    ...(typeof r.saveProblem === 'string' && r.saveProblem ? { saveProblem: r.saveProblem } : {}),
    ...(r.canSendUnsaved === true ? { canSendUnsaved: true } : {}),
    ...(refusal ? { refusal } : {})
  };
}

/** The prompt the daemon just handed to the agent (`sent` on `acp:queue`), or null. */
export function parseSentItem(raw: unknown): ChatQueueItem | null {
  return readItem(raw);
}

/**
 * What Enter does in the composer of a chat whose provider has a queue: a plain Enter while a turn runs
 * queues; Ctrl+Enter (or Cmd+Enter) is Interrupt & send, whether or not a turn runs (the daemon sends at
 * once when none does); a plain Enter with no turn running sends as it always did. Alt+Enter starts a thread
 * with it (`newThread`), whether or not a turn runs.
 */
export type ComposerSendAction = 'send' | 'queue' | 'interrupt' | 'thread';

export function composerSendAction(isProcessing: boolean, modifier: boolean, newThread = false): ComposerSendAction {
  if (newThread) return 'thread';
  if (modifier) return 'interrupt';
  return isProcessing ? 'queue' : 'send';
}

export type ChatQueueOp =
  | { op: 'add'; text: string }
  | { op: 'interrupt'; text: string }
  | { op: 'thread'; text: string }
  | { op: 'edit'; itemId: string; text: string }
  | { op: 'sendNow' | 'remove' | 'resend' | 'discard' | 'thread' | 'threadUndo' | 'threadBack' | 'threadHide' | 'threadTell' | 'keepHere'; itemId: string }
  | { op: 'judgeMode'; text: ThreadMode }
  /** Whether the queue goes on by itself when Claude's usage limit ends. */
  | { op: 'limitWait'; text: 'on' | 'off' }
  /** Sends what waits only because it can't be saved, and the next ones too until saving works again. */
  | { op: 'sendUnsaved' }
  | { op: 'resume' };

/** Which chat's queue an op is for: an ACP session, or a `/claude` chat's process on its session manager. */
export type ChatQueueTarget =
  | { kind: 'acp'; sessionId: string }
  | { kind: 'process'; processId: string; sessionManagerId?: string };

/** Sends one op to the daemon (`acp:queue` / `process:queue`); the reply carries the queue after it. */
export function sendQueueOp(
  target: ChatQueueTarget,
  op: ChatQueueOp
): Promise<RpcOutcome<{ queue?: unknown }>> {
  if (target.kind === 'acp') {
    return tryRequest<{ queue?: unknown }>('acp:queue', { sessionId: target.sessionId, ...op });
  }
  return tryRequest<{ queue?: unknown }>('process:queue', {
    processId: target.processId,
    ...(target.sessionManagerId ? { sessionManagerId: target.sessionManagerId } : {}),
    ...op
  });
}

export interface ThreadDiff {
  diff: string;
  /** The diff was too long to send whole. */
  truncated: boolean;
}

/** What a thread of this chat changed, read by the chat's host. Only a `/claude` chat has threads. */
export function readThreadDiff(target: ChatQueueTarget, itemId: string): Promise<RpcOutcome<ThreadDiff>> {
  if (target.kind !== 'process') throw new Error('Only a /claude chat has threads.');
  return tryRequest<ThreadDiff>('process:thread-diff', {
    processId: target.processId,
    ...(target.sessionManagerId ? { sessionManagerId: target.sessionManagerId } : {}),
    itemId
  });
}

/**
 * Whether text the user is still typing looks like separate work, asked of the chat's host: its title, or none when it
 * belongs here or nothing is checked. Abort it when the text changes; the host then stops asking.
 */
export function askThreadHint(target: ChatQueueTarget, text: string, signal: AbortSignal): Promise<RpcOutcome<{ title?: string | null }>> {
  if (target.kind !== 'process') throw new Error('Only a /claude chat has threads.');
  return tryRequest<{ title?: string | null }>('process:thread-hint', {
    processId: target.processId,
    ...(target.sessionManagerId ? { sessionManagerId: target.sessionManagerId } : {}),
    text
  }, { signal });
}

/**
 * Claude Code's own sign-in on the chat's host, in the account folder the chat runs on; its page opens in the user's browser. Answers when
 * it is over, which can take the user minutes. The host then sends what the chat was refused, also when this window is gone.
 */
export function signInForChat(target: ChatQueueTarget): Promise<RpcOutcome<{ outcome?: string }>> {
  if (target.kind !== 'process') throw new Error('Only a /claude chat signs in here.');
  return tryRequest('claude-accounts:signIn', { processId: target.processId, ...(target.sessionManagerId ? { sessionManagerId: target.sessionManagerId } : {}) });
}

export function cancelSignInForChat(target: ChatQueueTarget): Promise<RpcOutcome<{ cancelled?: boolean }>> {
  if (target.kind !== 'process') throw new Error('Only a /claude chat signs in here.');
  return tryRequest('claude-accounts:signInCancel', { processId: target.processId });
}

/** Two targets name the same chat. */
export function sameQueueTarget(a: ChatQueueTarget, b: ChatQueueTarget): boolean {
  if (a.kind === 'acp' && b.kind === 'acp') return a.sessionId === b.sessionId;
  if (a.kind === 'process' && b.kind === 'process') return a.processId === b.processId;
  return false;
}

/** How many prompts wait to be sent HERE: one on its way to a thread is not one of them. */
export function waitingCount(queue: ChatQueueState): number {
  return queue.items.filter((i) => i.state !== 'moving').length;
}

/** A short label for a chip: the first line, trimmed to `max` characters. */
export function chipLabel(text: string, max = 80): string {
  const first = text.trim().split('\n', 1)[0] ?? '';
  return first.length > max ? `${first.slice(0, max - 1)}…` : first;
}
