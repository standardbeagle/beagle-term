/**
 * Auto-refresh for git panels. A panel watches four directories of its repository through the
 * file tree's watch (`filetree:watch`; non-recursive, refcounted in fileTreeStore and re-issued on
 * reconnect): the worktree root, `.git` (HEAD, index, MERGE_HEAD, ...), `.git/refs/heads` and
 * `.git/refs/tags`. Each relevant `filetree:event` pokes a debounced scheduler, so a commit — which
 * touches the index, a ref, HEAD's log and the objects in one burst — costs one refresh.
 *
 * Limits: the watch is non-recursive, so an edit in a subdirectory of the worktree is not seen
 * until something under `.git` moves (staging it does). A panel's repoPath is the worktree root
 * (Resolve-BeagleGitRepoPath), but in a linked worktree `.git` is a file, not a directory: there
 * only the root is watched, and HEAD/index/ref moves wait for a manual refresh (R).
 */
import { untrack } from 'svelte';
import { on } from '$lib/stores/messages';
import { fileTreeStore } from '$lib/stores/filetree.svelte';
import type { GitClient, GitTarget } from '$lib/stores/git';
import type { WidgetKind } from '$lib/types';
import { nextRead, type OnPanelData } from '$lib/utils/read-order';
import { panelArgs, refillRequest, normalizeRefill } from '$lib/stores/widget-refill';

/** Names under `.git` whose churn says nothing about what a panel shows. */
const GIT_NOISE = new Set(['objects', 'logs', 'COMMIT_EDITMSG', 'gc.log', 'hooks', 'info', 'config', 'description']);

function sepOf(path: string): string {
  return path.includes('\\') && !path.includes('/') ? '\\' : '/';
}

function trimEnd(path: string): string {
  return path.length > 1 ? path.replace(/[/\\]+$/, '') : path;
}

/** Comparable form: forward slashes, no trailing slash, drive paths case-folded. */
export function normalizePath(path: string): string {
  const p = trimEnd(path.replace(/\\/g, '/'));
  return /^[a-z]:\//i.test(p) ? p.toLowerCase() : p;
}

/** The directories a panel on `repoPath` watches, in `repoPath`'s own separator. */
export function gitWatchDirs(repoPath: string): string[] {
  const root = trimEnd(repoPath);
  const sep = sepOf(root);
  const git = `${root}${sep}.git`;
  return [root, git, `${git}${sep}refs${sep}heads`, `${git}${sep}refs${sep}tags`];
}

/** Whether a change at `path` can alter what a panel on `repoPath` shows. */
export function isRelevantChange(repoPath: string, path: string): boolean {
  const root = normalizePath(repoPath);
  const p = normalizePath(path);
  if (p.endsWith('.lock')) return false; // the transient half of every git write
  const git = `${root}/.git`;
  if (p === git) return false; // the directory itself: its entries report their own changes
  if (p.startsWith(`${git}/`)) {
    const rest = p.slice(git.length + 1);
    if (rest.startsWith('refs/')) return true;
    return !GIT_NOISE.has(rest);
  }
  return p.startsWith(`${root}/`); // a top-level worktree entry
}

export interface Timers {
  now(): number;
  set(fn: () => void, ms: number): unknown;
  clear(handle: unknown): void;
}

const realTimers: Timers = {
  now: () => Date.now(),
  set: (fn, ms) => setTimeout(fn, ms),
  clear: (h) => clearTimeout(h as ReturnType<typeof setTimeout>),
};

/**
 * Trailing debounce with a floor between runs, and no overlap: a poke during a run re-runs once
 * after it. The floor is what stops a refresh that itself rewrites the index (git status refreshes
 * stale stat data) from feeding back into a loop: its echo lands inside the floor and is folded
 * into at most one more run.
 */
export function createRefreshScheduler(
  run: () => Promise<void> | void,
  opts: { debounceMs?: number; minIntervalMs?: number; timers?: Timers } = {},
) {
  const debounceMs = opts.debounceMs ?? 300;
  const minIntervalMs = opts.minIntervalMs ?? 1000;
  const timers = opts.timers ?? realTimers;
  let handle: unknown = null;
  let running = false;
  let again = false;
  let lastRun = -Infinity;
  let disposed = false;

  async function fire() {
    handle = null;
    if (disposed) return;
    if (running) {
      again = true;
      return;
    }
    const wait = lastRun + minIntervalMs - timers.now();
    if (wait > 0) {
      handle = timers.set(fire, wait);
      return;
    }
    running = true;
    lastRun = timers.now();
    try {
      await run();
    } finally {
      running = false;
      if (again && !disposed) {
        again = false;
        poke();
      }
    }
  }

  function poke() {
    if (disposed) return;
    if (running) {
      again = true;
      return;
    }
    if (handle !== null) timers.clear(handle);
    handle = timers.set(fire, debounceMs);
  }

  function dispose() {
    disposed = true;
    if (handle !== null) timers.clear(handle);
    handle = null;
  }

  return { poke, dispose };
}

/**
 * Watch `target`'s repository and call `onChange` (debounced) when it moves. Returns the disposer,
 * which releases exactly the watches it took. `also` is a message that says the host has something new.
 */
export function watchGitRepo(target: GitTarget | undefined, onChange: () => Promise<void> | void, also?: string): () => void {
  // A panel whose client has no target yet (or a test's stub client) has nothing to watch.
  const smId = target?.sessionManagerId;
  if (!target || !smId || !target.repoPath) return () => {};
  const dirs = gitWatchDirs(target.repoPath);
  const scheduler = createRefreshScheduler(onChange);
  const off = on<{ sessionId?: string; path?: string; oldPath?: string | null; changeType?: string }>(
    'filetree:event',
    (payload) => {
      if (payload.sessionId !== smId || !payload.path) return;
      // A resync names a watched directory whose events were lost: anything may have changed.
      if (payload.changeType === 'resync') {
        if (dirs.some((d) => normalizePath(d) === normalizePath(payload.path!))) scheduler.poke();
        return;
      }
      if (isRelevantChange(target.repoPath, payload.path)
        || (payload.oldPath && isRelevantChange(target.repoPath, payload.oldPath))) {
        scheduler.poke();
      }
    },
  );
  const offAlso = also ? on(also, () => scheduler.poke()) : () => {};
  // Untracked: callers set this up inside an $effect, and the store reads its own $state here —
  // tracked, every other panel's watch would re-run the effect and churn these watches.
  untrack(() => {
    for (const d of dirs) fileTreeStore.watch(smId, d);
  });
  return () => {
    off();
    offAlso();
    scheduler.dispose();
    untrack(() => {
      for (const d of dirs) fileTreeStore.unwatch(smId, d);
    });
  };
}

/**
 * Auto-refresh for a panel whose whole contents come from one refill call (DAG, blame, bisect,
 * conflicts): on a repository change, re-run the panel's own refill and hand the result to the
 * panel. `getData` is read at refresh time, so the arguments are the ones on screen now.
 */
export function refillOnChange(
  kind: WidgetKind,
  client: GitClient,
  getData: () => Record<string, unknown>,
  onData: OnPanelData,
): () => void {
  return watchGitRepo(client.target, async () => {
    const args = panelArgs(kind, getData());
    const request = refillRequest(kind, args);
    if (!request) return;
    const asked = nextRead();
    const outcome = await client.call<Record<string, unknown>>(request.method, request.params);
    if (outcome.ok) onData(normalizeRefill(kind, outcome.value, args), { asked, automatic: true });
  }, kind === 'gitHistory' ? 'git:historyProposed' : undefined);
}
