/**
 * The keys this phone types into a terminal, under the same rule as the window's (lib/terminal/typing-queue.ts): numbered, sent
 * again when no answer came, kept while the link is away, and asked about when they are old or another program is in front.
 *
 * One request at a time, since the way there may swap two. The phone is told when the terminal HAS a key, not when its program
 * has shown it. A terminal's keys outlive its view: closed and opened again, it still has what waits.
 *
 * Nobody tells the phone when typing stops being safe to show, only the answers to its own keys do. But it sees the line the cursor
 * is in: letters stay visible only while that line goes on as the one the last answer was about.
 */
import { flushSync } from 'svelte';
import type { RpcError } from '$lib/stores/rpc';
import { createTypingQueue, type TypedAnswer, type TypedNumber, type TypingQueue, type TypingQueueView } from '$lib/terminal/typing-queue';
import type { MobileTransport } from './transport';
import { keysToBase64, refusalText } from './screen-model';
import { holdUpdates } from './update-holds';

const TICK_MS = 250;
const RETRY_MS = 2_000;
/** No word for this long: the answer counts as lost, and the key goes again under its number. */
const SILENCE_MS = 10_000;

/** An update waits this long for text whose terminal the user has left: that terminal may be gone, and no screen shows the text then. */
const LEFT_MS = 10 * 60_000;

/** Characters in one request: the backend takes 4,096 of base64, whatever the script. */
const MAX_INPUT = 512;

/** This page, to the session server. */
const TYPIST = `phone-${Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('')}`;

/** How the phone's typing goes to this terminal now. */
export interface PhoneRoute { type: 'screen:input' | 'screen:inputAny'; payload: Record<string, unknown> }

export type TypedOutcome =
  | { kind: 'sent'; whileHeld: boolean }
  /** Kept here: the note says why and what can be done. */
  | { kind: 'waiting' }
  | { kind: 'refused'; code: string; message: string; data?: Record<string, unknown>; /** One of them may have gone in. */ unsure?: boolean };

interface InputReply { typed?: TypedAnswer | null; typedWhileHeld?: boolean | null }

/** The link's own failures: nobody said no. */
const AWAY = new Set(['link-down', 'disconnected', 'timeout', 'aborted', 'not-connected', 'unknown-session-manager', 'unreachable', 'upgrading', 'backend']);
const ENDED = new Set(['process-exited', 'exited', 'not-found', 'daemon-restarted']);
/** The queue asks about these itself. */
const UNCERTAIN = new Set(['delivery-uncertain', 'typed-gap', 'typed-closed', 'typed-unknown', 'typed-elsewhere']);

export interface PhoneTyping {
  /** Null at normal speed. */
  readonly view: TypingQueueView | null;
  readonly now: number;
  readonly queue: TypingQueue;
  /** Why the kept keys were refused, when nobody was waiting to be told. */
  readonly refusal: string | null;
  route: () => PhoneRoute;
  type(bytes: string): Promise<TypedOutcome>;
  /** The screen has changed. `line`: what stands in front of the cursor, null when no screen is shown. */
  saw(line: string | null): void;
  /** "Type anyway": what was refused goes in, naming the window that holds the terminal. */
  force(holder: string): Promise<TypedOutcome>;
  /** The refused keys are dropped. */
  drop(): void;
  ended(): void;
  /** A view shows this terminal, until the returned function is called. */
  opened(): () => void;
  /** After a change made through `queue`. */
  changed(): void;
}

