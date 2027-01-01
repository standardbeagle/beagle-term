import { describe, it, expect, vi, beforeEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => {
      handlers.get(type)?.delete(handler);
    };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

function emit(type: string, payload: unknown) {
  handlers.get(type)?.forEach((h) => h(payload));
}

function watchSends(): Array<{ sessionManagerId: string; path: string }> {
  return mockSend.mock.calls
    .filter(([type]) => type === 'filetree:watch')
    .map(([, payload]) => payload as { sessionManagerId: string; path: string });
}

import { fileTreeStore, parentDir, type FileTreeEntry } from './filetree.svelte';

const SM = 'sm-1';
const DIR = '/home/user/project';

/**
 * Drive a real request→response round-trip: call list() (which registers a pending request and
 * sends filetree:list), then deliver the matching filetree:listResult. Mirrors production, where a
 * listResult only ever arrives for a request the store issued — the store caches a response only
 * while its request is still pending.
 */
async function deliverListing(
  smId: string,
  path: string,
  opts: { entries?: FileTreeEntry[]; truncated?: boolean; error?: string | null } = {}
): Promise<void> {
  const promise = fileTreeStore.list(smId, path);
  const call = mockSend.mock.calls.filter(([t]) => t === 'filetree:list').at(-1);
  const correlationId = (call?.[1] as { correlationId: string }).correlationId;
  emit('filetree:listResult', {
    correlationId,
    sessionManagerId: smId,
    path,
    entries: opts.entries ?? [],
    truncated: opts.truncated ?? false,
    error: opts.error ?? null
  });
  await promise;
}

describe('fileTreeStore watch lifecycle', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    fileTreeStore.cleanup();
    fileTreeStore.initialize();
  });

  it('watch then unwatch clears the watched flag', () => {
    fileTreeStore.watch(SM, DIR);
    expect(fileTreeStore.isWatched(SM, DIR)).toBe(true);

    fileTreeStore.unwatch(SM, DIR);
    expect(fileTreeStore.isWatched(SM, DIR)).toBe(false);
  });

  it('watches are refcounted: one unwatch does not kill a sibling watcher', async () => {
    // Two FileTree instances (e.g. two desktops on the same connection and cwd) watch one key.
    fileTreeStore.watch(SM, DIR);
    fileTreeStore.watch(SM, DIR);
    // The server watch is issued once, not twice.
    expect(watchSends()).toHaveLength(1);
    await deliverListing(SM, DIR, {
      entries: [{ name: 'a', path: `${DIR}/a`, kind: 'file', size: 0, mtime: '' }]
    });

    // First instance tears down (cd → keyed remount): the sibling's watch and cache must survive.
    fileTreeStore.unwatch(SM, DIR);
    expect(fileTreeStore.isWatched(SM, DIR)).toBe(true);
    expect(fileTreeStore.getEntries(SM, DIR)).toHaveLength(1);
    expect(mockSend.mock.calls.filter(([t]) => t === 'filetree:unwatch')).toHaveLength(0);

    // Last instance tears down: NOW the server unwatch fires and the cache is pruned.
    fileTreeStore.unwatch(SM, DIR);
    expect(fileTreeStore.isWatched(SM, DIR)).toBe(false);
    expect(fileTreeStore.getEntries(SM, DIR)).toBeUndefined();
    expect(mockSend.mock.calls.filter(([t]) => t === 'filetree:unwatch')).toHaveLength(1);
  });

  describe('two listings of one directory, answered in the other order', () => {
    const file = (name: string): FileTreeEntry => ({ name, path: `${DIR}/${name}`, kind: 'file', size: 0, mtime: '' });
    const names = () => fileTreeStore.getEntries(SM, DIR)?.map((e) => e.name);
    function askTwice() {
      const asked = [fileTreeStore.list(SM, DIR), fileTreeStore.list(SM, DIR)];
      const ids = mockSend.mock.calls.filter(([t]) => t === 'filetree:list').map((c) => (c[1] as { correlationId: string }).correlationId);
      const answer = (i: number, reply: { entries?: FileTreeEntry[]; error?: string }) =>
        emit('filetree:listResult', { correlationId: ids[i], sessionManagerId: SM, path: DIR, ...reply });
      return { asked, answer };
    }

    it('keeps the newer one', async () => {
      const { asked, answer } = askTwice();
      answer(1, { entries: [file('a'), file('made-since')] });
      answer(0, { entries: [file('a')] });
      await Promise.all(asked);
      expect(names()).toEqual(['a', 'made-since']);
    });

    it('an older one that failed does not cover the newer one with an error', async () => {
      const { asked, answer } = askTwice();
      answer(1, { entries: [file('a')] });
      answer(0, { error: 'Access denied' });
      await Promise.all(asked);
      expect(fileTreeStore.getError(SM, DIR)).toBeNull();
    });

    it('takes the older one when the newer one failed', async () => {
      const { asked, answer } = askTwice();
      answer(1, { error: 'busy' });
      answer(0, { entries: [file('a')] });
      await Promise.all(asked);
      expect(names()).toEqual(['a']);
    });
  });

  it('abandon cancels a pending list and prunes, but never touches a live watcher', async () => {
    // Collapse-before-watch path: a list is in flight, no watch was ever issued.
    const promise = fileTreeStore.list(SM, DIR);
    fileTreeStore.abandon(SM, DIR);
    const result = await promise; // settled by abandon's cancelPending
    expect(result.error).toBe('cancelled');
    // The late server response must not seed the cache (request no longer pending).
    expect(fileTreeStore.getEntries(SM, DIR)).toBeUndefined();

    // With a live watcher on the key, abandon is a no-op: cache and watch survive.
    fileTreeStore.watch(SM, DIR);
    await deliverListing(SM, DIR, {
      entries: [{ name: 'a', path: `${DIR}/a`, kind: 'file', size: 0, mtime: '' }]
    });
    fileTreeStore.abandon(SM, DIR);
    expect(fileTreeStore.isWatched(SM, DIR)).toBe(true);
    expect(fileTreeStore.getEntries(SM, DIR)).toHaveLength(1);
  });

  it('an unmatched unwatch is a no-op (never decrements a watch the caller does not hold)', () => {
    fileTreeStore.watch(SM, DIR);
    // A component destroyed before its watch() call must not be able to kill this watch.
    fileTreeStore.unwatch(SM, '/never/watched');
    fileTreeStore.unwatch(SM, DIR);
    fileTreeStore.unwatch(SM, DIR); // second unwatch of the same key: no-op, no second RPC
    expect(fileTreeStore.isWatched(SM, DIR)).toBe(false);
    expect(mockSend.mock.calls.filter(([t]) => t === 'filetree:unwatch')).toHaveLength(1);
  });

  it('reconnect re-issues a multi-watcher key exactly once', () => {
    fileTreeStore.watch(SM, DIR);
    fileTreeStore.watch(SM, DIR);
    mockSend.mockClear();

    emit('capabilities:listed', { sessionManagerId: SM, capabilities: [] });

    expect(watchSends()).toHaveLength(1);
  });

  it('reconnect re-issues the watch for a directory that is still watched', () => {
    fileTreeStore.watch(SM, DIR);
    mockSend.mockClear();

    // capabilities:listed fires on (re)connect — the server dropped this connection's watches, so
    // the store must re-issue any it still believes are active.
    emit('capabilities:listed', { sessionManagerId: SM });

    const resent = watchSends();
    expect(resent).toHaveLength(1);
    expect(resent[0]).toMatchObject({ sessionManagerId: SM, path: DIR });
  });

  it('reconnect does NOT resurrect a watch that was unwatched (collapse/unmount)', () => {
    // Mirrors the fixed component behavior: a node collapsed or unmounted during an in-flight list
    // must have unwatched, so the store no longer holds the key and reconnect leaves it alone. This
    // is the regression guard for the watch-leak that reconnect logic resurrected forever.
    fileTreeStore.watch(SM, DIR);
    fileTreeStore.unwatch(SM, DIR);
    mockSend.mockClear();

    emit('capabilities:listed', { sessionManagerId: SM });

    expect(watchSends()).toHaveLength(0);
    expect(fileTreeStore.isWatched(SM, DIR)).toBe(false);
  });

  it('reconnect re-issues a watch whose path contains a space (KEY_SEP regression)', () => {
    // The cache key joins session id and path with NUL, not a space. A path that itself contains a
    // space must still round-trip through the reconnect prefix split — the exact case that broke
    // when keyOf used NUL but the reconnect handler split on a space.
    const spaced = '/home/user/My Documents/sub dir';
    fileTreeStore.watch(SM, spaced);
    mockSend.mockClear();

    emit('capabilities:listed', { sessionManagerId: SM });

    const resent = watchSends();
    expect(resent).toHaveLength(1);
    expect(resent[0]).toMatchObject({ sessionManagerId: SM, path: spaced });
  });

  it('a listResult error is surfaced via getError and NOT cached as an empty directory', async () => {
    await deliverListing(SM, DIR, { error: 'Access denied' });

    // The failure is visible...
    expect(fileTreeStore.getError(SM, DIR)).toBe('Access denied');
    // ...and nothing was written to the entries cache (empty !== "empty directory").
    expect(fileTreeStore.getEntries(SM, DIR)).toBeUndefined();
  });

  it('a successful listResult caches entries and clears a prior error', async () => {
    await deliverListing(SM, DIR, { error: 'Access denied' });
    expect(fileTreeStore.getError(SM, DIR)).toBe('Access denied');

    await deliverListing(SM, DIR, {
      entries: [{ name: 'a.txt', path: DIR + '/a.txt', kind: 'file', size: 1, mtime: '' }]
    });

    expect(fileTreeStore.getError(SM, DIR)).toBeNull();
    expect(fileTreeStore.getEntries(SM, DIR)?.map((e) => e.name)).toEqual(['a.txt']);
  });

  it('a later error preserves previously-cached entries (surface error, keep the tree)', async () => {
    // Successful listing caches entries.
    await deliverListing(SM, DIR, {
      entries: [{ name: 'a.txt', path: DIR + '/a.txt', kind: 'file', size: 1, mtime: '' }]
    });
    // A subsequent re-list fails (e.g. bridge drop) — the store records the error but must NOT
    // discard the still-valid cached children.
    await deliverListing(SM, DIR, { error: 'Bridge dropped' });

    expect(fileTreeStore.getError(SM, DIR)).toBe('Bridge dropped');
    expect(fileTreeStore.getEntries(SM, DIR)?.map((e) => e.name)).toEqual(['a.txt']);
  });

  // The tree lists a directory and only then watches it (FileTree.loadRoot, FileTreeNode expand). A
  // change landing between the listing's snapshot and the watch's install raises no event, so the
  // listing stays stale until something else changes there. The confirmed watch closes that gap.
  it('a confirmed watch re-lists the directory it already shows', async () => {
    const lists = () => mockSend.mock.calls.filter(([t]) => t === 'filetree:list').length;
    await deliverListing(SM, DIR);
    fileTreeStore.watch(SM, DIR);
    const before = lists();

    emit('filetree:watchResult', { sessionManagerId: SM, path: DIR, watching: true });
    await Promise.resolve();

    expect(lists()).toBe(before + 1);
  });

  it('a failed, unwatched or unlisted watch confirmation re-lists nothing', async () => {
    const lists = () => mockSend.mock.calls.filter(([t]) => t === 'filetree:list').length;
    await deliverListing(SM, DIR);
    const before = lists();

    // Not watched (unwatched before the reply landed): nothing is shown live, nothing to refresh.
    emit('filetree:watchResult', { sessionManagerId: SM, path: DIR, watching: true });
    fileTreeStore.watch(SM, DIR);
    // A refused watch.
    emit('filetree:watchResult', { sessionManagerId: SM, path: DIR, error: 'Not a directory' });
    // A directory never listed.
    fileTreeStore.watch(SM, '/elsewhere');
    emit('filetree:watchResult', { sessionManagerId: SM, path: '/elsewhere', watching: true });
    await Promise.resolve();

    expect(lists()).toBe(before);
  });

  it.each([
    ['confirmed', { path: DIR, watching: true }],
    // The backend's error reply names no path.
    ['refused', { error: 'The file system is busy with other requests. Try again in a moment.' }]
  ])('a reconnect lists a watched directory once, after its watch was %s', async (_, answer) => {
    const lists = () => mockSend.mock.calls.filter(([t]) => t === 'filetree:list').length;
    await deliverListing(SM, DIR);
    fileTreeStore.watch(SM, DIR);
    mockSend.mockClear();

    emit('capabilities:listed', { sessionManagerId: SM });
    await Promise.resolve();
    expect(lists()).toBe(0);

    const { correlationId } = watchSends()[0] as unknown as { correlationId: string };
    emit('filetree:watchResult', { correlationId, sessionManagerId: SM, ...answer });
    await Promise.resolve();
    expect(lists()).toBe(1);
  });

  it('reconnect only re-issues watches for the matching session', () => {
    fileTreeStore.watch(SM, DIR);
    fileTreeStore.watch('sm-other', '/other/path');
    mockSend.mockClear();

    emit('capabilities:listed', { sessionManagerId: SM });

    const resent = watchSends();
    expect(resent).toHaveLength(1);
    expect(resent[0].sessionManagerId).toBe(SM);
  });
});

