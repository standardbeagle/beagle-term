import { on } from '$lib/stores/messages';

/**
 * Calls `handler` with the id of a session manager the backend has CLOSED — and only then.
 *
 * `sm:disconnected` answers two different things. Without `retained` the manager is gone on its
 * host and its id (minted per connect) is never valid again, so a store may forget everything it
 * keyed by it. With `retained: true` the daemon KEPT it (SessionManagerStopRule: the disconnect
 * named some of its work, not all) and its bridge still answers; forgetting it then strands a live
 * session — its capabilities greyed, its file tree failed, its port forwards unwatched.
 *
 * Six stores each spelled that rule out for themselves. One owner, so the next store that keys
 * by a session manager cannot read a retained manager as gone by forgetting the second check.
 */
export function onSessionManagerGone(handler: (sessionManagerId: string) => void): () => void {
  return on<{ sessionManagerId?: string; retained?: boolean }>('sm:disconnected', (payload) => {
    const id = payload?.sessionManagerId;
    if (typeof id !== 'string' || id === '' || payload.retained === true) return;
    handler(id);
  });
}
