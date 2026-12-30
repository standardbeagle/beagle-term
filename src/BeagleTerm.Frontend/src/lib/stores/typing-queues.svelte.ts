/**
 * The typing queue of every terminal this page types into (terminal/typing-queue.ts holds the rule). It lives here and not in
 * the terminal's component, which is unmounted when another pane comes to the front.
 *
 * It sends through the terminal's own route, hears the answers, and asks the session server how the terminal stands
 * (`process:typing`) when a terminal is bound, when a link comes back, when its program begins or stops asking, and while keys
 * stay unshown: a notice sent to a link that was away is never sent again.
 */
import { flushSync } from 'svelte';
import { SvelteMap } from 'svelte/reactivity';
import { getConnectionStatus, on, onConnectionChange } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';
import { processStore } from '$lib/stores/process.svelte';
import { TYPIST, unreadTyping } from '$lib/stores/unread-typing.svelte';
import { readAttention } from '$lib/utils/ask-attention';
import {
  createTypingQueue, type LeftOver, type TypedAnswer, type TypedNumber, type TypedShown, type TypingAhead, type TypingQueue, type TypingQueueView, type TypingStand
} from '$lib/terminal/typing-queue';

const TICK_MS = 100;
/** Between two questions how a terminal stands. */
const ASK_MS = 2_000;

/** A refusal as `process:error` tells it. */
export interface InputRefusal { error: string; code?: string; correlationId?: string; typedThrough?: number }

/** The terminal block that shows the process. */
export interface TypingBlock {
  program: string;
  manager(): string | undefined;
  /** An input was refused because of what became of the program ({@link ABOUT_THE_PROGRAM}). The keys are the queue's. */
  refused(refusal: InputRefusal): void;
}

export interface TypingQueuesDeps {
  now(): number;
  connected(): boolean;
  send(processId: string, data: string, typed: TypedNumber, manager: string | undefined): string;
  /** How the terminal stands, or the code of the refusal. */
  ask(processId: string, manager: string | undefined): Promise<{ stand: TypingStand } | { code: string | undefined }>;
  /** What was still here when the program ended. */
  kept(processId: string, left: LeftOver): void;
}