describe('fileTreeStore request lifecycle', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    fileTreeStore.cleanup();
    fileTreeStore.initialize();
  });

  it('settles in-flight list/stat for a session that disconnects (no hanging spinner)', async () => {
    const listP = fileTreeStore.list(SM, DIR);
    const statP = fileTreeStore.stat(SM, DIR + '/a.txt');

    emit('sm:disconnected', { sessionManagerId: SM });

    await expect(listP).resolves.toMatchObject({ entries: [], error: 'session disconnected' });
    await expect(statP).resolves.toMatchObject({ found: false, error: 'session disconnected' });
  });

  it('a retained disconnect settles nothing: the manager is still live', async () => {
    const listP = fileTreeStore.list(SM, DIR);
    emit('sm:disconnected', { sessionManagerId: SM, retained: true });
    let settled = false;
    void listP.then(() => { settled = true; });
    await Promise.resolve();
    expect(settled).toBe(false);
    // Settled by a real disconnect, so no deadline is left pending for the next file.
    emit('sm:disconnected', { sessionManagerId: SM });
    await listP;
  });

  it('does not settle a different session on disconnect', async () => {
    const otherP = fileTreeStore.list('sm-other', '/x');
    emit('sm:disconnected', { sessionManagerId: SM });

    let settled = false;
    void otherP.then(() => {
      settled = true;
    });
    await Promise.resolve();
    expect(settled).toBe(false);

    // A real response for the other session still resolves it.
    const cid = mockSend.mock.calls.find(([t]) => t === 'filetree:list')?.[1].correlationId;
    emit('filetree:listResult', {
      correlationId: cid,
      sessionManagerId: 'sm-other',
      path: '/x',
      entries: [],
      truncated: false,
      error: null
    });
    await expect(otherP).resolves.toMatchObject({ error: null });
  });

  it('times out a list that never gets a response', async () => {
    vi.useFakeTimers();
    try {
      const p = fileTreeStore.list(SM, DIR);
      vi.advanceTimersByTime(15_000);
      await expect(p).resolves.toMatchObject({ error: 'filetree.list timed out' });
    } finally {
      vi.useRealTimers();
    }
  });

  it('a list that times out records the error, so the tree can show it (not a blank panel)', async () => {
    vi.useFakeTimers();
    try {
      const p = fileTreeStore.list(SM, DIR);
      expect(fileTreeStore.getError(SM, DIR)).toBeNull();
      vi.advanceTimersByTime(15_000);
      await p;
      expect(fileTreeStore.getError(SM, DIR)).toBe('filetree.list timed out');
      expect(fileTreeStore.getEntries(SM, DIR)).toBeUndefined();
    } finally {
      vi.useRealTimers();
    }
  });

  it('a list settled by sm:disconnected records the error; a later success clears it', async () => {
    const p = fileTreeStore.list(SM, DIR);
    emit('sm:disconnected', { sessionManagerId: SM });
    await p;
    expect(fileTreeStore.getError(SM, DIR)).toBe('session disconnected');

    await deliverListing(SM, DIR, {
      entries: [{ name: 'a', path: `${DIR}/a`, kind: 'file', size: 0, mtime: '' }]
    });
    expect(fileTreeStore.getError(SM, DIR)).toBeNull();
    expect(fileTreeStore.getEntries(SM, DIR)).toHaveLength(1);
  });

  it('a cancelled list (collapse / unmount) records no error', async () => {
    const p = fileTreeStore.list(SM, DIR);
    fileTreeStore.abandon(SM, DIR);
    await expect(p).resolves.toMatchObject({ error: 'cancelled' });
    expect(fileTreeStore.getError(SM, DIR)).toBeNull();
  });

  it('unwatch prunes the cached listing (bounds cache; forces re-list on re-expand)', async () => {
    await deliverListing(SM, DIR, {
      entries: [{ name: 'a.txt', path: DIR + '/a.txt', kind: 'file', size: 1, mtime: '' }]
    });
    fileTreeStore.watch(SM, DIR);
    expect(fileTreeStore.getEntries(SM, DIR)).toBeDefined();

    fileTreeStore.unwatch(SM, DIR);

    // Cache dropped → next expand is a cache miss → re-list; and nothing lingers in memory.
    expect(fileTreeStore.getEntries(SM, DIR)).toBeUndefined();
    expect(fileTreeStore.isWatched(SM, DIR)).toBe(false);
  });

  it('a list response that lands after unwatch does NOT re-populate the pruned cache', () => {
    // Reproduces the collapse-during-in-flight-relist race: a list is in flight when the user
    // collapses (unwatch), then the response arrives. It must be dropped, not cached.
    fileTreeStore.watch(SM, DIR);
    fileTreeStore.list(SM, DIR); // in-flight
    const cid = (mockSend.mock.calls.filter(([t]) => t === 'filetree:list').at(-1)?.[1] as {
      correlationId: string;
    }).correlationId;

    fileTreeStore.unwatch(SM, DIR); // collapse cancels the pending

    emit('filetree:listResult', {
      correlationId: cid,
      sessionManagerId: SM,
      path: DIR,
      entries: [{ name: 'stale.txt', path: DIR + '/stale.txt', kind: 'file', size: 1, mtime: '' }],
      truncated: false,
      error: null
    });

    // The late response is ignored — the pruned key stays empty, preserving re-list-on-re-expand.
    expect(fileTreeStore.getEntries(SM, DIR)).toBeUndefined();
  });
});

