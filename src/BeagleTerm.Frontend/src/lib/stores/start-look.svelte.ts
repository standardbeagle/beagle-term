/**
 * One look at what is on this computer, for as long as a start page is open (`start:found`, docs/features/start-page.md).
 * The session server owns the look: this asks for it, waits for its next change, and holds the last answer. It decides
 * nothing about sources, order or limits.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import type { StartFound } from '../utils/start-found';

/** The session server may still be starting when the first page opens: asked again after this long, this many times. */
const AGAIN_MS = 2000;
const TRIES = 5;

type Answer = StartFound | { gone: true };

export interface StartLook {
  readonly found: StartFound | null;
  /** Why there is no list, once asking again did not help. */
  readonly error: string | null;
  /** Reads one source again. */
  retry(source: string): void;
  /** Starts over, after an error. */
  restart(): void;
  stop(): void;
}

/** The session server let the look go for others' (it keeps the last used), again and again. */
const NOT_KEPT = 'This check is no longer available. Start a new one.';

export function startLook(): StartLook {
  let found = $state.raw<StartFound | null>(null);
  let error = $state<string | null>(null);
  let turn = new AbortController();
  /** The look that is followed, and what of it was seen. Not always the one shown: see `show`. */
  let at: Pick<StartFound, 'runId' | 'revision'> | null = null;

  /**
   * A look that takes the place of one shown is shown once its rows keep their places: until then the rows on the page
   * stay, so what is being read does not empty and fill again.
   */
  function show(answer: StartFound): void {
    at = answer;
    if (found && found.runId !== answer.runId && !answer.settled) return;
    found = answer;
    error = null;
    flushSync();
  }

  function fail(why: string): void {
    error = why;
    flushSync();
  }

  /** Follows the look until nothing more can change. One follower at a time: a newer one ends this one. */
  async function follow(first: { retry?: string }): Promise<void> {
    turn.abort();
    const mine = (turn = new AbortController());
    let failures = 0;
    /** Looks that were gone since one was followed to its end; the first is replaced at once. */
    let gone = 0;
    let retry = first.retry;
    while (!mine.signal.aborted) {
      const asked = at ? { runId: at.runId, after: retry ? undefined : at.revision, retry } : {};
      const outcome = await tryRequest<Answer>('start:found', asked, { signal: mine.signal });
      if (mine.signal.aborted) return;
      if (!outcome.ok) {
        if (++failures >= TRIES) return fail(outcome.error.message);
        await new Promise((done) => setTimeout(done, AGAIN_MS));
        continue;
      }
      failures = 0;
      retry = undefined;
      if ('gone' in outcome.value) {
        at = null;
        if (++gone >= TRIES) return fail(NOT_KEPT);
        if (gone > 1) await new Promise((done) => setTimeout(done, AGAIN_MS));
        continue;
      }
      show(outcome.value);
      if (outcome.value.complete) return;
    }
  }

  void follow({});
  return {
    get found() { return found; },
    get error() { return error; },
    retry(source) { void follow({ retry: source }); },
    restart() {
      error = null;
      void follow({});
    },
    stop() { turn.abort(); }
  };
}
