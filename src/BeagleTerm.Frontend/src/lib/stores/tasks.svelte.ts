import { hostLabelOf } from '$lib/utils/host-name';
import { flushSync } from 'svelte';
import { send } from '$lib/stores/messages';
import { createGitClient, repoLocationFrom, type GitTarget } from '$lib/stores/git';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';

/** Attachment kind for a task. Mirrors `DesktopAttachmentKinds.Task`. */
const TASK_ATTACHMENT_KIND = 'task';
/** How long Finish keeps retrying a worktree removal after stopping the worker (about 4s). */
const RELEASE_RETRIES = 8;
/** How long a stopped worker is given to exit and let go of the worktree before it is removed. */
const WORKER_EXIT_MS = 2_000;
const RELEASE_RETRY_MS = 500;

/**
 * A task is one unit of parallel work in a repository: a branch checked out in its own worktree,
 * so two agents never write into the same files and each task's diff is its own.
 *
 * ## What persists
 *
 * The BINDING (host, repository, worktree, branch, base), as a desktop attachment — the same
 * mechanism widget panels use, and for the same reason: a task is not a session, so there is
 * nothing to verify against a daemon and nothing that can be "gone" in the sense restore must
 * act on. Status and diff are re-derived. A task whose worktree vanished outside the app comes
 * back marked **missing**, never deleted: not finding a directory is not proof the user is done
 * with the task.
 *
 * ## Which host a restored task reads
 *
 * A session-manager id is minted per connect and means nothing after a reload, so the durable
 * half of the binding is the OWNER (`ownerProcessId`, the attachment row's own column: the desktop
 * process the task was started from) and the HOST (`hostKey`, the owner's backend-sent connection
 * key). Restore resolves each task to its own owner's session when that owner connects
 * (`bindOwner`), whatever order the desktop's sessions come up in; a task whose owner is gone is
 * adopted by a process on the same desktop connected to the SAME host, and the new owner is
 * persisted. Until then the task is unbound and nothing is read for it — an unbound git call
 * would run against the default (local) session, which is another host's checkout.
 *
 * There is no positional fallback. A record with no owner or no host predates this binding and
 * is dropped at restore (its row forgotten; the worktree and branch on disk are untouched).
 *
 * ## Where safety lives
 *
 * Not here. Whether a worktree may be removed is decided by the daemon (`git.worktree.remove`
 * refuses anything unsaved and names it); this store only carries the refusal to the caller and
 * passes an acknowledgement back. A UI that skipped this store would meet the same refusals.
 */

export type TaskState = 'unknown' | 'clean' | 'dirty' | 'missing';

export interface TaskStatus {
  state: TaskState;
  dirty: number;
  untracked: number;
  unpushed: number;
  inProgress: string | null;
}

export interface Task {
  /** The attachment id. */
  id: string;
  title: string;
  /** Which host, and the MAIN checkout the worktree hangs off. */
  target: GitTarget;
  worktreePath: string;
  branch: string;
  baseRef: string;
  /** The desktop process the task was started from (or adopted by). Durable, layout-persisted. */
  ownerProcessId: string;
  /** The owner's host: its backend connection key (`'local'` for this PC). Durable. */
  hostKey: string;
  /** The host's name as the backend labels it, for "Connect … to review". */
  hostLabel: string;
  /**
   * Restored with its owner no longer on the desktop: the first process on the desktop that
   * connects to `hostKey` adopts it. In memory only — the adoption is what gets persisted.
   */
  ownerMissing: boolean;
  /**
   * The worker's block id in THIS page. Not durable: an inline PTY's block id is re-minted on
   * reload; `workerKey` is what survives.
   */
  workerId: string | null;
  /** The worker's durable work key (`pty:<daemonProcessId>`), written when the worker binds. */
  workerKey: string | null;
  /** Goes up by one in every write that changes `workerKey`; 0 while no worker has bound. */
  workerGen: number;
  status: TaskStatus;
}

interface TaskPayload {
  title: string;
  repoPath: string;
  worktreePath: string;
  branch: string;
  baseRef: string;
  hostKey: string;
  hostLabel: string;
  workerKey?: string | null;
  workerGen?: number;
}

