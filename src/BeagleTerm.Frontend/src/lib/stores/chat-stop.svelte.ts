/**
 * Stop, for a chat of any agent.
 *
 * One Stop for all three chats, because the failure is the same in each: a turn
 * the agent never ends leaves the panel on "working" for good. Stop asks the agent to abort; the
 * agent's own end of the turn (idle / result) is the confirmation. If none comes within
 * STOP_CONFIRM_MS of the abort request going SILENT (the backend heartbeats it while it is being
 * handled, so a slow abort is not a failed one) or the link drops, the turn is settled locally and
 * the transcript says the agent did not confirm. A second click settles at once.
 */
import { flushSync, untrack } from 'svelte';
import { startPendingAttempt } from './agent-attempt';
import type { AiChatSession } from './ai-chat.svelte';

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

export interface ChatStopProvider {
  /** Asks the agent to abort; see `onAbortRequest` of AiChat. Undefined: it has no interrupt. */
  readonly onAbortRequest?: (session: AiChatSession) => string | null | void;
  /** The turn was settled here, without the agent. */
  onSettled(): void;
}

/** Call while the chat's component is created: it watches the session for the turn's end. */
export function createChatStop(session: AiChatSession, provider: ChatStopProvider) {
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
    provider.onSettled();
    // Reached from a deadline timer as well as a click: paint now (mutate first, then flush —
    // see .claude/rules/flush-sync.md).
    flushSync();
  }

  /** Asks the agent to stop its turn; asked again while it waits, settles the turn at once. */
  function stop() {
    if (!session.isProcessing) return;
    const { onAbortRequest } = provider;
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

  return {
    /** Asked, and the agent has not confirmed yet. */
    get stopping() { return stopping; },
    stop,
    /** This page's wait on a stop goes with it; the turn's state lives on the session. */
    dispose() {
      disposeStopWait?.();
      disposeStopWait = null;
    }
  };
}