function createPhoneTyping(transport: MobileTransport, processId: string, gone: () => void): PhoneTyping {
  let view = $state.raw<TypingQueueView | null>(null);
  let now = $state(Date.now());
  let timer: ReturnType<typeof setInterval> | null = null;
  /** What waits here is nowhere else: no update may reload the page while the user can still get at it. */
  let releaseHold: (() => void) | null = null;
  let views = 0;
  let leftAt = 0;
  let away = false;
  let triedAt = 0;
  let holder: string | null = null;
  let whileHeld = false;
  let over = false;
  /** Keys that waited were refused after their sender was told that they wait: they stay, and the note says this. */
  let untold = $state<string | null>(null);
  /** Somebody has been told that what they typed waits, so it is not theirs to lose any more. */
  let promised = false;
  /** `discards` when the queue was last empty: with another now, not all of what was typed since is sent. */
  let discards = 0;
  let line: string | null = null;
  /** So often the cursor has gone to another line. */
  let moves = 0;
  let waiters: Array<(o: TypedOutcome) => void> = [];

  const queue = createTypingQueue({
    now: () => Date.now(),
    maxSent: 1,
    maxInput: MAX_INPUT,
    untilTaken: true,
    send(data, typed) {
      if (transport.linkStatus() !== 'connected') {
        away = true;
        return false;
      }
      void request(data, typed);
      return true;
    }
  });

  function saw(next: string | null): void {
    const same = line?.trim() && next?.trim() && (next.startsWith(line) || line.startsWith(next));
    line = next;
    if (same) return;
    moves++;
    queue.unproven();
    changed();
  }

  async function request(data: string, typed: TypedNumber): Promise<void> {
    const before = moves;
    const { type, payload } = typing.route();
    const outcome = await transport.request<InputReply>(type,
      { ...payload, processId, data: keysToBase64(data), typist: TYPIST, typed, ...(holder ? { force: holder } : {}) }, { timeoutMs: SILENCE_MS });
    if (outcome.ok) {
      away = false;
      whileHeld ||= outcome.value?.typedWhileHeld === true;
      const answer = outcome.value?.typed ?? null;
      // An answer about a line that is gone proves nothing about this one. And without a proof nothing stays visible here, not
      // even in an agent's box: nobody would take the letters back later.
      const unproven = answer && answer.shows !== 'hidden' && (answer.shows === 'unknown' || line === null || moves !== before);
      queue.answered(unproven ? { ...answer, shows: 'other' } : answer);
      changed();
      return;
    }
    refused(typed, outcome.error);
  }

  function refused(typed: TypedNumber, error: RpcError): void {
    const data = error.payload && typeof error.payload === 'object' ? (error.payload as Record<string, unknown>) : undefined;
    const code = typeof data?.code === 'string' ? data.code : error.code;
    const through = typeof data?.typedThrough === 'number' ? data.typedThrough : undefined;
    let said: TypedOutcome = { kind: 'refused', code, message: error.message, data };
    if (AWAY.has(code)) {
      away = true;
      triedAt = Date.now();
      queue.refusedBy(typed, code === 'upgrading' ? code : undefined);
      said = { kind: 'waiting' };
    } else if (UNCERTAIN.has(code)) {
      queue.refusedBy(typed, code, through);
      // It goes again in its turn by itself: nothing to tell yet, and a "Type anyway" still stands.
      if (!queue.view().why) return changed();
      said = { kind: 'waiting' };
    } else if (ENDED.has(code)) queue.refusedBy(typed, code === 'daemon-restarted' ? code : 'not-found', through);
    else {
      queue.refusedBy(typed, code === 'secret-prompt' ? code : 'refused', through);
      // Held is answered with "Type anyway", which sends them. Any other no is final, as it always was.
      if (code !== 'held' && waiters.length && !promised) drop();
    }
    holder = null;
    if (queue.view().why === 'refused' && (promised || !waiters.length)) {
      said = { kind: 'waiting' };
      untold = refusalText(code, error.message);
      // The user's yes is "Type anyway". Nothing goes out before that.
      if (code === 'held' && typeof data?.holderClientId === 'string') holder = data.holderClientId;
    }
    settle(said);
    changed();
  }

  function settle(outcome: TypedOutcome): void {
    const told = waiters;
    if (told.length && outcome.kind === 'waiting') promised = true;
    waiters = [];
    for (const tell of told) tell(outcome);
  }

  function wouldBeLost(next: TypingQueueView): boolean {
    if (views > 0) return next.state !== 'idle' || next.thrown > 0;
    return next.state !== 'idle' && next.why !== 'ended' && Date.now() - leftAt < LEFT_MS;
  }

  function changed(): void {
    const next = queue.view();
    if (next.why !== 'refused' && next.why !== 'editing') {
      untold = null;
      // Another question now: a yes to that one is not "Type anyway".
      if (next.why) holder = null;
    }
    if (next.state === 'idle') {
      settle(next.discards === discards ? { kind: 'sent', whileHeld } : { kind: 'waiting' });
      discards = next.discards;
      whileHeld = false;
      promised = false;
      holder = null;
    } else if (away || next.why) settle({ kind: 'waiting' });
    // The refusal's own line says it.
    const visible = next.visible && (next.why !== 'refused' || untold !== null);
    if (visible || view) {
      view = visible ? next : null;
      now = Date.now();
      flushSync();
    }
    if (wouldBeLost(next)) releaseHold ??= holdUpdates();
    else {
      releaseHold?.();
      releaseHold = null;
    }
    if (next.visible || next.state !== 'idle') timer ??= setInterval(tick, TICK_MS);
    else if (timer) {
      clearInterval(timer);
      timer = null;
      leaveIfDone();
    }
  }

  /** Its program is over and nothing is kept for it: this page forgets the terminal. */
  function leaveIfDone(): void {
    if (!over || timer) return;
    over = false;
    unhear();
    gone();
  }

  function tick(): void {
    if (away && transport.linkStatus() === 'connected' && Date.now() - triedAt >= RETRY_MS) back();
    queue.tick();
    changed();
  }

  function back(): void {
    away = false;
    triedAt = Date.now();
    queue.linkBack();
  }

  function drop(): void {
    if (queue.view().why !== 'refused' || untold !== null) return;
    const before = queue.view().discards;
    queue.discard();
    queue.forgetThrown();
    // Whoever typed them has heard that they were refused. What is typed now can still be sent.
    discards += queue.view().discards - before;
  }

  const outcomeOf = (act: () => void): Promise<TypedOutcome> =>
    new Promise((resolve) => {
      waiters.push(resolve);
      act();
      changed();
    });

  const unhear = transport.onLink((link) => {
    if (link === 'connected') back();
    else {
      away = true;
      queue.linkDown();
    }
    changed();
  });

  const typing: PhoneTyping = {
    get view() { return view; },
    get now() { return now; },
    get refusal() { return untold; },
    queue,
    route: () => ({ type: 'screen:input', payload: {} }),
    type(bytes) {
      drop();
      // Ctrl+C throws away what the yes would have been about. One already given goes with it.
      if (bytes === '\u0003' && untold !== null) holder = null;
      const before = queue.view();
      queue.type(bytes);
      const after = queue.view();
      if (after.refused > before.refused && after.waiting === before.waiting) {
        changed();
        return Promise.resolve({ kind: 'refused', code: 'full', message: 'Too much is waiting for this terminal already. This was not sent.' });
      }
      return outcomeOf(() => {});
    },
    force(by) {
      if (queue.view().why !== 'refused')
        return Promise.resolve({ kind: 'refused', code: 'not-kept', message: 'Nothing was sent: those keys are no longer kept here. Type them again.' });
      return outcomeOf(() => {
        holder = by;
        queue.sendAnyway();
      });
    },
    saw,
    drop() {
      drop();
      changed();
    },
    ended() {
      drop();
      if (waiters.length && queue.view().state !== 'idle') {
        // Their answer will not come, and the text is still theirs unless they were told that it waits here.
        const theirs = !promised;
        settle({ kind: 'refused', code: 'process-exited', message: '', unsure: true });
        if (theirs) {
          queue.discard();
          queue.forgetThrown();
        }
      }
      queue.programEnded();
      changed();
      over = true;
      leaveIfDone();
    },
    opened() {
      views++;
      changed();
      let left = false;
      return () => {
        if (left) return;
        left = true;
        views--;
        leftAt = Date.now();
        changed();
      };
    },
    changed
  };
  return typing;
}

const perPage = new WeakMap<MobileTransport, Map<string, PhoneTyping>>();

/** The one queue this page has for a terminal. */
export function phoneTyping(transport: MobileTransport, processId: string): PhoneTyping {
  let all = perPage.get(transport);
  if (!all) perPage.set(transport, (all = new Map()));
  let typing = all.get(processId);
  if (!typing) all.set(processId, (typing = createPhoneTyping(transport, processId, () => all.delete(processId))));
  return typing;
}
