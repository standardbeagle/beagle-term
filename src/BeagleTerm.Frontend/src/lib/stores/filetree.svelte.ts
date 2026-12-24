import { flushSync } from 'svelte';
import { on, send } from './messages';
import { onSessionManagerGone } from './session-manager-gone';
import { silenceDeadline } from './rpc';

/**
 * One node in a file-tree listing or stat result. Mirrors the server-side
 * `BeagleTerm.Capabilities.FileTreeEntry` wire contract.
 */
/** Entry kind discriminator; mirrors the server FileTreeEntry.Kind wire values. */
export type FileTreeEntryKind = 'dir' | 'file' | 'symlink';

export interface FileTreeEntry {
  name: string;
  path: string;
  /** Discriminator (matches the server FileTreeEntry.Kind). */
  kind: FileTreeEntryKind;
  size: number;
  /** ISO-8601 round-trip ("O") UTC timestamp. */
  mtime: string;
  /**
   * The entry is a link (symlink, or a Windows junction). `kind`, `size` and `mtime` are then the
   * TARGET's — a symlinked video is a file of the video's size — except for a `broken` link, which
   * keeps kind 'symlink'.
   */
  link?: boolean;
  /** A link whose target does not exist (or that loops). */
  broken?: boolean;
  /** The link text, for a link. */
  linkTarget?: string | null;
}

/** Backend → frontend payload for `filetree:listResult`. */
interface FileTreeListResultPayload {
  correlationId?: string;
  sessionManagerId?: string;
  path?: string;
  depth?: number;
  entries: FileTreeEntry[];
  truncated: boolean;
  error?: string | null;
}

/** Backend → frontend payload for `filetree:statResult`. */
interface FileTreeStatResultPayload {
  correlationId?: string;
  sessionManagerId?: string;
  path?: string;
  entry: FileTreeEntry | null;
  found: boolean;
  error?: string | null;
}

/**
 * Backend → frontend payload for `filetree:event` — one live filesystem change for a watched
 * directory. `sessionId` is injected by BridgeNotificationRouter (= sessionManagerId); the rest
 * mirror `BeagleTerm.Capabilities.FileTreeEvent`.
 */
interface FileTreeEventPayload {
  sessionId?: string;
  path: string;
  /** "created" | "changed" | "deleted" | "renamed". */
  changeType: string;
  oldPath?: string | null;
}

export interface FileTreeListResult {
  entries: FileTreeEntry[];
  truncated: boolean;
  error?: string | null;
}

export interface FileTreeStatResult {
  entry: FileTreeEntry | null;
  found: boolean;
  error?: string | null;
}

/**
 * Separator between sessionManagerId and path in a cache key. NUL can never appear in a path or a
 * session id, so the data can never forge a key boundary — unlike a space, which a path may contain
 * and which previously desynced from the reconnect handler's hardcoded prefix split.
 */
const KEY_SEP = '\0';

/**
 * Silence budget for a single filetree.list / filetree.stat. This app runs over VPNs that drop
 * mid-request; without a deadline a `list()`/`stat()` promise settles only when the server answers,
 * so a VPN blip leaves a directory node stuck loading forever. On expiry the request settles with
 * an error so the UI clears its loading state.
 *
 * It budgets silence rather than duration — see `trackPending`.
 */
const REQUEST_TIMEOUT_MS = 15_000;

/** Compose the cache key for a (session, path) pair. */
function keyOf(sessionManagerId: string, path: string): string {
  return `${sessionManagerId}${KEY_SEP}${path}`;
}

/**
 * Directory portion of a path, handling both POSIX and Windows separators (remote hosts vary).
 * Returns null only for a filesystem root, which has no parent. Roots keep their own form so the
 * result matches a cached listing key: `/foo` -> `/`, `C:\foo` -> `C:\` (never the drive-relative
 * `C:`), `\\host\share\foo` -> `\\host\share`.
 */
