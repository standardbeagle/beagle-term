/**
 * A chat's prompt queue as the window holds it (design §6.1): the queue the daemon last sent, the last op it
 * refused, and whether the host keeps a queue for the chat at all. Shared by both adapters (ACP and `/claude`),
 * so the state and what it does with a daemon's answer are written once.
 *
 * Kept per chat SESSION, not per component: a desktop switch remounts the chat, and what the daemon said must
 * survive that (`.claude/rules/no-dom-state`).
 */
import {
  EMPTY_QUEUE, parseChatQueue, parseSentItem, sameQueueTarget, sendQueueOp,
  type ChatQueueItem, type ChatQueueOp, type ChatQueueState, type ChatQueueTarget
} from './chat-queue';

export interface ChatQueueHolder {
  /** The daemon's prompt queue for this chat, as last sent. */
  queue: ChatQueueState;
  /** The last queue op the daemon refused, until the next op. */
  queueError: string | null;
  /** The host keeps a prompt queue for this chat: the composer queues while a turn runs. */
  queueSupported: boolean;
}

export function createChatQueueState(): ChatQueueHolder {
  let queue = $state<ChatQueueState>(EMPTY_QUEUE);
  let queueError = $state<string | null>(null);
  let queueSupported = $state(false);
  return {
    get queue() { return queue; },
    set queue(v) { queue = v; },
    get queueError() { return queueError; },
    set queueError(v) { queueError = v; },
    get queueSupported() { return queueSupported; },
    set queueSupported(v) { queueSupported = v; }
  };
}

/**
 * The queue state kept on a chat session whose provider keeps nothing else there (`/claude`), made on first use;
 * a fresh `open()` of the session starts a fresh one. ACP's lives inside its own provider state.
 */
export function chatQueueStateOf(session: { providerState: unknown }): ChatQueueHolder {
  return (session.providerState ??= createChatQueueState()) as ChatQueueHolder;
}

/**
 * The queue a daemon reply or notification carries, applied: a payload with a queue says the host keeps one.
 * Returns the prompt the daemon just handed to the agent (`sent`), which the chat shows as the user's message.
 */
export function applyQueueNotification(state: ChatQueueHolder, payload: { queue?: unknown; sent?: unknown }): ChatQueueItem | null {
  const queue = parseChatQueue(payload.queue);
  if (queue) {
    state.queueSupported = true;
    state.queue = queue;
  }
  return parseSentItem(payload.sent);
}

/**
 * The queue an attach (or a recovered chat's transcript read) carries: none means the host keeps none (an older
 * daemon), and the composer goes back to closing during a turn.
 */
export function applyAttachedQueue(state: ChatQueueHolder, raw: unknown): void {
  const queue = parseChatQueue(raw);
  state.queueSupported = queue !== null;
  state.queue = queue ?? EMPTY_QUEUE;
}

/**
 * One op on the daemon's queue. Its answer is the queue after it, or a refusal shown under the chips.
 * `current()` is the chat's target when the answer lands: an answer for a chat this one no longer is changes nothing.
 */
export async function runQueueOp(
  state: ChatQueueHolder,
  target: ChatQueueTarget,
  op: ChatQueueOp,
  current: () => ChatQueueTarget | null
): Promise<boolean> {
  const outcome = await sendQueueOp(target, op);
  const now = current();
  if (!now || !sameQueueTarget(now, target)) return outcome.ok;
  if (!outcome.ok) {
    state.queueError = outcome.error.message;
    return false;
  }
  state.queueError = null;
  const queue = parseChatQueue(outcome.value?.queue);
  if (queue) state.queue = queue;
  return true;
}
