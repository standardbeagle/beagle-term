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

export function startLook(): StartLook {
  let found = $state.raw<StartFound | null>(null);
  let error = $state<string | null>(null);
  let turn = new AbortController();

  /** Follows the look until nothing more can change. One follower at a time: a newer one ends this one. */
  async function follow(first: { retry?: string }): Promise<void> {
    turn.abort();
    const mine = (turn = new AbortController());
    let failures = 0;
    let retry = first.retry;
    while (!mine.signal.aborted) {
      const asked = found ? { runId: found.runId, after: retry ? undefined : found.revision, retry } : {};
      const outcome = await tryRequest<Answer>('start:found', asked, { signal: mine.signal });
      if (mine.signal.aborted) return;
      if (!outcome.ok) {
        if (++failures >= TRIES) {
          error = outcome.error.message;
          flushSync();
          return;
        }
        await new Promise((done) => setTimeout(done, AGAIN_MS));
        continue;
      }
      failures = 0;
      retry = undefined;
      if ('gone' in outcome.value) {
        found = null;
        continue;
      }
      found = outcome.value;
      error = null;
      flushSync();
      if (found.complete) return;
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