export function parentDir(path: string): string | null {
  // Ignore a trailing separator on anything that is not itself a root (`/a/b/` is `/a/b`).
  let p = path;
  while (p.length > 1 && /[\\/]$/.test(p) && !/^[A-Za-z]:[\\/]$/.test(p)) p = p.slice(0, -1);

  if (p === '/' || /^[A-Za-z]:[\\/]?$/.test(p)) return null; // POSIX root, drive root
  const unc = /^[\\/]{2}[^\\/]+[\\/][^\\/]+$/.exec(p);
  if (unc) return null; // \\host\share is the root of a UNC tree

  const idx = Math.max(p.lastIndexOf('/'), p.lastIndexOf('\\'));
  if (idx < 0) return null;
  if (idx === 0) return p[0]; // `/foo` -> `/`
  const head = p.slice(0, idx);
  if (/^[A-Za-z]:$/.test(head)) return head + p[idx]; // `C:\foo` -> `C:\`
  return head;
}

/** Spellings a root directory may be cached under (`C:\` vs `C:`, `\\h\s` vs `\\h\s\`). */
function dirAliases(dir: string): string[] {
  if (/^[A-Za-z]:[\\/]?$/.test(dir)) return [dir[0] + ':\\', dir[0] + ':/', dir[0] + ':'];
  if (/^[\\/]{2}[^\\/]+[\\/][^\\/]+[\\/]?$/.test(dir)) {
    const bare = dir.replace(/[\\/]$/, '');
    return [bare, bare + '\\', bare + '/'];
  }
  return [dir];
}
/**
 * Cache + request coordinator for the `filetree` capability. A thin client over the server's
 * `filetree.*` RPCs (single-source-of-truth: no enumeration/watch logic is reimplemented here).
 * State is keyed by sessionManagerId + path and survives reconnect, matching the tmux model.
 * Live `filetree:event` notifications re-list the affected directory so the cached view stays
 * accurate without the frontend guessing entry metadata.
 */
