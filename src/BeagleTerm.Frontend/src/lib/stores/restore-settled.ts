/**
 * Whether this page has finished coming back: the layout request answered (or given up on), and
 * every request the restore pipeline started since — each process's `sm:connect`, the liveness
 * lists behind inline PTYs, desktop PTY tiles and agent chats, the console-history fill — has
 * settled, by a reply, an error, silence or a dropped link.
 *
 * It exists for the E2E suite, which used to approximate it with fixed sleeps after every reload
 * ("let restore complete": 1.5s here, 2s there, more than a minute across the suite) — too long on
 * a warm backend and too short on a cold one. `window.__beagleRestoreSettled` is the published
 * answer: false from the moment a boot starts, true once nothing it started is still in flight.
 * Later restore work (a reconnect's rebind, a Retry, a reattached desktop) turns it false again
 * until that work settles, so a waiter sees the same question answered for the latest round.
 *
 * What it does NOT cover: anything handed on to a component to finish. A verified agent chat is
 * published to its overlay, which attaches on its own; a terminal block reattaches its stream when
 * it mounts. Those have visible ends of their own, and a test waits on those.
 *
 * Read-only and inert: nothing in the app reads the flag, it carries no data, and it is published
 * in dev builds only.
 */

let bootstrapSettled = false;
let pending = 0;

type RestoreSettledWindow = { __beagleRestoreSettled?: boolean };

function publish(): void {
  // Dev builds only (the E2E suite runs against Vite), like `__beagleFileTreeStore`.
  if (!import.meta.env.DEV || typeof window === 'undefined') return;
  (window as unknown as RestoreSettledWindow).__beagleRestoreSettled = bootstrapSettled && pending === 0;
}

/** A boot (or a Retry of it) has asked for the layout. */
function beginBootstrap(): void {
  bootstrapSettled = false;
  publish();
}

/** The layout request has ended — rendered, or given up on with a retry surface. */
function endBootstrap(): void {
  bootstrapSettled = true;
  publish();
}

/** One unit of restore work has started. Returns its end, safe to call more than once. */
function begin(): () => void {
  pending++;
  publish();
  let ended = false;
  return () => {
    if (ended) return;
    ended = true;
    pending--;
    publish();
  };
}

/** Counts `promise` as restore work until it settles. Returns the same promise. */
function track<T>(promise: Promise<T>): Promise<T> {
  const end = begin();
  promise.then(end, end);
  return promise;
}

export const restoreSettled = {
  beginBootstrap,
  endBootstrap,
  begin,
  track,
  get settled(): boolean {
    return bootstrapSettled && pending === 0;
  },
  /** Test reset. */
  reset(): void {
    bootstrapSettled = false;
    pending = 0;
    publish();
  }
};
