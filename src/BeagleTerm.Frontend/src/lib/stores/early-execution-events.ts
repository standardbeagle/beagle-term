/**
 * Output that arrives for an execution before this page has been told the execution exists.
 *
 * `sm:exec` is answered twice over two paths: the daemon's reply, which the backend awaits and
 * then announces as `sm:exec:started` (the frame that tells the page which pane an execution id
 * belongs to), and the daemon's own `sm.output` / `sm.object` / `sm.complete` notifications, which
 * the backend forwards the moment they are read. Nothing orders the two. A command that answers
 * at once on a warm session — `Get-Location` — has its rows on the wire before `started`, and the
 * handlers used to drop any frame whose execution id was not mapped yet: the block came back
 * with a green tick and "(no output)". Measured on an SSH session: the object 7ms after the
 * request was sent, one command in eight.
 *
 * So an unmapped frame is held and replayed, in order, when `started` names its execution.
 *
 * Held frames are bounded on purpose. The bus is a broadcast: another window's executions arrive
 * here too and are never claimed, so an id that nobody names within `maxAgeMs` is forgotten and
 * remembered as not ours, and what it sends afterwards is dropped as it always was.
 */
export interface EarlyExecutionEvents {
  /** Keeps a frame for an execution id nobody has named yet. */
  hold(executionId: string | null | undefined, replay: () => void): void;
  /** The execution has been named: runs what was held for it, oldest first. */
  release(executionId: string): void;
  /**
   * The page has given up on this execution (the user dismissed its block): drops what was held
   * for it, and drops what arrives for it from now on, exactly as for an id that aged out.
   */
  disown(executionId: string | null | undefined): void;
  /** Execution ids with frames held right now. */
  readonly pending: number;
}

export function createEarlyExecutionEvents(options: {
  now?: () => number;
  maxAgeMs?: number;
  maxIds?: number;
  maxPerId?: number;
} = {}): EarlyExecutionEvents {
  const now = options.now ?? Date.now;
  const maxAgeMs = options.maxAgeMs ?? 10_000;
  const maxIds = options.maxIds ?? 64;
  const maxPerId = options.maxPerId ?? 2_000;

  const held = new Map<string, { since: number; replays: (() => void)[] }>();
  /** Ids that aged out unclaimed — another window's, in practice. Insertion-ordered, capped. */
  const notOurs = new Set<string>();

  function disown(executionId: string) {
    held.delete(executionId);
    notOurs.add(executionId);
    if (notOurs.size > 512) {
      const oldest = notOurs.values().next().value;
      if (oldest !== undefined) notOurs.delete(oldest);
    }
  }

  function prune() {
    const cutoff = now() - maxAgeMs;
    for (const [id, entry] of held) {
      if (entry.since <= cutoff) disown(id);
    }
    while (held.size > maxIds) {
      const oldest = held.keys().next().value;
      if (oldest === undefined) break;
      disown(oldest);
    }
  }

  return {
    hold(executionId, replay) {
      // A blank id matches every other blank id (the correlation-ids rule): never keyed on.
      if (!executionId || notOurs.has(executionId)) return;
      let entry = held.get(executionId);
      if (!entry) {
        entry = { since: now(), replays: [] };
        held.set(executionId, entry);
      }
      if (entry.replays.length < maxPerId) entry.replays.push(replay);
      prune();
    },
    release(executionId) {
      const entry = held.get(executionId);
      if (!entry) return;
      held.delete(executionId);
      for (const replay of entry.replays) replay();
    },
    disown(executionId) {
      if (!executionId) return;
      disown(executionId);
    },
    get pending() {
      return held.size;
    }
  };
}
