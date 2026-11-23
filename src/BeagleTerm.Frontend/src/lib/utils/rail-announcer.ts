/**
 * The rail's live-region announcer (spec v11 §5.3): at most one message per 2s, merged, never
 * dropped.
 *
 * A screen reader that is handed a new polite message while it is still reading the last one
 * either cuts it off or queues it behind a backlog, and a rail that announces every close, every
 * notice and every filter keystroke would do both. So the first message after a quiet spell is
 * said at once, and anything that arrives within the next interval waits and is said together,
 * in order, at the start of the next one.
 *
 * "Never dropped" has one deliberate exception: a message with a TOPIC supersedes a queued
 * message with the same topic. The filter's count is a topic — "3 matches", "1 match", "Nothing
 * matches" typed in one breath are one fact that changed, and only its latest value is true.
 *
 * Pure: the clock and the timer are injected, so the rate is testable without waiting.
 */

export interface AnnouncerOptions {
  /** The minimum time between two emissions. */
  intervalMs?: number;
  now?: () => number;
  setTimer?: (fn: () => void, ms: number) => unknown;
  clearTimer?: (handle: unknown) => void;
}

export interface Announcer {
  /** Say `text`; a `topic` replaces a still-queued message of the same topic. */
  say(text: string, topic?: string): void;
  /** Forget the queue and the clock (tests; a page teardown). Nothing pending is emitted. */
  reset(): void;
}

export const ANNOUNCE_INTERVAL_MS = 2000;
const NBSP = ' ';

/** A message as one sentence: it ends in punctuation so merged messages read as sentences. */
function sentence(text: string): string {
  const t = text.trim();
  return /[.!?…:"”)]$/.test(t) ? t : `${t}.`;
}

export function createAnnouncer(emit: (text: string) => void, opts: AnnouncerOptions = {}): Announcer {
  const interval = opts.intervalMs ?? ANNOUNCE_INTERVAL_MS;
  const now = opts.now ?? (() => Date.now());
  const setTimer = opts.setTimer ?? ((fn, ms) => setTimeout(fn, ms));
  const clearTimer = opts.clearTimer ?? ((h) => clearTimeout(h as ReturnType<typeof setTimeout>));

  let lastAt = -Infinity;
  let lastText = '';
  let queue: { text: string; topic?: string }[] = [];
  let timer: unknown = null;

  function out(texts: string[]) {
    const unique = [...new Set(texts.map(sentence).filter((t) => t !== '.'))];
    if (unique.length === 0) return;
    let text = unique.join(' ');
    // The same words twice are no change to a live region, and it says nothing. A trailing
    // no-break space makes them a change without changing what is read.
    if (text === lastText.replace(new RegExp(`${NBSP}$`), '')) text = lastText.endsWith(NBSP) ? text : text + NBSP;
    lastText = text;
    lastAt = now();
    emit(text);
  }

  function flush() {
    timer = null;
    const batch = queue;
    queue = [];
    out(batch.map((m) => m.text));
  }

  return {
    say(text, topic) {
      if (!text.trim()) return;
      if (timer === null && queue.length === 0 && now() - lastAt >= interval) {
        out([text]);
        return;
      }
      if (topic !== undefined) queue = queue.filter((m) => m.topic !== topic);
      queue.push({ text, topic });
      if (timer === null) timer = setTimer(flush, Math.max(0, lastAt + interval - now()));
    },
    reset() {
      if (timer !== null) clearTimer(timer);
      timer = null;
      queue = [];
      lastAt = -Infinity;
      lastText = '';
    }
  };
}