/** The mouse, as the terminal reports it. */
// eslint-disable-next-line no-control-regex
const MOUSE = /^\x1b\[(?:<|M)/;

/** Codes that say nothing about the terminal: it could not be asked. */
const AWAY = new Set(['link-down', 'not-connected', 'unknown-session-manager', 'unreachable', 'upgrading', 'disconnected', 'timeout', 'aborted']);

const ABOUT_THE_PROGRAM = new Set(['not-found', 'process-exited', 'daemon-restarted', 'held-elsewhere']);

export function createTypingQueues(deps: TypingQueuesDeps) {
  interface Entry {
    processId: string;
    queue: TypingQueue;
    block: TypingBlock | null;
    /** Correlation id to the number it was sent under. */
    sends: Map<string, TypedNumber>;
    asking: boolean;
    /** Something changed while it was asked: the answer may be from before that. */
    askAgain: boolean;
    /** The question its program asks, as this window was told last; null: none. Undefined: it was not told, or may have missed a word since. */
    question?: string | null;
    askedAt: number;
    /** The link to the terminal is away, as far as this page knows. */
    away: boolean;
    said: string;
    /** The same for {@link TypingQueue.ahead}. */
    drawn: string;
  }
  const entries = new Map<string, Entry>();
  /** Terminals another window has, that this one has not attached to since. It hears no news of them, so what it knows may be old. */
  const held = new Set<string>();
  const views = new SvelteMap<string, TypingQueueView & { program: string }>();
  const aheads = new SvelteMap<string, TypingAhead>();
  let timer: ReturnType<typeof setInterval> | null = null;

  function entryOf(processId: string): Entry {
    let entry = entries.get(processId);
    if (!entry) {
      const made: Entry = {
        processId, block: null, sends: new Map(), asking: false, askAgain: false, askedAt: -Infinity, away: false, said: '', drawn: 'null',
        queue: createTypingQueue({
          now: deps.now,
          send(data, typed) {
            if (!deps.connected()) {
              made.away = true;
              return false;
            }
            // A new run closed the old numbers: a late refusal of one says nothing about these.
            for (const [id, old] of made.sends) if (old.run !== typed.run) made.sends.delete(id);
            made.sends.set(deps.send(processId, data, typed, made.block?.manager()), typed);
            return true;
          }
        })
      };
      entries.set(processId, (entry = made));
    }
    return entry;
  }

  /** Tells the page what there is to see. At normal speed there is nothing, and nothing on the page changes. */
  function publish(entry: Entry): void {
    if (held.has(entry.processId)) entry.queue.unheld();
    const ahead = entry.queue.ahead();
    const drawn = JSON.stringify(ahead);
    if (drawn !== entry.drawn) {
      entry.drawn = drawn;
      if (ahead) aheads.set(entry.processId, ahead);
      else aheads.delete(entry.processId);
    }
    const view = entry.queue.view();
    if ((view.visible || view.state !== 'idle' || ahead?.passing) && !timer) timer = setInterval(tick, TICK_MS);
    if (!view.visible) {
      entry.said = '';
      if (views.has(entry.processId)) views.delete(entry.processId);
      return;
    }
    const seconds = view.since === null ? 0 : Math.floor((deps.now() - view.since) / 1000);
    const said = JSON.stringify([view, seconds]);
    if (said === entry.said) return;
    entry.said = said;
    views.set(entry.processId, { ...view, program: entry.block?.program ?? views.get(entry.processId)?.program ?? 'the program' });
  }

  /** Nobody shows it and nothing of it is on its way. */
  function forget(entry: Entry): void {
    entries.delete(entry.processId);
    aheads.delete(entry.processId);
  }

  function tick(): void {
    let busy = false;
    for (const entry of [...entries.values()]) {
      entry.queue.tick();
      const view = entry.queue.view();
      const unshown = view.since !== null && deps.now() - view.since >= ASK_MS;
      if (deps.connected() && ((entry.away && view.state !== 'idle') || unshown) && deps.now() - entry.askedAt >= ASK_MS) void ask(entry);
      publish(entry);
      if (view.visible || view.state !== 'idle' || aheads.get(entry.processId)?.passing) busy = true;
      else if (!entry.block) forget(entry);
    }
    if (busy || !timer) return;
    clearInterval(timer);
    timer = null;
  }

  async function ask(entry: Entry): Promise<void> {
    if (entry.asking || !deps.connected()) return;
    entry.asking = true;
    entry.askedAt = deps.now();
    const answer = await deps.ask(entry.processId, entry.block?.manager()).catch(() => ({ code: 'unreachable' }));
    entry.asking = false;
    if (entries.get(entry.processId) !== entry) return;
    if ('code' in answer) {
      if (answer.code === 'not-found' || answer.code === 'daemon-restarted') return over(entry);
      if (!answer.code || AWAY.has(answer.code)) {
        // No answer in time is a slow host, not a lost link.
        if (answer.code !== 'timeout') away(entry);
        else entry.question = undefined; // Its place is not known: the next word asks again.
      } else back(entry); // An older session server does not know the question, but it answered.
    } else {
      back(entry);
      entry.queue.standsAt(answer.stand);
    }
    publish(entry);
    if (entry.askAgain) askAnew(entry);
  }

  /** Asks after a change, also while the answer to an earlier ask is still out. */
  function askAnew(entry: Entry): void {
    entry.askAgain = entry.asking;
    void ask(entry);
  }

  function away(entry: Entry): void {
    entry.away = true;
    entry.question = undefined;
    entry.queue.linkDown();
  }

  function back(entry: Entry): void {
    if (!entry.away) return;
    entry.away = false;
    entry.queue.linkBack();
  }

  /** The program is over: what was kept for it goes where its unread keys go. */
  function over(entry: Entry): void {
    entry.queue.programEnded();
    const left = entry.queue.leftOver();
    if (left) deps.kept(entry.processId, left);
    entries.delete(entry.processId);
    views.delete(entry.processId);
    aheads.delete(entry.processId);
  }

  const on = (processId: string, act: (entry: Entry) => void) => {
    const entry = entries.get(processId);
    if (!entry) return;
    act(entry);
    if (entries.has(processId)) publish(entry);
  };

  return {
    /** What there is to say about this terminal; undefined at normal speed. */
    viewOf: (processId: string | null | undefined) => (processId ? views.get(processId) : undefined),

    /** Letters to draw before their program shows them ({@link TypingQueue.ahead}); undefined: none, and what is drawn goes. */
    aheadOf: (processId: string): TypingAhead | undefined => aheads.get(processId),

    /** A block shows this terminal. Returns the unbind; what waits stays. */
    bind(processId: string, block: TypingBlock): () => void {
      const entry = entryOf(processId);
      entry.block = block;
      void ask(entry);
      return () => {
        if (entry.block !== block) return;
        entry.block = null;
        if (!timer && entries.get(processId) === entry && !entry.queue.view().visible && entry.queue.view().state === 'idle') forget(entry);
      };
    },

    type(processId: string, data: string): void {
      const entry = entryOf(processId);
      entry.queue.type(data);
      publish(entry);
    },

    /**
     * Whether something the terminal says by itself is dropped because keys wait here for it. A click must not overtake them, and
     * behind a lost link the question it answers is old. Over a link that works a reply always goes: the program that reads
     * so late may be waiting for just that.
     */
    dropsReport(processId: string, data: string): boolean {
      const entry = entries.get(processId);
      return !!entry && entry.queue.view().waiting > 0 && (entry.away || MOUSE.test(data));
    },

    /** The stream is attached again, after a reconnect or a takeover: the screen is painted anew. */
    reattached: (processId: string) => on(processId, (e) => {
      e.question = undefined;
      e.queue.repainted();
      void ask(e);
    }),

    /** It is attached: from now on this window is told. */
    attached(processId: string): void {
      held.delete(processId);
      entries.get(processId)?.queue.heldAgain();
      this.reattached(processId);
    },

    /** Another window has the terminal. Letters go before anything else is drawn, also those the user asked to see. */
    lost(processId: string): void {
      held.add(processId);
      on(processId, (e) => e.queue.ask(false));
    },

    sendAnyway: (processId: string) => on(processId, (e) => e.queue.sendAnyway()),
    discard: (processId: string) => on(processId, (e) => e.queue.discard()),
    bringBack: (processId: string) => entries.get(processId)?.queue.bringBack() === true && (on(processId, () => {}), true),
    forgetThrown: (processId: string) => on(processId, (e) => e.queue.forgetThrown()),
    showLetters: (processId: string, show: boolean) => on(processId, (e) => e.queue.ask(show)),
    edit(processId: string): string | null {
      const text = entries.get(processId)?.queue.edit() ?? null;
      on(processId, () => {});
      return text;
    },
    drafted: (processId: string, text: string) => entries.get(processId)?.queue.drafted(text),
    edited: (processId: string, text: string | null) => on(processId, (e) => e.queue.edited(text)),

    // What the wires say.
    answered(processId: string, correlationId: string | undefined, typed: TypedAnswer | null): void {
      on(processId, (e) => {
        // The answer of an older session server names no number: only the wire's own id tells it from a stray one.
        if (correlationId && !e.sends.delete(correlationId)) return;
        e.queue.answered(typed);
      });
    },
    /**
     * Its program asks something, asks something else, or asks no more. A question may be answered elsewhere, on its card for one:
     * no key of this page tells it so, and what is typed next would wait for a question that is over.
     */
    asks(processId: string, question: string | null): void {
      const entry = entries.get(processId);
      if (!entry || entry.question === question) return;
      entry.question = question;
      askAnew(entry);
    },
    /** `typist`: whose keys it names. What typing shows now holds for this page too, whoever they are. */
    shown: (processId: string, shown: TypedShown, typist: string = TYPIST) =>
      on(processId, (e) => e.queue.shown(typist === TYPIST ? shown : { ...shown, run: 0, through: 0 })),
    refused(refusal: InputRefusal): void {
      if (!refusal.correlationId) return;
      for (const entry of entries.values()) {
        const typed = entry.sends.get(refusal.correlationId);
        if (!typed) continue;
        entry.sends.delete(refusal.correlationId);
        const { code } = refusal;
        const block = entry.block;
        if (!code || AWAY.has(code)) entry.away = true;
        entry.queue.refusedBy(typed, code, refusal.typedThrough);
        if (code === 'process-exited' || code === 'not-found' || code === 'daemon-restarted') over(entry);
        else publish(entry);
        // Anything else is about the keys, which are kept, and the note says so.
        if (code && ABOUT_THE_PROGRAM.has(code)) block?.refused(refusal);
        return;
      }
    },
    ended(processId: string): void {
      held.delete(processId);
      on(processId, over);
    },
    /** The page's own link to BeagleTerm. */
    pageLink(up: boolean): void {
      for (const entry of [...entries.values()]) {
        if (up) {
          // A word on what typing shows, or on a question, may have been lost with the link.
          entry.question = undefined;
          entry.queue.repainted();
          void ask(entry);
        } else {
          away(entry);
          publish(entry);
        }
      }
    },
    /** Test seam. */
    reset(): void {
      entries.clear();
      held.clear();
      views.clear();
      aheads.clear();
      if (timer) clearInterval(timer);
      timer = null;
    }
  };
}

export const typingQueues = createTypingQueues({
  now: () => Date.now(),
  connected: () => getConnectionStatus() === 'connected',
  send: (processId, data, typed, manager) => processStore.sendInput(processId, data, manager, { typist: TYPIST, typed }),
  async ask(processId, manager) {
    const sessionManagerId = manager ?? processStore.getProcess(processId)?.sessionManagerId;
    const answer = await tryRequest<TypingStand>('process:typing', { processId, typist: TYPIST, ...(sessionManagerId ? { sessionManagerId } : {}) });
    if (answer.ok) return { stand: answer.value };
    const code = (answer.error.payload as { code?: unknown } | undefined)?.code;
    // The backend's word without a code: the session server never answered it.
    return { code: typeof code === 'string' ? code : answer.error.code === 'backend' ? undefined : answer.error.code };
  },
  kept: (processId, left) => unreadTyping.kept(processId, left)
});

let listening = false;
/** Called by the first terminal that is shown. */
export function listenForTyping(): void {
  if (listening) return;
  listening = true;
  // A change made in a socket's handler is not drawn by itself (.claude/rules/flush-sync).
  const hear = <T>(type: string, act: (payload: T) => void) => on<T>(type, (payload) => {
    act(payload);
    flushSync();
  });
  hear<{ processId: string; correlationId?: string; typed: TypedAnswer | null }>('process:input-ack',
    (p) => typingQueues.answered(p.processId, p.correlationId, p.typed ?? null));
  hear<TypedShown & { processId: string; typist: string }>('process:typed', (p) => typingQueues.shown(p.processId, p, p.typist));
  hear<{ processId?: string; state?: string; attention?: unknown }>('process:activity', (p) => {
    if (p.processId && p.state) typingQueues.asks(p.processId, p.state === 'needs-input' ? `${readAttention(p.attention)?.ask ?? ''}` : null);
  });
  hear<{ processId: string }>('process:attached', (p) => typingQueues.attached(p.processId));
  hear<{ processId: string }>('process:displaced', (p) => typingQueues.lost(p.processId));
  hear<InputRefusal & { processId?: string }>('process:error', (p) => {
    typingQueues.refused(p);
    if (p.code === 'held-elsewhere' && p.processId) typingQueues.lost(p.processId);
  });
  hear<{ processId: string }>('process:exited', (p) => typingQueues.ended(p.processId));
  onConnectionChange((change) => {
    typingQueues.pageLink(change.status === 'connected');
    flushSync();
  });
}
