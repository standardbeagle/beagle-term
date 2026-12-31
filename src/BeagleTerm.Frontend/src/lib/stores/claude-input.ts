/**
 * What a `/claude` chat writes to its CLI, and what becomes of a write that was refused: a prompt goes back to the
 * message box, an answer back to its question, and the transcript says why.
 */
import { flushSync } from 'svelte';
import { agentTurns } from './agent-turns.svelte';
import { systemNote } from './ai-chat.svelte';
import type { ClaudeChatContext, ClaudeChatParts } from './claude-process-link.svelte';
import { LINK_DOWN_CODE } from './late-delivery';
import { processStore } from './process.svelte';
import { NOT_RECORDED } from './chat-record';
import { buildClaudeUserMessage } from '$lib/utils/claude-pty';

/** `boundTo`: the chat's process now, or null. */
export function createClaudeInput(
  chat: ClaudeChatContext, parts: Pick<ClaudeChatParts, 'prompts'>, boundTo: () => string | null
) {
  const { session } = chat;

  /**
   * Writes to the CLI's stdin. Returns the write's correlation id (null with no process): a
   * refusal of it comes back as a `process:error` carrying that id ({@link refused}).
   * Every write that is not a prompt is remembered among the last few, so its refusal is this
   * chat's; a prompt is remembered by {@link sendPrompt}.
   */
  function send(content: string, opts?: { turnStart?: boolean }): string | null {
    const processId = boundTo();
    if (!processId) return null;
    // Name the owning session manager: without it the backend routes to the DEFAULT one, which
    // sends a remote/non-default chat's prompts and permission answers to the wrong daemon.
    const id = processStore.sendInput(processId, content, chat.sessionManagerId, opts);
    if (!opts?.turnStart) {
      otherInputIds.push(id);
      if (otherInputIds.length > MAX_OTHER_INPUT_IDS) otherInputIds.shift();
    }
    return id;
  }

  /**
   * The last prompt this chat sent (a turn start, B11): its write's id, its text, and the id of
   * the user message it shows — what a refusal takes back. Plain: nothing renders it.
   */
  let lastPrompt: { correlationId: string; text: string; messageId: string | null } | null = null;
  /** Ids of the last few non-prompt writes (answers, interrupts): their refusal is this chat's too. */
  const otherInputIds: string[] = [];
  const MAX_OTHER_INPUT_IDS = 8;

  /** Sends a prompt: the write that starts a turn, which the daemon counts. */
  function sendPrompt(text: string, messageId: string | null): boolean {
    const id = send(buildClaudeUserMessage(text), { turnStart: true });
    if (id) lastPrompt = { correlationId: id, text, messageId };
    return !!id;
  }

  /**
   * One of this chat's writes was refused (or may not have landed). Says why — worded from the
   * code, never from the daemon's text — gives a refused prompt back, and lets the spinner say
   * what the daemon says about the turn.
   */
  function refused(payload: { correlationId?: string; code?: string | null }) {
    const id = payload.correlationId;
    if (!id) return;
    const isPrompt = lastPrompt?.correlationId === id;
    const otherAt = otherInputIds.indexOf(id);
    if (!isPrompt && otherAt < 0) return;
    if (otherAt >= 0) otherInputIds.splice(otherAt, 1);
    if (payload.code === 'resting' && isPrompt && lastPrompt) {
      // Its host was just stopping it: the message waits in the queue, and starts it again.
      const prompt = lastPrompt;
      lastPrompt = null;
      chat.queueInstead(session, prompt.text, prompt.messageId);
      flushSync();
      return;
    }

    if (payload.code === 'not-recorded') {
      systemNote(session, NOT_RECORDED);
      flushSync();
      return;
    }

    const uncertain = payload.code === 'delivery-uncertain';
    const reason = payload.code === 'held-elsewhere' ? 'This chat is attached in another window.'
      : payload.code === 'process-exited' || payload.code === 'not-found' ? 'Claude is no longer running in this chat.'
      : payload.code === LINK_DOWN_CODE ? 'The link to the BeagleTerm backend is down.'
      : !session.isConnected ? 'Not connected to the host.'
      : 'Claude did not take the message.';
    const line = uncertain
      ? 'May not have been sent. Open the transcript to check before sending it again.'
      : isPrompt ? `Not sent. ${reason}` : `Your answer was not sent. ${reason}`;

    // One that may have arrived is not asked again: a second answer would reach a CLI that has moved on.
    const gone = payload.code === 'process-exited' || payload.code === 'not-found';
    if (!uncertain && !gone) parts.prompts.askAgain(id, line);
    let messages = session.messages;
    if (isPrompt && lastPrompt) {
      const prompt = lastPrompt;
      lastPrompt = null;
      // The prompt goes back where it was typed — unless something new is being typed there,
      // which is never overwritten; then the unsent message stays above the line.
      if (!session.inputValue.trim()) {
        if (prompt.messageId) messages = messages.filter((m) => m.id !== prompt.messageId);
        session.inputValue = prompt.text;
      }
    }
    session.messages = [...messages, { id: crypto.randomUUID(), role: 'system', content: line, timestamp: new Date() }];
    // What the daemon says, not what the optimistic send assumed: a prompt refused while an
    // earlier turn still runs leaves the chat working.
    const processId = boundTo();
    session.isProcessing = processId ? agentTurns.stateOf(processId)?.running ?? false : false;
    if (!session.isProcessing) session.updateStatus(session.isConnected ? 'Ready' : 'Disconnected', session.lastResponse);
    flushSync();
  }

  /** Another process reads this chat from here: a refusal of what the old one was sent is nobody's. */
  function reset() {
    lastPrompt = null;
    otherInputIds.length = 0;
  }

  return { send, sendPrompt, refused, reset };
}
