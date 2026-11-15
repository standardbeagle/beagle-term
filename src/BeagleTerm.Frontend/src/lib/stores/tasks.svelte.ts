import { flushSync } from 'svelte';
import { send } from '$lib/stores/messages';
import { createGitClient, type GitTarget } from '$lib/stores/git';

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
  /** The agent chat or terminal working in the worktree, once one is started. */
  workerId: string | null;
  status: TaskStatus;
}

interface TaskPayload {
  title: string;
  repoPath: string;
  worktreePath: string;
  branch: string;
  baseRef: string;
  workerId?: string | null;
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
      ownerProcessId: undefined,
      payload: {
        title: task.title,
        repoPath: task.target.repoPath,
        worktreePath: task.worktreePath,
        branch: task.branch,
        baseRef: task.baseRef,
        workerId: task.workerId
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
    baseRef: string
  ): Promise<Task | null> {
    const id = `task-${crypto.randomUUID()}`;
    const slug = `${slugify(title)}-${id.slice(5, 11)}`;
    const branch = `task/${slug}`;
    const worktreePath = worktreePathFor(target.repoPath, slug);

    const reply = await call(target, 'git:worktree:add', { path: worktreePath, branch, base: baseRef, taskId: id });
    if (!reply || reply.success !== true) return null;

    const task: Task = $state({
      id, title, target, worktreePath: (reply.path as string) ?? worktreePath, branch, baseRef,
      workerId: null, status: { ...UNKNOWN, state: 'clean' }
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
    base: string | null
  ): Promise<{ task: Task } | { error: string }> {
    const listed = await call({ sessionManagerId, repoPath: cwd }, 'git:worktree:list', {});
    const trees = (listed?.worktrees as { path: string; branch?: string | null; isMain?: boolean }[] | undefined) ?? [];
    const main = trees.find((w) => w.isMain);
    if (!main) return { error: 'Not inside a git repository on this host' };
    const task = await start(desktopId, { sessionManagerId, repoPath: main.path }, title, base ?? main.branch ?? 'HEAD');
    return task ? { task } : { error: 'Could not create the worktree (see the host for details)' };
  }

  let stopWorker: ((workerId: string) => void) | null = null;

  /** Link the agent chat or terminal that is working in the worktree. */
  function setWorker(taskId: string, workerId: string | null): void {
    const hit = find(taskId);
    if (!hit) return;
    mutate(taskId, (t) => (t.workerId = workerId));
    persist(hit.desktopId, hit.task);
  }

  /** Re-read the task's state from the host. A vanished worktree is `missing`, not an error. */
  async function refresh(taskId: string): Promise<void> {
    const hit = find(taskId);
    if (!hit) return;
    const reply = await call(hit.task.target, 'git:worktree:status', { path: hit.task.worktreePath });
    if (!reply) return; // unreachable host: keep what was last known
    mutate(taskId, (t) => {
      if (reply.missing === true) {
        t.status = { ...UNKNOWN, state: 'missing' };
        return;
      }
      t.status = {
        state: reply.clean === true ? 'clean' : 'dirty',
        dirty: Number(reply.dirty ?? 0),
        untracked: Number(reply.untracked ?? 0),
        unpushed: Number(reply.unpushed ?? 0),
        inProgress: (reply.inProgress as string | null) ?? null
      };
    });
  }

  /** The task's own diff: everything since it left its base, committed or not. */
  async function diff(taskId: string): Promise<Record<string, unknown> | null> {
    const hit = find(taskId);
    if (!hit) return null;
    return call({ ...hit.task.target, repoPath: hit.task.worktreePath }, 'git:diffSinceBase', {
      base: hit.task.baseRef,
      // The daemon holds this request to the worktree it bound to the task at creation.
      taskId: hit.task.id
    });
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
    if (!hit) return { done: false };
    const { task, desktopId } = hit;

    // Worktree removal runs from the main checkout; the daemon will not remove the one it runs in.
    const remove = () =>
      call(task.target, 'git:worktree:remove', { path: task.worktreePath, acknowledge: options.acknowledgeLoss });
    // `null` is a failed attempt, not a verdict: the git client turns a reply that carries an
    // `error` string (what a failed `git worktree remove` answers) into a failed outcome, so the
    // directory lock arrives here as null and must reach the retry below.
    // On Windows a worker holding the directory makes `git worktree remove` fail AFTER git has
    // dropped the registration, so no retry can succeed ("not a working tree", directory left).
    // The worker must be gone before the first attempt. Only when the finish is going ahead anyway
    // (nothing to lose, or the user acknowledged it): a refusal must leave the worker running.
    if (task.workerId && stopWorker && (options.acknowledgeLoss || task.status.state === 'clean')) {
      stopWorker(task.workerId);
      await new Promise((r) => setTimeout(r, WORKER_EXIT_MS));
    }
    let removed = await remove();
    // A refusal leaves the worker alone: stopping an agent for a finish that did not happen would
    // cost the user its session. A plain failure with a worker running is the Windows directory lock,
    // so stop it and try again.
    if (removed?.refused === true) return asRefusal(removed);
    if (removed?.success !== true) {
      if (task.workerId && stopWorker) stopWorker(task.workerId);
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
    if (task.workerId) stopWorker?.(task.workerId);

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

  /** Forget a task without touching the host — for a task whose worktree the user already removed. */
  function dismiss(taskId: string): void {
    const hit = find(taskId);
    if (!hit) return;
    byDesktop = { ...byDesktop, [hit.desktopId]: tasksFor(hit.desktopId).filter((t) => t.id !== taskId) };
    flushSync();
    send('desktop:forgetAttachment', { id: taskId });
  }

  /**
   * Bring tasks back from the layout. Status is unknown until the first refresh, which restore
   * triggers per task. Replaces rather than appends: restore may run twice for one desktop.
   */
  function restore(
    desktopId: string,
    attachments: readonly TaskAttachment[],
    resolveSessionManagerId: (ownerProcessId: string | null) => string | undefined
  ): void {
    const restored: Task[] = [];
    for (const a of attachments) {
      if (a.kind !== TASK_ATTACHMENT_KIND) continue;
      const p = a.payload;
      if (!p?.repoPath || !p.worktreePath || !p.branch) continue; // a binding with no tree cannot be re-established
      const task: Task = $state({
        id: a.id,
        title: p.title ?? p.branch,
        target: { sessionManagerId: resolveSessionManagerId(a.ownerProcessId ?? null) ?? '', repoPath: p.repoPath },
        worktreePath: p.worktreePath,
        branch: p.branch,
        baseRef: p.baseRef ?? 'HEAD',
        workerId: p.workerId ?? null,
        status: { ...UNKNOWN }
      });
      restored.push(task);
    }
    if (restored.length === 0) return;
    const existing = tasksFor(desktopId).filter((t) => !restored.some((r) => r.id === t.id));
    byDesktop = { ...byDesktop, [desktopId]: [...existing, ...restored] };
    flushSync();
    for (const t of restored) if (t.target.sessionManagerId) void refresh(t.id);
  }

  /** Give a restored task its host once its owner has reconnected. */
  function bindSession(taskId: string, sessionManagerId: string): void {
    mutate(taskId, (t) => (t.target = { ...t.target, sessionManagerId }));
    void refresh(taskId);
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

  return { tasksFor, start, startFromCwd, setWorker, refresh, diff, finish, dismiss, restore, bindSession, reset, forgetDesktop, setGitCall: (g: GitCall) => (call = g), setWorkerStopper: (f: ((workerId: string) => void) | null) => (stopWorker = f) };
}

export const taskStore = createTaskStore();
