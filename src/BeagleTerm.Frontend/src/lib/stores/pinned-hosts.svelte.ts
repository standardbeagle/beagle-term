/**
 * Hosts listed from CONFIGURATION, not from what happens to be open: the rail's host list always
 * shows each of them, in configured order, whether or not a desktop is open there or a connection
 * is up. Nothing here connects one; connecting is the user's act (Connect, New desktop).
 *
 * The list is contributed. Core contributes the connection profiles the user marked "Always show"
 * (`session.svelte.ts`, rank 0); other code may contribute its own machines through
 * {@link pinnedHosts.register} without core knowing what it is. Sources are read by rank, then in
 * registration order, each in its own order, and the first source to name a host wins — so the
 * user's own profile name and place beat a contributed one.
 *
 * A host is keyed by the CONNECTION KEY its connection will be reported under, which only the
 * backend can say: a source that knows it (a profile carries it) passes it; one that knows only a
 * URI is resolved once through `connection:resolve`, which parses the URI exactly as the connect
 * will (SSH config included) without connecting. A URI not yet resolved is not listed yet — a row
 * keyed by a guess would show twice once the real key arrives.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { isThisComputer } from '$lib/utils/host-name';

/** One host a source names. */
export interface PinnedHostSpec {
  /** What a desktop there is opened by, and what Connect lists it by. */
  uri: string;
  /** The connection key, when the source knows it (the backend sent it); else it is resolved. */
  key?: string;
  /** The source's name for it (a profile's name, an inventory entry's). */
  label?: string | null;
}

export interface PinnedHost {
  key: string;
  uri: string;
  label: string | null;
  /** Its place in the configured order: the rail sorts by it. */
  order: number;
  /** The source that named it. */
  source: string;
}

interface Source {
  id: string;
  rank: number;
  list: () => readonly PinnedHostSpec[];
  /** Called while anything reads the list (a source that has to fetch starts here); returns the stop. */
  start?: () => () => void;
}

interface ResolveReply {
  hosts?: { uri: string; connectionKey: string; hostLabel?: string | null }[];
}

function createPinnedHosts() {
  let sources = $state<Source[]>([]);
  /** URI → key, as the backend answered. A URI it could not key maps to null and is not asked again. */
  let resolved = $state<Record<string, string | null>>({});
  const asking = new Set<string>();
  let readers = 0;
  const stops = new Map<string, () => void>();

  function startSource(s: Source) {
    if (s.start && !stops.has(s.id)) stops.set(s.id, s.start());
  }

  async function resolve(uris: string[]): Promise<void> {
    const ask = uris.filter((u) => !(u in resolved) && !asking.has(u));
    if (ask.length === 0) return;
    for (const u of ask) asking.add(u);
    const outcome = await tryRequest<ResolveReply>('connection:resolve', { uris: ask });
    for (const u of ask) asking.delete(u);
    // A failed ask is not "unkeyable": leave the URIs unanswered so the next read asks again.
    if (!outcome.ok) return;
    const next = { ...resolved };
    for (const u of ask) next[u] = null;
    for (const h of outcome.value.hosts ?? []) if (h.uri && h.connectionKey) next[h.uri] = h.connectionKey;
    resolved = next;
    flushSync();
  }

  /** Every pinned host, in order. Reactive; asks the backend for the keys it does not have yet. */
  function list(): PinnedHost[] {
    const out: PinnedHost[] = [];
    const seen = new Set<string>();
    const unresolved: string[] = [];
    for (const s of sources) {
      for (const spec of s.list()) {
        if (!spec.uri) continue;
        const key = spec.key ?? resolved[spec.uri];
        if (key === undefined) {
          unresolved.push(spec.uri);
          continue;
        }
        // This computer is the rail's own local row, whatever a source calls it.
        if (key === null || seen.has(key) || key === 'local' || isThisComputer(key)) continue;
        seen.add(key);
        out.push({ key, uri: spec.uri, label: spec.label ?? null, order: out.length, source: s.id });
      }
    }
    if (unresolved.length > 0) queueMicrotask(() => void resolve(unresolved));
    return out;
  }

  return {
    /**
     * Adds a source. Its list is read reactively; `opts.start` runs while the rail reads pinned hosts;
     * a lower `opts.rank` (default 100) is listed first.
     * Registering an id again replaces the source. Returns the teardown.
     */
    register(id: string, list: () => readonly PinnedHostSpec[], opts: { start?: () => () => void; rank?: number } = {}): () => void {
      const source: Source = { id, rank: opts.rank ?? 100, list, start: opts.start };
      stops.get(id)?.();
      stops.delete(id);
      // Stable: equal ranks keep registration order.
      sources = [...sources.filter((s) => s.id !== id), source].sort((a, b) => a.rank - b.rank);
      if (readers > 0) startSource(source);
      return () => {
        if (!sources.includes(source)) return;
        sources = sources.filter((s) => s !== source);
        stops.get(id)?.();
        stops.delete(id);
      };
    },

    /** Starts the sources that fetch (the rail calls this while it is mounted). Returns the stop. */
    start(): () => void {
      if (readers++ === 0) for (const s of sources) startSource(s);
      let stopped = false;
      return () => {
        if (stopped) return;
        stopped = true;
        if (--readers === 0) {
          for (const stop of stops.values()) stop();
          stops.clear();
        }
      };
    },

    list,

    /** The pinned host with this key, if any. Reactive. */
    get(key: string): PinnedHost | undefined {
      return list().find((h) => h.key === key);
    },

    /** Test reset. */
    reset() {
      for (const stop of stops.values()) stop();
      stops.clear();
      sources = [];
      resolved = {};
      asking.clear();
      readers = 0;
    }
  };
}

export const pinnedHosts = createPinnedHosts();