/** The host a session manager is connected to, as the backend keys and labels it. */
export interface TaskHost {
  key: string;
  label: string;
}

export type HostOf = (sessionManagerId: string) => TaskHost | undefined;

/** The local bridge's connection key (`TransportConfig.LocalConnectionKey`). */
const LOCAL_HOST_KEY = 'local';

const defaultHostOf: HostOf = (sessionManagerId) => {
  const sm = sessionManagerId ? sessionManagerStore.getSessionManager(sessionManagerId) : undefined;
  if (!sm) return undefined;
  // The backend's own key (`sm:connected`); never derived from the URI, which omits what the
  // backend fills in (`user@host:22`).
  const key = sm.connectionKey ?? (sm.connectionKind === 'local' ? LOCAL_HOST_KEY : undefined);
  return key ? { key, label: sm.hostLabel ?? key } : undefined;
};

/** How a task's host is named to the user. */
export function hostDisplayName(task: Pick<Task, 'hostKey' | 'hostLabel'>): string {
  return hostLabelOf(task.hostKey, task.hostLabel);
}

/** The daemon process a worker key names, for a terminal worker. */
export function workerDaemonProcessId(workerKey: string | null | undefined): string | null {
  return workerKey?.startsWith('pty:') ? workerKey.slice(4) || null : null;
}

/** A desktop process as restore and `bindOwner` see it: its id and, once connected, its session. */
export interface TaskOwnerCandidate {
  id: string;
  sessionManagerId?: string;
}

export interface TaskAttachment {
  id: string;
  kind: string;
  ownerProcessId?: string | null;
  payload?: Partial<TaskPayload> | null;
}

/** A refusal from the daemon: nothing was removed, and this is what would have been. */
export interface TaskRefusal {
  refused: true;
  reason: string;
  wouldLose: string[];
}

/** One changed path in a task's inventory. Counts are absent when git listed no counts for it, and for a binary file. */
export interface TaskChangedFile {
  path: string;
  oldPath?: string | null;
  /** git's own letter: A, M, D, R, T (C or U where git reports them). */
  status: string;
  insertions?: number | null;
  deletions?: number | null;
  binary: boolean;
}

/**
 * A task's change inventory since it left its base (`git:changesSinceBase`). `totals` describe the
 * whole listing; `files` + `untracked` carry at most 2,000 paths (`listed`). `complete` is false
 * when a listing hit the daemon's output cap, so the totals are a lower bound. `no-merge-base` is
 * git saying the branch shares no history with the base; anything that went wrong is
 * `git-failed`, never that.
 */
export type TaskChanges =
  | {
      result: 'ok';
      mergeBase: string;
      files: TaskChangedFile[];
      untracked: string[];
      totals: { files: number; insertions: number; deletions: number; untracked: number };
      listed: number;
      complete: boolean;
    }
  | { result: 'no-merge-base' }
  | { result: 'git-failed'; reason: string };

/** One path's patch since the base (`git:diffSinceBase`). No hunks: the path no longer differs. `partial`: the patch hit the cap. */
export type TaskPatch =
  | { result: 'ok'; mergeBase: string; path: string; oldPath?: string | null; hunks: unknown[]; binary: boolean; partial: boolean }
  | { result: 'no-merge-base' }
  | { result: 'git-failed'; reason: string };

export type GitCall = (target: GitTarget, method: string, params: Record<string, unknown>) => Promise<Record<string, unknown> | null>;

const defaultGitCall: GitCall = async (target, method, params) => {
  const client = createGitClient(target);
  try {
    const outcome = await client.call(method, params);
    return outcome.ok ? (outcome.value as Record<string, unknown>) : null;
  } finally {
    client.dispose();
  }
};

const UNKNOWN: TaskStatus = { state: 'unknown', dirty: 0, untracked: 0, unpushed: 0, inProgress: null };

/** A branch-safe slug: lowercase, ascii, dash-separated. */
export function slugify(title: string): string {
  const slug = title
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '')
    .slice(0, 40);
  return slug || 'task';
}

