/**
 * Re-attaching a mounted terminal whose stream died with its link.
 *
 * A daemon delivers a PTY's output to one holder: the bridge client that attached it. When that
 * bridge dies (an SSH drop, a VPN blip, a respawned local daemon) the send fails and the daemon
 * releases the holder, keeping the program running and its screen current. Nothing is delivered
 * again until someone sends `process.attach` on the new bridge. Restore re-verifies every recorded
 * terminal after a reconnect, but a block that is still mounted was left alone (restore is
 * idempotent on `attachSessionId`), so its xterm froze while the dock card, which polls the
 * daemon's screen, kept updating.
 *
 * Two halves, so that only a real loss triggers a reattach:
 * - `expect(ids)`: a reconnect names the daemon processes whose stream it cut.
 * - `request(id)`: restore, having re-verified the process as alive on the new link, asks its
 *   terminal to reattach. Ignored unless the id was expected, so a second verify pass during an
 *   ordinary restore never repaints a terminal whose first attach is still in flight.
 */

/**
 * `soft`: asked before restore has a verdict (a live upgrade: the successor already holds the terminals that moved,
 * so their streams are reattached at once rather than after the manager rebuild a reconnect waits on). A soft
 * attach that is refused is ignored by the terminal — restore's verdict decides what a refusal means.
 */
export interface ReattachOptions {
  soft: boolean;
}

type Listener = (options: ReattachOptions) => void;

const expected = new Set<string>();
const listeners = new Map<string, Set<Listener>>();

export const ptyReattach = {
  /** The streams of these daemon processes died with a link that has come back. */
  expect(daemonProcessIds: Iterable<string>): void {
    for (const id of daemonProcessIds) if (id) expected.add(id);
  },

  /**
   * Restore re-verified this process on the new link. Its terminal re-attaches if a reconnect cut
   * its stream. Returns whether a reattach was asked for.
   */
  request(daemonProcessId: string, options: ReattachOptions = { soft: false }): boolean {
    if (!expected.delete(daemonProcessId)) return false;
    const set = listeners.get(daemonProcessId);
    if (!set || set.size === 0) return false;
    for (const fn of [...set]) fn(options);
    return true;
  },

  /** A live terminal listens for its own process. Returns the unsubscribe. */
  on(daemonProcessId: string, fn: Listener): () => void {
    let set = listeners.get(daemonProcessId);
    if (!set) listeners.set(daemonProcessId, (set = new Set()));
    set.add(fn);
    return () => {
      set!.delete(fn);
      if (set!.size === 0 && listeners.get(daemonProcessId) === set) listeners.delete(daemonProcessId);
    };
  },

  /** Whether a terminal for this process is listening (rebind uses it to pick what to expect). */
  has(daemonProcessId: string): boolean {
    return (listeners.get(daemonProcessId)?.size ?? 0) > 0;
  },

  /** Test seam. */
  reset(): void {
    expected.clear();
    listeners.clear();
  }
};
