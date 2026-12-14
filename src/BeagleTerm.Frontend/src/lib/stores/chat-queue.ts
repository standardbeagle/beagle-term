/**
 * The daemon-owned prompt queue of an agent chat (design §6.1, D2) as the window sees it.
 *
 * The queue is the session daemon's: it decides when an item is sent (one per turn that ends normally),
 * when the queue pauses, and when a pending upgrade holds it. The window only passes facts — the user's
 * ops — and renders the state it is sent (`acp:queue` notifications, and `queue` on `acp:attached`).
 * Nothing here decides what is sent.
 */
import { tryRequest, type RpcOutcome } from '$lib/stores/rpc';

export type ChatQueueItemState = 'queued' | 'dispatching' | 'delivered' | 'uncertain';

export interface ChatQueueItem {
  id: string;
  text: string;
  state: ChatQueueItemState;
  createdAt: number;
  /** Added by Interrupt & send (or Send now while a turn ran). */
  interrupt: boolean;
}

export interface ChatQueueState {
  items: ChatQueueItem[];
  /** Why the queue is not draining, composed by the daemon; null while it drains. */
  paused: string | null;
  /** A pending upgrade or shutdown holds it at turn end. */
  heldForUpgrade: boolean;
  /** The item an Interrupt & send is waiting to send, once the turn ends. */
  interrupting: string | null;
}

export const EMPTY_QUEUE: ChatQueueState = Object.freeze({
  items: [], paused: null, heldForUpgrade: false, interrupting: null
}) as ChatQueueState;

const STATES: ReadonlySet<string> = new Set(['queued', 'dispatching', 'delivered', 'uncertain']);

function readItem(raw: unknown): ChatQueueItem | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  if (typeof r.id !== 'string' || !r.id || typeof r.text !== 'string') return null;
  return {
    id: r.id,
    text: r.text,
    state: typeof r.state === 'string' && STATES.has(r.state) ? r.state as ChatQueueItemState : 'queued',
    createdAt: typeof r.createdAt === 'number' ? r.createdAt : 0,
    interrupt: r.interrupt === true
  };
}

/** The queue from its wire shape; null when the payload carries none (an older daemon). */
export function parseChatQueue(raw: unknown): ChatQueueState | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const items = Array.isArray(r.items) ? r.items.map(readItem).filter((i): i is ChatQueueItem => i !== null) : [];
  return {
    items,
    paused: typeof r.paused === 'string' && r.paused ? r.paused : null,
    heldForUpgrade: r.heldForUpgrade === true,
    interrupting: typeof r.interrupting === 'string' && r.interrupting ? r.interrupting : null
  };
}

/** The prompt the daemon just handed to the agent (`sent` on `acp:queue`), or null. */
export function parseSentItem(raw: unknown): ChatQueueItem | null {
  return readItem(raw);
}

/**
 * What Enter does in the composer of a chat whose provider has a queue: a plain Enter while a turn runs
 * queues; Ctrl+Enter (or Cmd+Enter) is Interrupt & send, whether or not a turn runs (the daemon sends at
 * once when none does); a plain Enter with no turn running sends as it always did.
 */
export type ComposerSendAction = 'send' | 'queue' | 'interrupt';

export function composerSendAction(isProcessing: boolean, modifier: boolean): ComposerSendAction {
  if (modifier) return 'interrupt';
  return isProcessing ? 'queue' : 'send';
}

export type ChatQueueOp =
  | { op: 'add'; text: string }
  | { op: 'interrupt'; text: string }
  | { op: 'edit'; itemId: string; text: string }
  | { op: 'sendNow' | 'remove' | 'resend' | 'discard'; itemId: string }
  | { op: 'resume' };

/** Sends one op to the daemon (`acp:queue`); the reply carries the queue after it. */
export function sendQueueOp(
  sessionId: string,
  op: ChatQueueOp
): Promise<RpcOutcome<{ sessionId?: string; queue?: unknown }>> {
  return tryRequest<{ sessionId?: string; queue?: unknown }>('acp:queue', { sessionId, ...op });
}

/** A short label for a chip: the first line, trimmed to `max` characters. */
export function chipLabel(text: string, max = 80): string {
  const first = text.trim().split('\n', 1)[0] ?? '';
  return first.length > max ? `${first.slice(0, max - 1)}…` : first;
}