function createFileTreeStore() {
  // Cached listings: keyOf(smId, path) -> entries (immediate children of that dir).
  let entriesByKey = $state<Map<string, FileTreeEntry[]>>(new Map());
  // Whether a cached listing was truncated by the server entry cap.
  let truncatedByKey = $state<Map<string, boolean>>(new Map());
  // Refcount of live watchers per directory. Multiple FileTree instances can watch the same
  // (session, path) key — e.g. two desktops on the same connection with the same cwd — so the
  // server watch and the cached listing must only be torn down when the LAST watcher unwatches;
  // otherwise one tree's teardown blanks a sibling tree that is still displaying the directory.
  let watchedByKey = $state<Map<string, number>>(new Map());
  // Last listing error per directory (access denied, bridge dropped, server exception). Non-null
  // means the query failed — distinct from a genuinely empty directory (entry cached as []). The
  // store never fabricates an empty listing for a failure: on error nothing is written to the
  // entries cache, only here.
  let errorsByKey = $state<Map<string, string>>(new Map());

  // Pending request promises, matched by correlationId (correlation-ids rule — no null===null).
  // Each carries its sessionManagerId so a disconnect can settle exactly that session's in-flight
  // requests, and a settle() that is idempotent (clears its own timeout and dedupes the response,
  // whether it arrives from the server, a timeout, a disconnect, or store cleanup).
  interface Pending<T> {
    smId: string | undefined;
    path: string;
    settle: (result: T) => void;
    /** A listing of this directory asked for later has already arrived: this one's answer is older than what is shown. */
    superseded?: boolean;
  }
  const pendingLists = new Map<string, Pending<FileTreeListResult>>();
  const pendingStats = new Map<string, Pending<FileTreeStatResult>>();

  // Coalesced re-lists: one debounce flush of N changed files in a watched directory fires N
  // filetree:event notifications, each wanting to re-list the same parent. Collapse them to one
  // list() per (session, dir) per microtask so a burst of events costs one RPC, not N.
  const pendingRelists = new Map<string, { smId: string; dir: string }>();
  let relistScheduled = false;

  function scheduleRelist(smId: string, dir: string): void {
    pendingRelists.set(keyOf(smId, dir), { smId, dir });
    if (relistScheduled) return;
    relistScheduled = true;
    queueMicrotask(() => {
      relistScheduled = false;
      const batch = [...pendingRelists.values()];
      pendingRelists.clear();
      for (const { smId: s, dir: d } of batch) void list(s, d);
    });
  }

  let unsubscribes: (() => void)[] = [];

  function initialize(): void {
    cleanup();

    unsubscribes.push(
      on<FileTreeListResultPayload>('filetree:listResult', (payload) => {
        // Filed under what was asked: an error reply carries no path, and filed by the reply it was dropped, leaving a
        // tree with neither files, the error nor a Retry.
        const asked = payload.correlationId ? pendingLists.get(payload.correlationId) : undefined;
        const smId = asked?.smId;
        const path = asked?.path;
        const entries = payload.entries ?? [];
        const error = payload.error ?? null;
        // Only cache a response we still want: one whose request is still pending. A response for a
        // directory that was unwatched/pruned mid-flight (collapse during a coalesced re-list) is
        // dropped rather than re-populating the pruned key — otherwise it would defeat the
        // prune-on-unwatch bound and mask a needed re-list on the next expand.
        // Nor one older than the listing already shown.
        const wanted = !!asked && !asked.superseded;
        if (asked && wanted && !error) supersedeOlder(asked);
        // on() runs outside Svelte's event loop — flushSync so the DOM repaints now.
        flushSync(() => {
          if (wanted && smId && path) {
            const k = keyOf(smId, path);
            const nextErrors = new Map(errorsByKey);
            if (error) {
              // A failed query must NOT be cached as a valid (empty) directory — record the error
              // and leave any previously-cached entries untouched so the UI can show "query failed"
              // rather than silently replacing a real listing with a fabricated empty one.
              nextErrors.set(k, error);
              errorsByKey = nextErrors;
            } else {
              const nextEntries = new Map(entriesByKey);
              nextEntries.set(k, entries);
              entriesByKey = nextEntries;
              const nextTrunc = new Map(truncatedByKey);
              nextTrunc.set(k, payload.truncated ?? false);
              truncatedByKey = nextTrunc;
              // Success clears any prior error for this directory.
              if (nextErrors.delete(k)) errorsByKey = nextErrors;
            }
          }
        });
        if (payload.correlationId) {
          pendingLists.get(payload.correlationId)?.settle(
            { entries, truncated: payload.truncated ?? false, error: payload.error ?? null });
        }
      })
    );

    unsubscribes.push(
      on<{ sessionManagerId?: string; path?: string; watching?: boolean; error?: string | null }>(
        'filetree:watchResult',
        (payload) => {
          // The tree lists a directory and only then watches it (FileTree.loadRoot, FileTreeNode's
          // expand). A change that lands after the listing's snapshot and before the watch is
          // installed raises no event, so it stayed missing until something else changed there —
          // a folder made by another program right after the tree opened never appeared. The
          // installed watch sees everything from here on, so one re-list now closes the gap.
          const smId = payload.sessionManagerId;
          if (!smId || !payload.path || payload.error || payload.watching !== true) return;
          const key = keyOf(smId, payload.path);
          if (watchedByKey.has(key) && entriesByKey.has(key)) scheduleRelist(smId, payload.path);
        }
      )
    );

    unsubscribes.push(
      on<FileTreeStatResultPayload>('filetree:statResult', (payload) => {
        if (payload.correlationId) {
          pendingStats.get(payload.correlationId)?.settle(
            { entry: payload.entry ?? null, found: payload.found ?? false, error: payload.error ?? null });
        }
      })
    );

    unsubscribes.push(
      on<FileTreeEventPayload>('filetree:event', (payload) => {
        const smId = payload.sessionId;
        if (!smId || !payload.path) return;
        // A resync names the watched directory itself: the server-side watch buffer overflowed and
        // its recent events are incomplete, so re-list that directory directly rather than trusting
        // the stale cached view.
        if (payload.changeType === 'resync') {
          if (entriesByKey.has(keyOf(smId, payload.path))) scheduleRelist(smId, payload.path);
          return;
        }
        // Otherwise the changed entry lives inside its parent directory; re-list that directory if
        // it is cached so the view reflects the change (server stays the source of truth).
        const dir = parentDir(payload.path);
        const oldDir = payload.oldPath ? parentDir(payload.oldPath) : null;
        for (const d of new Set([dir, oldDir])) {
          if (!d) continue;
          const cached = dirAliases(d).find((a) => entriesByKey.has(keyOf(smId, a)));
          if (cached !== undefined) scheduleRelist(smId, cached);
        }
      })
    );

    unsubscribes.push(
      on<{ sessionManagerId?: string }>('capabilities:listed', (payload) => {
        const smId = payload.sessionManagerId;
        if (!smId) return;
        // Connect or reconnect. On reconnect the server tore down this connection's watches with
        // the old client; the store still believes it is watching (state survives reconnect, tmux
        // model). Re-issue the watch for every directory this session still watches and refresh its
        // listing — contents may have changed while detached. First connect: no watches yet, no-op.
        const keys = [...watchedByKey.keys()];
        for (const key of keys) {
          const prefix = smId + KEY_SEP;
          if (!key.startsWith(prefix)) continue;
          const path = key.slice(prefix.length);
          send('filetree:watch', { correlationId: crypto.randomUUID(), sessionManagerId: smId, path });
          if (entriesByKey.has(key)) scheduleRelist(smId, path);
        }
      })
    );

    unsubscribes.push(
      onSessionManagerGone((smId) => {
        // VPN drop / detach: settle every in-flight list/stat for this session so nodes waiting on
        // them clear their loading state instead of spinning forever (the reply will never come on
        // this bridge). Watch state is intentionally preserved — capabilities:listed re-issues the
        // watches on reconnect (tmux model). A list that dies this way is a FAILED listing, recorded
        // like a server error, so the tree shows it (with a retry) instead of a blank panel.
        for (const p of [...pendingLists.values()]) {
          if (p.smId !== smId) continue;
          if (!p.superseded) recordListError(smId, p.path, 'session disconnected');
          p.settle({ entries: [], truncated: false, error: 'session disconnected' });
        }
        for (const p of [...pendingStats.values()])
          if (p.smId === smId) p.settle({ entry: null, found: false, error: 'session disconnected' });
      })
    );
  }

  /**
   * Registers a pending request under a correlationId with an idempotent settle() that disposes
   * its own deadline and removes itself from the map, so the awaiter resolves exactly once no
   * matter which of {server response, silence, disconnect, cleanup} fires first.
   *
   * The deadline budgets SILENCE, not duration: enumerating a large or cold directory over SSH
   * legitimately takes longer than any fixed budget worth setting, and the backend heartbeats
   * `rpc:progress` throughout. Under the previous fixed deadline a slow listing was reported as a
   * timed-out one, and the tree showed "query failed" for a directory that was merely far away.
   */
  function trackPending<T>(
    map: Map<string, Pending<T>>,
    correlationId: string,
    smId: string,
    path: string,
    timeoutResult: T,
    onSilence?: () => void
  ): Promise<T> {
    return new Promise<T>((resolve) => {
      const disposeDeadline = silenceDeadline(correlationId, REQUEST_TIMEOUT_MS, () => {
        if (!map.has(correlationId)) return; // already settled
        onSilence?.();
        settle(timeoutResult);
      });
      function settle(result: T): void {
        if (!map.has(correlationId)) return; // already settled
        map.delete(correlationId);
        disposeDeadline();
        resolve(result);
      }
      map.set(correlationId, { smId, path, settle });
    });
  }

  /**
   * The host answers listings as each is read, not in the order they were asked (`filetree.list` has no order there), so
   * the one from before a change can arrive last. Every listing asked before `arrived` is older than it.
   */
  function supersedeOlder(arrived: Pending<FileTreeListResult>): void {
    for (const p of pendingLists.values()) {
      if (p === arrived) return;
      if (p.smId === arrived.smId && p.path === arrived.path) p.superseded = true;
    }
  }

  /** Cancel (settle) any in-flight list/stat for a (session, path) so a late response is ignored. */
  function cancelPending(sessionManagerId: string, path: string): void {
    for (const p of [...pendingLists.values()])
      if (p.smId === sessionManagerId && p.path === path)
        p.settle({ entries: [], truncated: false, error: 'cancelled' });
    for (const p of [...pendingStats.values()])
      if (p.smId === sessionManagerId && p.path === path)
        p.settle({ entry: null, found: false, error: 'cancelled' });
  }

  /** Enumerate immediate children of `path` (depth defaults to 1). Result also updates the cache. */
  function list(sessionManagerId: string, path: string, depth = 1): Promise<FileTreeListResult> {
    const correlationId = crypto.randomUUID();
    const timedOut = 'filetree.list timed out';
    // A silent server is a failed listing, recorded like an error reply (only the reply handler
    // used to record errors, so a timed-out root left the tree blank with nothing to retry).
    const promise = trackPending<FileTreeListResult>(pendingLists, correlationId, sessionManagerId, path,
      { entries: [], truncated: false, error: timedOut },
      () => { if (!pendingLists.get(correlationId)?.superseded) recordListError(sessionManagerId, path, timedOut); });
    send('filetree:list', { correlationId, sessionManagerId, path, depth });
    return promise;
  }

  /**
   * Record a listing that failed without a server reply (silence, disconnect). Cached entries are
   * left alone, exactly as for an error reply. 'cancelled' is never recorded: that is the caller
   * walking away (collapse, unmount), which prunes the key instead.
   */
  function recordListError(sessionManagerId: string, path: string, error: string): void {
    const next = new Map(errorsByKey);
    next.set(keyOf(sessionManagerId, path), error);
    errorsByKey = next;
    // Called from on() / timer callbacks, outside Svelte's event loop. Mutate first, then a bare
    // flushSync(): under vitest flushSync(fn) is a no-op (flush-sync rule).
    flushSync();
  }

  /** Describe a single entry. Returns found=false when the path does not exist (not an error). */
  function stat(sessionManagerId: string, path: string): Promise<FileTreeStatResult> {
    const correlationId = crypto.randomUUID();
    const promise = trackPending<FileTreeStatResult>(pendingStats, correlationId, sessionManagerId, path,
      { entry: null, found: false, error: 'filetree.stat timed out' });
    send('filetree:stat', { correlationId, sessionManagerId, path });
    return promise;
  }

  /**
   * Begin streaming live filesystem changes for a directory. Refcounted: the server watch is
   * issued on the first watcher only; later watchers of the same key just bump the count. Every
   * watch() MUST be paired with exactly one unwatch() by the same caller (and callers that never
   * reached watch() must not call unwatch()), or the count drifts.
   */
  function watch(sessionManagerId: string, path: string): void {
    const key = keyOf(sessionManagerId, path);
    const count = watchedByKey.get(key) ?? 0;
    flushSync(() => {
      const next = new Map(watchedByKey);
      next.set(key, count + 1);
      watchedByKey = next;
    });
    if (count === 0) {
      send('filetree:watch', { correlationId: crypto.randomUUID(), sessionManagerId, path });
    }
  }

  /**
   * Stop streaming filesystem changes for a directory, and prune its cached listing. Pruning on
   * unwatch does double duty:
   *  - Bounds the caches: a directory expanded then collapsed no longer lingers in entriesByKey for
   *    the app's lifetime (the unbounded-growth class of bug 048f4ec fixed elsewhere).
   *  - Fixes stale re-expand: while unwatched, FS events for this dir are missed, so a re-expand
   *    must re-list. Dropping the cache turns the re-expand into a cache miss, forcing a fresh list.
   * A pending coalesced re-list for the dir is cancelled too — no point re-listing a dir we just
   * stopped watching and displaying.
   */
  function unwatch(sessionManagerId: string, path: string): void {
    const key = keyOf(sessionManagerId, path);
    const count = watchedByKey.get(key) ?? 0;
    if (count === 0) return; // unmatched unwatch — never kill a watch this caller doesn't hold
    if (count > 1) {
      // Other watchers remain: just drop this one's reference. The server watch, cached listing,
      // and any in-flight list stay live for the surviving instances.
      flushSync(() => {
        const next = new Map(watchedByKey);
        next.set(key, count - 1);
        watchedByKey = next;
      });
      return;
    }
    // Before the flush below, not after it: the flush may mount the next tree on this same folder (the console gave way
    // to a terminal in it), whose listing is then in flight, and cancelling after it left that tree blank for good.
    pendingRelists.delete(key);
    cancelPending(sessionManagerId, path);
    flushSync(() => {
      {
        const nextWatched = new Map(watchedByKey);
        nextWatched.delete(key);
        watchedByKey = nextWatched;
      }
      if (entriesByKey.has(key)) {
        const nextEntries = new Map(entriesByKey);
        nextEntries.delete(key);
        entriesByKey = nextEntries;
      }
      if (truncatedByKey.has(key)) {
        const nextTrunc = new Map(truncatedByKey);
        nextTrunc.delete(key);
        truncatedByKey = nextTrunc;
      }
      if (errorsByKey.has(key)) {
        const nextErrors = new Map(errorsByKey);
        nextErrors.delete(key);
        errorsByKey = nextErrors;
      }
    });
    send('filetree:unwatch', { correlationId: crypto.randomUUID(), sessionManagerId, path });
  }

  /**
   * Abandon interest in a directory WITHOUT balancing a watch: for callers that never reached
   * watch() (collapse or teardown while the initial list() was still in flight). If any live
   * watcher holds the key this is a no-op — the sibling still wants the in-flight response and the
   * cache. Otherwise it cancels the pending request and prunes the caches, preserving the
   * re-list-on-re-expand guarantee unwatch() normally enforces (a response landing after an
   * unwatched collapse must not seed a stale cache that a later re-expand trusts).
   */
  function abandon(sessionManagerId: string, path: string): void {
    const key = keyOf(sessionManagerId, path);
    if ((watchedByKey.get(key) ?? 0) > 0) return;
    // Before the flush, as in unwatch.
    pendingRelists.delete(key);
    cancelPending(sessionManagerId, path);
    flushSync(() => {
      if (entriesByKey.has(key)) {
        const nextEntries = new Map(entriesByKey);
        nextEntries.delete(key);
        entriesByKey = nextEntries;
      }
      if (truncatedByKey.has(key)) {
        const nextTrunc = new Map(truncatedByKey);
        nextTrunc.delete(key);
        truncatedByKey = nextTrunc;
      }
      if (errorsByKey.has(key)) {
        const nextErrors = new Map(errorsByKey);
        nextErrors.delete(key);
        errorsByKey = nextErrors;
      }
    });
  }

  /** Cached immediate children of a directory, or undefined if not yet listed. */
  function getEntries(sessionManagerId: string, path: string): FileTreeEntry[] | undefined {
    return entriesByKey.get(keyOf(sessionManagerId, path));
  }

  /** Whether a cached listing for a directory was truncated by the server entry cap. */
  function isTruncated(sessionManagerId: string, path: string): boolean {
    return truncatedByKey.get(keyOf(sessionManagerId, path)) ?? false;
  }

  /** Whether a directory currently has an active watch (any live watcher). */
  function isWatched(sessionManagerId: string, path: string): boolean {
    return (watchedByKey.get(keyOf(sessionManagerId, path)) ?? 0) > 0;
  }

  /**
   * The last listing error for a directory, or null if the last list succeeded (or none ran).
   * Lets the UI distinguish "empty directory" (getEntries → [], getError → null) from "query
   * failed" (getError → message).
   */
  function getError(sessionManagerId: string, path: string): string | null {
    return errorsByKey.get(keyOf(sessionManagerId, path)) ?? null;
  }

  function cleanup(): void {
    for (const unsub of unsubscribes) unsub();
    unsubscribes = [];
    // Settle any in-flight requests (clearing their timeouts) so awaiters don't hang on a dangling
    // promise. settle() removes each from its map as it fires; snapshot first to iterate safely.
    for (const p of [...pendingLists.values()]) p.settle({ entries: [], truncated: false, error: 'cancelled' });
    for (const p of [...pendingStats.values()]) p.settle({ entry: null, found: false, error: 'cancelled' });
    pendingLists.clear();
    pendingStats.clear();
    pendingRelists.clear();
    relistScheduled = false;
    entriesByKey = new Map();
    truncatedByKey = new Map();
    watchedByKey = new Map();
    errorsByKey = new Map();
  }

  return {
    initialize,
    list,
    stat,
    watch,
    unwatch,
    abandon,
    getEntries,
    isTruncated,
    isWatched,
    getError,
    cleanup
  };
}

export const fileTreeStore = createFileTreeStore();

// Dev/test-only handle: exposes the store so Playwright can drive `filetree.*` behaviors that have
// no dedicated UI surface (notably `stat`, which the FileTree component never calls) directly at the
// store level via page.evaluate — the same store the real UI uses, over the page's own connection,
// so remote channels exercise the real bridge RPC path. Mirrors the __beagleXterm DEV-guard pattern
// in pty-setup.ts; never present in a production Photino build.
if (import.meta.env.DEV && typeof window !== 'undefined') {
  (window as unknown as { __beagleFileTreeStore?: typeof fileTreeStore }).__beagleFileTreeStore =
    fileTreeStore;
}
