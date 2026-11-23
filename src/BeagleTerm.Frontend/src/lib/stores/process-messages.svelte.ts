/**
 * Messages one process sent another through the daemon (`msg.send`, `beaglectl msg send`, the fake
 * tmux's `send-message`), as pushed in `process:message` to the window holding the recipient.
 *
 * The daemon owns the mailbox (it outlives this window, and the recipient reads it with
 * `beaglectl msg recv`); this store only remembers the latest few that reached each process this
 * window shows, so a card can say "a message arrived" without the window keeping a second copy of
 * anyone's inbox. Reading here never consumes: that is the recipient's act, on the daemon.
 */
import { flushSync } from 'svelte';
import { on } from './messages';

export interface ProcessMessageSender {
  address?: string;
  processId?: string | null;
  paneId?: string | null;
  name?: string | null;
}

export interface ProcessMessage {
  messageId: string;
  thread?: string;
  replyTo?: string | null;
  mode: 'mailbox' | 'typed';
  from: ProcessMessageSender;
  /** The recipient's address (`%N`, else its process id). */
  to?: string;
  toProcessId: string;
  text: string;
  sentAt?: string;
}

interface MessagePayload {
  messageId?: string;
  thread?: string;
  replyTo?: string | null;
  mode?: string;
  from?: ProcessMessageSender | null;
  to?: string;
  toProcessId?: string | null;
  text?: string;
  sentAt?: string;
}

/** Per recipient: enough to show what arrived recently, bounded so a chatty team cannot grow the page. */
export const MAX_KEPT_PER_PROCESS = 20;

function createProcessMessagesStore() {
  let byProcess = $state<Record<string, ProcessMessage[]>>({});
  let unsubs: Array<() => void> = [];

  function apply(payload: MessagePayload) {
    const id = payload.toProcessId;
    if (!id || !payload.messageId || typeof payload.text !== 'string') return;
    const message: ProcessMessage = {
      messageId: payload.messageId,
      thread: payload.thread,
      replyTo: payload.replyTo ?? null,
      mode: payload.mode === 'typed' ? 'typed' : 'mailbox',
      from: payload.from ?? {},
      to: payload.to,
      toProcessId: id,
      text: payload.text,
      sentAt: payload.sentAt
    };
    const kept = [...(byProcess[id] ?? []), message].slice(-MAX_KEPT_PER_PROCESS);
    byProcess = { ...byProcess, [id]: kept };
    flushSync();
  }

  function retire(id: string) {
    if (!(id in byProcess)) return;
    const { [id]: _gone, ...rest } = byProcess;
    byProcess = rest;
    flushSync();
  }

  return {
    /** The latest messages that reached a process, oldest first. */
    recent(processId: string | undefined): ProcessMessage[] {
      return processId ? byProcess[processId] ?? [] : [];
    },
    /** The newest one, if any. */
    latest(processId: string | undefined): ProcessMessage | undefined {
      const list = processId ? byProcess[processId] : undefined;
      return list?.[list.length - 1];
    },
    apply,
    /** The process ended: what it was sent goes with it, as its mailbox does on the daemon. */
    exited: retire,
    start() {
      if (unsubs.length) return;
      unsubs = [
        on<MessagePayload>('process:message', apply),
        on<{ processId?: string }>('process:exited', (p) => p.processId && retire(p.processId))
      ];
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
    },
    /** Test seam. */
    reset() {
      byProcess = {};
    }
  };
}

export const processMessages = createProcessMessagesStore();
processMessages.start();