/** The parent directory of a path, on either separator, and the separator it used. */
function splitParent(path: string): { parent: string; sep: string; name: string } {
  const trimmed = path.replace(/[\\/]+$/, '');
  const i = Math.max(trimmed.lastIndexOf('/'), trimmed.lastIndexOf('\\'));
  const sep = trimmed.includes('\\') && !trimmed.includes('/') ? '\\' : '/';
  return i < 0
    ? { parent: '', sep, name: trimmed }
    : { parent: trimmed.slice(0, i) || sep, sep, name: trimmed.slice(i + 1) };
}

/** Where a task's worktree goes: a sibling of the repository (its parent exists, so the daemon needs no mkdir), never inside it. */
export function worktreePathFor(repoPath: string, slug: string): string {
  const { parent, sep, name } = splitParent(repoPath);
  return `${parent}${sep}${name}.task-${slug}`;
}

function createTaskStore(gitCall: GitCall = defaultGitCall) {
  let byDesktop = $state<Record<string, Task[]>>({});
  let call = gitCall;
  let hostOf: HostOf = defaultHostOf;

  /** A task with a session to read through. Anything else must not reach git (see the header). */
  const isBound = (t: Task) => !!t.target.sessionManagerId;

  function tasksFor(desktopId: string): Task[] {
    return byDesktop[desktopId] ?? [];
  }

  function find(taskId: string): { desktopId: string; task: Task } | null {
    for (const [desktopId, list] of Object.entries(byDesktop)) {
      const task = list.find((t) => t.id === taskId);
      if (task) return { desktopId, task };
    }
    return null;
  }

  function persist(desktopId: string, task: Task): void {
    send('desktop:recordAttachment', {
      desktopId,
      id: task.id,
      kind: TASK_ATTACHMENT_KIND,
      ownerProcessId: task.ownerProcessId,
      payload: {
        title: task.title,
        repoPath: task.target.repoPath,
        worktreePath: task.worktreePath,
        branch: task.branch,
        baseRef: task.baseRef,
        hostKey: task.hostKey,
        hostLabel: task.hostLabel,
        workerKey: task.workerKey,
        workerGen: task.workerGen
      } satisfies TaskPayload
    });
  }

  function mutate(taskId: string, fn: (t: Task) => void): void {
    const hit = find(taskId);
    if (!hit) return;
    fn(hit.task);
    byDesktop = { ...byDesktop };
    flushSync();
  }

  /**
   * Create the branch and its worktree, then record the task. Returns null (and records nothing)
   * if the daemon refused: a task row for a worktree that does not exist is the failure this
   * order avoids.
   */
  async function start(
    desktopId: string,
    target: GitTarget,
    title: string,
    baseRef: string,
    ownerProcessId: string
  ): Promise<Task | null> {
    // The host is part of the record from the first write: a task that cannot say which host it
    // lives on would be dropped at the next restore, so it is not created at all.
    const host = hostOf(target.sessionManagerId);
    if (!host || !ownerProcessId) return null;
    const id = `task-${crypto.randomUUID()}`;
    const slug = `${slugify(title)}-${id.slice(5, 11)}`;
    const branch = `task/${slug}`;
    const worktreePath = worktreePathFor(target.repoPath, slug);

    const reply = await call(target, 'git:worktree:add', { path: worktreePath, branch, base: baseRef, taskId: id });
    if (!reply || reply.success !== true) return null;

    const task: Task = $state({
      id, title, target, worktreePath: (reply.path as string) ?? worktreePath, branch, baseRef,
      ownerProcessId, hostKey: host.key, hostLabel: host.label, ownerMissing: false,
      workerId: null, workerKey: null, workerGen: 0, status: { ...UNKNOWN, state: 'clean' }
    });
    byDesktop = { ...byDesktop, [desktopId]: [...tasksFor(desktopId), task] };
    flushSync();
    persist(desktopId, task);
    return task;
  }

  /**
   * Start a task from wherever the user is standing: find the repository's MAIN checkout through
   * the host (the cwd may itself be inside another task's worktree), and cut the task from `base`,
   * or from the branch the main checkout is on.
   */
  async function startFromCwd(
    desktopId: string,
    sessionManagerId: string,
    cwd: string,
    title: string,
    base: string | null,
    ownerProcessId: string
  ): Promise<{ task: Task } | { error: string }> {
    if (!hostOf(sessionManagerId)) return { error: 'This session is not connected to a host yet' };
    const listed = await call({ sessionManagerId, repoPath: cwd }, 'git:worktree:list', {});
    const main = repoLocationFrom(listed, cwd)?.main;
    if (!main) return { error: 'Not inside a git repository on this host' };
    const task = await start(
      desktopId, { sessionManagerId, repoPath: main.path }, title, base ?? main.branch ?? 'HEAD', ownerProcessId);
    return task ? { task } : { error: 'Could not create the worktree (see the host for details)' };
  }

  let stopWorker: ((workerId: string) => void) | null = null;
  /** The block showing a worker key's process in this page, if any (desktop store, via TaskPanel). */
  let locateWorker: ((workerKey: string) => string | null) | null = null;

  /** The worker's block id now: the one this page started, else wherever its process is showing. */
  function currentWorkerId(t: Task): string | null {
    return t.workerId ?? (t.workerKey && locateWorker ? locateWorker(t.workerKey) : null);
  }

  /** Writes a worker key, bumping the generation only when the key actually changes. */
  function applyWorkerKey(t: Task, workerKey: string | null): boolean {
    if (t.workerKey === workerKey) return false;
    t.workerKey = workerKey;
    if (workerKey) t.workerGen += 1;
    return true;
  }

  /**
   * Link the terminal that is working in the worktree. `daemonProcessId` is passed when the block
   * is already bound to its process; otherwise `workerBound` writes the durable key when it binds.
   */
  function setWorker(taskId: string, workerId: string | null, daemonProcessId?: string): void {
    const hit = find(taskId);
    if (!hit) return;
    mutate(taskId, (t) => {
      t.workerId = workerId;
      if (workerId === null) applyWorkerKey(t, null);
      else if (daemonProcessId) applyWorkerKey(t, `pty:${daemonProcessId}`);
    });
    persist(hit.desktopId, hit.task);
  }

  /**
   * A block learned its daemon process (`recordInlinePtySession`). If it is a task's worker, that
   * process id is the worker's durable key — the block id is re-minted on reload, the process id
   * is what a reattached block is found by.
   */
  function workerBound(executionId: string, daemonProcessId: string): void {
    for (const [desktopId, list] of Object.entries(byDesktop)) {
      for (const t of list) {
        if (t.workerId !== executionId) continue;
        if (!applyWorkerKey(t, `pty:${daemonProcessId}`)) return;
        byDesktop = { ...byDesktop };
        flushSync();
        persist(desktopId, t);
        return;
      }
    }
  }

  /** What removing the worktree would lose, in the words the daemon refuses with (`GitWorktreeOps.RemoveAsync`). */
  function wouldLose(status: TaskStatus): string[] {
    return [
      ...(status.dirty > 0 ? ['dirty'] : []),
      ...(status.untracked > 0 ? ['untracked'] : []),
      ...(status.inProgress ? ['inProgress'] : [])
    ];
  }

  /** Re-read the task's state from the host. A vanished worktree is `missing`, not an error. Null: not asked, or no answer. */
  async function refresh(taskId: string): Promise<TaskStatus | null> {
    const hit = find(taskId);
    if (!hit || !isBound(hit.task)) return null;
    const reply = await call(hit.task.target, 'git:worktree:status', { path: hit.task.worktreePath });
    if (!reply) return null; // unreachable host: keep what was last known
    const status: TaskStatus = reply.missing === true
      ? { ...UNKNOWN, state: 'missing' }
      : {
        state: reply.clean === true ? 'clean' : 'dirty',
        dirty: Number(reply.dirty ?? 0),
        untracked: Number(reply.untracked ?? 0),
        unpushed: Number(reply.unpushed ?? 0),
        inProgress: (reply.inProgress as string | null) ?? null
      };
    mutate(taskId, (t) => (t.status = status));
    return status;
  }

  /**
   * The task's change inventory: every path that differs since it left its base, committed or
   * not, with counts, plus its untracked files. `pathPrefix` (root-relative) narrows it to one
   * subtree when the list is longer than one reply carries. Null: the host could not be asked.
   */
  async function changes(taskId: string, pathPrefix?: string): Promise<TaskChanges | null> {
    const hit = find(taskId);
    if (!hit || !isBound(hit.task)) return null;
    const reply = await call({ ...hit.task.target, repoPath: hit.task.worktreePath }, 'git:changesSinceBase', {
      base: hit.task.baseRef,
      // The daemon holds this request to the worktree it bound to the task at creation.
      taskId: hit.task.id,
      ...(pathPrefix ? { pathPrefix } : {})
    });
    return reply ? (reply as unknown as TaskChanges) : null;
  }

  /** One path's patch since the base, read fresh: it does not depend on the inventory that listed it. */
  async function patch(taskId: string, path: string, oldPath?: string | null): Promise<TaskPatch | null> {
    const hit = find(taskId);
    if (!hit || !isBound(hit.task)) return null;
    const reply = await call({ ...hit.task.target, repoPath: hit.task.worktreePath }, 'git:diffSinceBase', {
      base: hit.task.baseRef,
      taskId: hit.task.id,
      path,
      ...(oldPath ? { oldPath } : {})
    });
    return reply ? (reply as unknown as TaskPatch) : null;
  }

  /**
   * Finish: remove the worktree, then the branch. The caller stops the worker FIRST — removing a
   * directory under a running process is the race this ordering exists to avoid.
   *
   * A refusal is returned, not thrown: it is the normal answer for a task with unsaved work, and
   * the caller shows `wouldLose` and calls again with `acknowledge` set to exactly that list.
   */
  async function finish(
    taskId: string,
    options: { acknowledgeLoss?: string[]; deleteBranch?: boolean; acknowledgeUnmerged?: boolean } = {}
  ): Promise<{ done: true; branchKept?: TaskRefusal } | TaskRefusal | { done: false }> {
    const hit = find(taskId);
    // Unbound: the only session to ask is another host's, so nothing is asked.
    if (!hit || !isBound(hit.task)) return { done: false };
    const { task, desktopId } = hit;
    const workerId = currentWorkerId(task);

    // Worktree removal runs from the main checkout; the daemon will not remove the one it runs in.
    const remove = () =>
      call(task.target, 'git:worktree:remove', { path: task.worktreePath, acknowledge: options.acknowledgeLoss });
    // `null` is a failed attempt, not a verdict: the git client turns a reply that carries an
    // `error` string (what a failed `git worktree remove` answers) into a failed outcome, so the
    // directory lock arrives here as null and must reach the retry below.
    // On Windows a worker holding the directory makes `git worktree remove` fail AFTER git has
    // dropped the registration, so no retry can succeed ("not a working tree", directory left).
    // The worker must be gone before the first attempt. Only when the finish is going ahead anyway
    // (nothing to lose, or the user acknowledged exactly that): a refusal must leave the worker running.
    // Looked at now, not taken from the card: the card's state is from the last read, and the worker
    // has been writing since. Docs: docs/states/task-finish.md.
    let agreed = true;
    if (workerId && stopWorker) {
      const now = await refresh(taskId);
      if (!now) return { done: false };
      const loses = wouldLose(now);
      const acknowledged = new Set(options.acknowledgeLoss ?? []);
      agreed = loses.length === acknowledged.size && loses.every((kind) => acknowledged.has(kind));
      if (agreed) {
        stopWorker(workerId);
        await new Promise((r) => setTimeout(r, WORKER_EXIT_MS));
      }
    }
    let removed = await remove();
    // A refusal leaves the worker alone: stopping an agent for a finish that did not happen would
    // cost the user its session. A plain failure with a worker running is the Windows directory lock,
    // so stop it and try again.
    if (removed?.refused === true) return asRefusal(removed);
    if (removed?.success !== true) {
      // Failed is no verdict either way: with work nobody agreed to lose, the worker is not stopped to try again.
      if (!agreed) return { done: false };
      if (workerId && stopWorker) stopWorker(workerId);
      // Stopping is a request, and a worker that was already ending is not ours to stop: either way
      // the process lets go of the directory a moment later, so one immediate retry loses that race
      // (seen as "Could not finish the task" when Finish is clicked while a short worker exits).
      for (let attempt = 0; attempt <= RELEASE_RETRIES; attempt++) {
        if (attempt > 0) await new Promise((r) => setTimeout(r, RELEASE_RETRY_MS));
        removed = await remove();
        if (removed?.refused === true) return asRefusal(removed);
        if (removed?.success === true) break;
      }
    }
    if (removed?.success !== true) return { done: false };
    // Where removal succeeded under a live worker (POSIX), it is now running in a deleted directory.
    if (workerId) stopWorker?.(workerId);

    let branchKept: TaskRefusal | undefined;
    if (options.deleteBranch !== false) {
      const del = await call(task.target, 'git:branch:delete', {
        name: task.branch,
        acknowledge: options.acknowledgeUnmerged ? ['unmerged'] : undefined
      });
      // The worktree is already gone, so the task is over either way; an unmerged branch is kept and
      // reported so the user decides whether its commits matter.
      if (del?.refused === true) branchKept = asRefusal(del);
    }

    byDesktop = { ...byDesktop, [desktopId]: tasksFor(desktopId).filter((t) => t.id !== taskId) };
    flushSync();
    send('desktop:forgetAttachment', { id: taskId });
    return branchKept ? { done: true, branchKept } : { done: true };
  }

  function asRefusal(r: Record<string, unknown>): TaskRefusal {
    return { refused: true, reason: String(r.reason ?? 'refused'), wouldLose: (r.wouldLose as string[]) ?? [] };
  }

  /**
   * Forget a task without touching the host: the attachment goes, the worktree and branch are left
   * in place (the UI says so). For a task whose worktree the user already removed, or whose host
   * they will not reconnect.
   */
  function dismiss(taskId: string): void {
    const hit = find(taskId);
    if (!hit) return;
    byDesktop = { ...byDesktop, [hit.desktopId]: tasksFor(hit.desktopId).filter((t) => t.id !== taskId) };
    flushSync();
    send('desktop:forgetAttachment', { id: taskId });
  }

  /** `sessionManagerId` when it is connected to `hostKey`, else nothing: never another host's. */
  function sessionOn(hostKey: string, sessionManagerId: string | undefined): string {
    return sessionManagerId && hostOf(sessionManagerId)?.key === hostKey ? sessionManagerId : '';
  }

  /**
   * Bring tasks back from the layout. `processes` are the desktop's processes as they stand now
   * (usually not connected yet — `bindOwner` binds each as it connects). Status is unknown until
   * the first refresh. Replaces rather than appends: restore may run twice for one desktop.
   *
   * Resolution, and nothing else: the owner on the desktop → its own session; the owner gone → a
   * process on the desktop connected to the same host adopts it (persisted), else it waits for
   * one; no owner or no host on the record → dropped and its row forgotten.
   */
  function restore(
    desktopId: string,
    attachments: readonly TaskAttachment[],
    processes: readonly TaskOwnerCandidate[]
  ): void {
    const restored: Task[] = [];
    const adopted: Task[] = [];
    for (const a of attachments) {
      if (a.kind !== TASK_ATTACHMENT_KIND) continue;
      const p = a.payload;
      if (!p?.repoPath || !p.worktreePath || !p.branch) continue; // a binding with no tree cannot be re-established
      if (!a.ownerProcessId || !p.hostKey) {
        // Written before tasks knew their host. Nothing can say which host it meant, and guessing
        // is how a task reopened against another host's checkout. The worktree is left alone.
        send('desktop:forgetAttachment', { id: a.id });
        continue;
      }
      const hostKey = p.hostKey;
      const owner = processes.find((x) => x.id === a.ownerProcessId);
      let ownerProcessId = a.ownerProcessId;
      let sessionManagerId = sessionOn(hostKey, owner?.sessionManagerId);
      let ownerMissing = !owner;
      if (!owner) {
        const adopter = processes.find((x) => sessionOn(hostKey, x.sessionManagerId));
        if (adopter) {
          ownerProcessId = adopter.id;
          sessionManagerId = adopter.sessionManagerId!;
          ownerMissing = false;
        }
      }
      // A second restore of the same desktop (reattach) keeps what only this page knew.
      const previous = tasksFor(desktopId).find((t) => t.id === a.id);
      const task: Task = $state({
        id: a.id,
        title: p.title ?? p.branch,
        target: { sessionManagerId, repoPath: p.repoPath },
        worktreePath: p.worktreePath,
        branch: p.branch,
        baseRef: p.baseRef ?? 'HEAD',
        ownerProcessId,
        hostKey,
        hostLabel: p.hostLabel ?? hostKey,
        ownerMissing,
        workerId: previous?.workerId ?? null,
        workerKey: p.workerKey ?? null,
        workerGen: Number(p.workerGen ?? 0),
        status: previous?.status ?? { ...UNKNOWN }
      });
      restored.push(task);
      if (ownerProcessId !== a.ownerProcessId) adopted.push(task);
    }
    if (restored.length === 0) return;
    const existing = tasksFor(desktopId).filter((t) => !restored.some((r) => r.id === t.id));
    byDesktop = { ...byDesktop, [desktopId]: [...existing, ...restored] };
    flushSync();
    for (const t of adopted) persist(desktopId, t);
    for (const t of restored) if (isBound(t)) void refresh(t.id);
  }

  /**
   * A desktop process connected (or was re-bound to the session it kept). Every task it owns is
   * pointed at that session, and a task whose owner is gone is adopted by it if it is on the same
   * host. Called beside `widgetPanelStore.bindSession` on both connect paths; each task waits for
   * its own owner, so the order the desktop's sessions come up in decides nothing.
   */
  function bindOwner(desktopId: string, processId: string, sessionManagerId: string): void {
    const host = hostOf(sessionManagerId);
    if (!host) return;
    const changed: Task[] = [];
    const adopted: Task[] = [];
    for (const t of tasksFor(desktopId)) {
      if (t.hostKey !== host.key) continue; // never bound to another host, owner or not
      if (t.ownerProcessId === processId) {
        if (t.target.sessionManagerId === sessionManagerId) continue;
      } else if (t.ownerMissing) {
        t.ownerProcessId = processId;
        t.ownerMissing = false;
        adopted.push(t);
      } else {
        continue;
      }
      t.target = { ...t.target, sessionManagerId };
      changed.push(t);
    }
    if (changed.length === 0) return;
    byDesktop = { ...byDesktop };
    flushSync();
    for (const t of adopted) persist(desktopId, t);
    for (const t of changed) void refresh(t.id);
  }

  function reset(): void {
    byDesktop = {};
  }

  /**
   * The desktop was shut down: its tasks go from the page (the backend dropped their layout rows
   * with the desktop; the worktrees on the host are untouched). They used to stay in `byDesktop`
   * for the life of the page.
   */
  function forgetDesktop(desktopId: string): void {
    if (!(desktopId in byDesktop)) return;
    const { [desktopId]: _gone, ...rest } = byDesktop;
    byDesktop = rest;
  }

  return {
    /** Every desktop's tasks, replaced whole on each write. The rail's tasks splitter reads it (§2.5). */
    get byDesktop(): Readonly<Record<string, readonly Task[]>> { return byDesktop; },
    tasksFor, start, startFromCwd, setWorker, workerBound, refresh, changes, patch, finish, dismiss, restore, bindOwner,
    reset, forgetDesktop,
    isBound,
    setGitCall: (g: GitCall) => (call = g),
    /** Test seam: how a session manager's host is read (default: the session-manager store). */
    setHostOf: (h: HostOf | null) => (hostOf = h ?? defaultHostOf),
    setWorkerStopper: (f: ((workerId: string) => void) | null) => (stopWorker = f),
    setWorkerLocator: (f: ((workerKey: string) => string | null) | null) => (locateWorker = f)
  };
}

export const taskStore = createTaskStore();
