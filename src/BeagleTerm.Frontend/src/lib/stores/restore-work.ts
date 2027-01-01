/**
 * What a restore still has out: each connect and each list it waits for, counted in `restoreSettled`, and the one way
 * to end them all when the page's layout is dropped (`reset`).
 */
import { on } from '$lib/stores/messages';
import { correlationOf, tryRequest } from '$lib/stores/rpc';
import { restoreSettled } from '$lib/stores/restore-settled';
import type { RestoreDeps } from './desktop-restore';

/** Silence budget for one liveness list (`sm:list-processes`, `acp:list`) or legacy transcript read. */
export const VERIFY_TIMEOUT_MS = 15_000;

export type RestoreWork = ReturnType<typeof createRestoreWork>;

export function createRestoreWork({ trackUntilFired }: Pick<RestoreDeps, 'trackUntilFired'>) {

  /** Counts `reset()`s: a connect answered after one belongs to a layout nobody holds any more, and starts nothing. */
  let lifetime = 0;
  /** Ends the count of each piece of work still out: the next layout must not wait for this one's. */
  const openWork = new Set<() => void>();
  function beginWork(): () => void {
    const end = restoreSettled.begin();
    const done = () => {
      openWork.delete(done);
      end();
    };
    openWork.add(done);
    return done;
  }
  /** Counts a connect as restore work until it settles or `reset()` drops it. Returns the same promise. */
  function trackConnect<T>(promise: Promise<T>): Promise<T> {
    const done = beginWork();
    promise.then(done, done);
    return promise;
  }

  /** How to drop each list still out. Its outcome is about a layout `reset()` has forgotten, so nobody may act on it. */
  const openLists = new Set<() => void>();

  /**
   * One liveness list, correlated, with a deadline — and a fallback for a host that does not
   * echo ids yet.
   *
   * Two restore steps used to subscribe to a bare `sm:processes` filtered on nothing but the
   * session manager and each send an uncorrelated `sm:list-processes`; both settled on whichever
   * reply landed first (F10). Correlating them is what `rpc.ts` is for. The uncorrelated listener
   * beside it accepts ONLY a reply carrying no id at all, so a foreign request's answer can never
   * settle this one.
   *
   * A failure — backend error or silence — is "could not verify", never "gone" (contract C2).
   */
  function listRequest<T extends object>(
    method: string,
    resultType: string,
    errorTypes: readonly string[],
    payload: Record<string, unknown>,
    sessionManagerId: string,
    settle: (outcome: { ok: true; value: T } | { ok: false; message: string }) => void
  ): void {
    let done = false;
    const endWork = beginWork();
    const abandoned = new AbortController();
    const abandon = () => {
      openLists.delete(abandon);
      if (done) return;
      done = true;
      legacyUnsub();
      abandoned.abort();
      endWork();
    };
    openLists.add(abandon);
    const finish = (outcome: { ok: true; value: T } | { ok: false; message: string }) => {
      if (done) return;
      done = true;
      openLists.delete(abandon);
      legacyUnsub();
      // Settled by a reply without an id: the correlated request has nothing left to wait for.
      abandoned.abort();
      try {
        settle(outcome);
      } finally {
        // After the consumer ran, so whatever it starts in turn is counted before this ends.
        endWork();
      }
    };

    // A callback rather than a promise, deliberately: the uncorrelated reply settles INSIDE the
    // WS handler, which is what the `flushSync` in each consumer is for — a restored terminal
    // must paint with the frame that delivered it, not a microtask later.
    const legacyUnsub = trackUntilFired(
      on<T & { sessionManagerId?: string | null }>(resultType, (reply) => {
        if (correlationOf(reply) !== null) return;
        if (reply.sessionManagerId !== sessionManagerId) return;
        finish({ ok: true, value: reply });
      })
    );

    void tryRequest<T>(method, payload, {
      resultTypes: [resultType],
      errorTypes: [...errorTypes],
      timeoutMs: VERIFY_TIMEOUT_MS,
      signal: abandoned.signal
    }).then((outcome) => {
      finish(outcome.ok
        ? { ok: true, value: outcome.value }
        : { ok: false, message: outcome.error.message });
    });
  }

  return {
    lifetime: () => lifetime,
    beginWork,
    trackConnect,
    listRequest,
    /** Nobody waits for, or acts on, what was still out. */
    reset() {
      lifetime++;
      for (const abandon of [...openLists]) abandon();
      for (const done of [...openWork]) done();
    }
  };
}