describe('parentDir', () => {
  it('resolves POSIX paths, with `/` as the parent of a top-level entry', () => {
    expect(parentDir('/foo')).toBe('/');
    expect(parentDir('/foo/bar')).toBe('/foo');
    expect(parentDir('/foo/bar/')).toBe('/foo');
    expect(parentDir('/')).toBeNull();
  });

  it('keeps the drive root as `C:\\`, never the drive-relative `C:`', () => {
    expect(parentDir('C:\\foo')).toBe('C:\\');
    expect(parentDir('C:\\foo\\bar')).toBe('C:\\foo');
    expect(parentDir('C:/foo')).toBe('C:/');
    expect(parentDir('C:\\')).toBeNull();
    expect(parentDir('C:')).toBeNull();
  });

  it('treats the share as the root of a UNC tree', () => {
    expect(parentDir('\\\\host\\share\\foo')).toBe('\\\\host\\share');
    expect(parentDir('\\\\host\\share\\foo\\bar')).toBe('\\\\host\\share\\foo');
    expect(parentDir('\\\\host\\share')).toBeNull();
  });
});

describe('fileTreeStore root invalidation', () => {
  beforeEach(() => {
    handlers.clear();
    mockSend.mockClear();
    fileTreeStore.cleanup();
    fileTreeStore.initialize();
  });

  const listCount = (path: string) =>
    mockSend.mock.calls.filter(([t, p]) => t === 'filetree:list' && p.path === path).length;

  it('a change directly under `/` re-lists the cached root', async () => {
    await deliverListing(SM, '/');
    mockSend.mockClear();
    emit('filetree:event', { sessionId: SM, path: '/foo', changeType: 'created' });
    await Promise.resolve();
    expect(listCount('/')).toBe(1);
  });

  it('a change directly under a Windows drive root re-lists `C:\\`', async () => {
    await deliverListing(SM, 'C:\\');
    mockSend.mockClear();
    emit('filetree:event', { sessionId: SM, path: 'C:\\foo', changeType: 'created' });
    await Promise.resolve();
    expect(listCount('C:\\')).toBe(1);
  });

  it('a rename out of the root invalidates the old parent too', async () => {
    await deliverListing(SM, '/');
    mockSend.mockClear();
    emit('filetree:event', { sessionId: SM, path: '/a/x', oldPath: '/x', changeType: 'renamed' });
    await Promise.resolve();
    expect(listCount('/')).toBe(1);
  });
});