/**
 * A chat's prompt queue as the window holds it (design §6.1): the queue the daemon last sent, the last op it
 * refused, and whether the host keeps a queue for the chat at all. Shared by both adapters (ACP and `/claude`),
 * so the state and what it does with a daemon's answer are written once.
 *
 * Kept per chat SESSION, not per component: a desktop switch remounts the chat, and what the daemon said must
 * survive that (`.claude/rules/no-dom-state`).
 */
import {
  cancelSignInForChat, EMPTY_QUEUE, parseChatQueue, parseSentItem, sameQueueTarget, sendQueueOp, signInForChat,
  type ChatQueueItem, type ChatQueueOp, type ChatQueueState, type ChatQueueTarget
} from './chat-queue';

/** The sign-in this window started for a chat whose Claude is signed out. */
export interface ChatSignIn {
  /** Its page is open in the browser. */
  waiting: boolean;
  /** Why the last one came to nothing. */
  problem: string | null;
}

export interface ChatQueueHolder {
  /** The daemon's prompt queue for this chat, as last sent. */
  queue: ChatQueueState;
  /** The last queue op the daemon refused, until the next op. */
  queueError: string | null;
  /** The host keeps a prompt queue for this chat: the composer queues while a turn runs. */
  queueSupported: boolean;
  signIn: ChatSignIn;
  /** The chat's header says what Claude refuses prompts for. Kept here: the chat can be remounted before that is over. */
  saidRefusal: boolean;
  /**
   * The messages THIS window asked to start a thread for: it opens the thread's chat once the daemon has made the
   * folder. Another window showing the same chat only sees the message move.
   */
  readonly threadsAsked: Set<string>;
  /** Those it opened: the queue lists one as ready until the thread's chat has started. */
  readonly threadsOpened: Set<string>;
  /** What the daemon told before this chat's process had a name, every chat's: see {@link holdEarly}. */
  readonly early: QueueNews[];
}

/** One `process:queue`. */
export interface QueueNews { processId?: string; queue?: unknown; sent?: unknown }

const MAX_EARLY = 256;

/**
 * Keeps what is told while a chat's spawn is out: it may be about this chat, whose process has no name yet. Of each process
 * the newest queue is enough, and every message that was sent, so other chats' queue changes do not push this chat's news
 * out. Past MAX_EARLY entries the oldest goes.
 */
export function holdEarly(state: ChatQueueHolder, news: QueueNews): void {
  const older = state.early.findIndex((n) => n.processId === news.processId && !n.sent);
  if (older >= 0) state.early.splice(older, 1);
  state.early.push(news);
  if (state.early.length > MAX_EARLY) state.early.shift();
}

/** What was told early about the process this chat turned out to have, in order. The rest is let go. */
export function takeEarly(state: ChatQueueHolder, processId: string): QueueNews[] {
  return state.early.splice(0).filter((n) => n.processId === processId);
}

export function createChatQueueState(): ChatQueueHolder {
  let queue = $state<ChatQueueState>(EMPTY_QUEUE);
  let queueError = $state<string | null>(null);
  let queueSupported = $state(false);
  let signIn = $state.raw<ChatSignIn>({ waiting: false, problem: null });
  const threadsAsked = new Set<string>();
  const threadsOpened = new Set<string>();
  return {
    get queue() { return queue; },
    set queue(v) { queue = v; },
    get queueError() { return queueError; },
    set queueError(v) { queueError = v; },
    get queueSupported() { return queueSupported; },
    set queueSupported(v) { queueSupported = v; },
    get signIn() { return signIn; },
    set signIn(v) { signIn = v; },
    threadsAsked,
    threadsOpened,
    saidRefusal: false,
    early: []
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
 * Asks for a thread, for a waiting message or for text just typed, and remembers that this window asked. Typed text has
 * no id until the answer: it is the moving message the answer has and the queue had not.
 */
export async function askForThread(
  state: ChatQueueHolder,
  target: ChatQueueTarget,
  what: { itemId: string } | { text: string },
  current: () => ChatQueueTarget | null
): Promise<boolean> {
  if ('itemId' in what) state.threadsAsked.add(what.itemId);
  const before = new Set(state.queue.items.map((i) => i.id));
  const outcome = await sendQueueOp(target, { op: 'thread', ...what });
  if (!outcome.ok) {
    if ('itemId' in what) state.threadsAsked.delete(what.itemId);
  } else if ('text' in what) {
    // Read from the answer, not the state: a notification may have shown the message before the answer did.
    const made = parseChatQueue(outcome.value?.queue)?.items
      .findLast((i) => i.state === 'moving' && !before.has(i.id) && i.text === what.text);
    if (made) state.threadsAsked.add(made.id);
  }
  return applyOpOutcome(state, target, outcome, current);
}

/**
 * The threads whose folder is ready and whose chat this window opens, taken: each is returned once. Those are the ones it
 * asked for, and, while it holds the chat (`holds`), the ones that move by themselves.
 */
export function takeReadyThreads(state: ChatQueueHolder, holds = false): ChatQueueItem[] {
  const ready = state.queue.items.filter((i) => i.state === 'moving' && i.threadReady && !state.threadsOpened.has(i.id)
    && (state.threadsAsked.has(i.id) || (holds && i.auto !== undefined)));
  for (const item of ready) {
    state.threadsAsked.delete(item.id);
    state.threadsOpened.add(item.id);
  }
  return ready;
}

const SIGN_IN_PROBLEMS: Record<string, string> = {
  'timed-out': 'Nobody finished the sign-in in time. Try again.',
  failed: "Claude Code's sign-in did not finish. Try again."
};

/** A browser window has no part that signs in: only the app on the user's computer can open the page there and pass the answer on. */
function whyNoSignIn(error: { message: string; payload?: unknown }): string {
  return (error.payload as { code?: unknown } | null | undefined)?.code === 'unknown_type'
    ? 'Signing in works from the BeagleTerm app on your computer, not from a browser. The message is sent once you have signed in there.'
    : error.message;
}

/** The Sign in button. What the chat does after it is the host's: here is only shown how the sign-in went. */
export async function signInToClaude(state: ChatQueueHolder, target: ChatQueueTarget): Promise<void> {
  if (state.signIn.waiting) return;
  state.signIn = { waiting: true, problem: null };
  const outcome = await signInForChat(target);
  state.signIn = { waiting: false, problem: outcome.ok ? SIGN_IN_PROBLEMS[outcome.value?.outcome ?? ''] ?? null : whyNoSignIn(outcome.error) };
}

export async function cancelSignIn(state: ChatQueueHolder, target: ChatQueueTarget): Promise<void> {
  const outcome = await cancelSignInForChat(target);
  if (!state.signIn.waiting) return;
  if (!outcome.ok) state.signIn = { waiting: true, problem: outcome.error.message };
  // The app knows of none (it was restarted meanwhile): there is nothing left to wait for.
  else if (outcome.value?.cancelled === false) state.signIn = { waiting: false, problem: null };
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
  return applyOpOutcome(state, target, await sendQueueOp(target, op), current);
}

function applyOpOutcome(
  state: ChatQueueHolder,
  target: ChatQueueTarget,
  outcome: Awaited<ReturnType<typeof sendQueueOp>>,
  current: () => ChatQueueTarget | null
): boolean {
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
