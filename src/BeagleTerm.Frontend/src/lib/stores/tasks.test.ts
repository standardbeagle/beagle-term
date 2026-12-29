import { describe, it, expect, vi, beforeEach } from 'vitest';

const { mockSend } = vi.hoisted(() => ({ mockSend: vi.fn() }));
vi.mock('$lib/stores/messages', () => ({
  send: (...a: unknown[]) => mockSend(...a),
  on: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));
vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { taskStore, slugify, worktreePathFor, type GitCall, type TaskAttachment } from './tasks.svelte';

const D = 'desktop-1';
const target = { sessionManagerId: 'sm-1', repoPath: '/home/a/api' };

let calls: { target: unknown; method: string; params: Record<string, unknown> }[];
let replies: Record<string, Record<string, unknown> | null>;
/** A host where everything works and nothing is unsaved. */
const ok = (method: string) => (method === 'git:worktree:status' ? { missing: false, clean: true } : { success: true });
const fake: GitCall = async (t, method, params) => {
  calls.push({ target: t, method, params });
  return replies[method] ?? ok(method);
};

/** Which host each session manager is connected to, as the backend keys it. */
let hosts: Record<string, { key: string; label: string }>;

beforeEach(() => {
  mockSend.mockClear();
  calls = [];
  replies = {};
  hosts = {
    'sm-1': { key: 'local', label: 'local' },
    'sm-9': { key: 'local', label: 'local' }
  };
  taskStore.reset();
  taskStore.setGitCall(fake);
  taskStore.setHostOf((id) => hosts[id]);
  taskStore.setWorkerStarting(null);
});

describe('naming', () => {
  it('makes a branch-safe slug', () => {
    expect(slugify('Fix the  Login: bug!')).toBe('fix-the-login-bug');
    expect(slugify('---')).toBe('task');
    expect(slugify('--upload-pack=x')).toBe('upload-pack-x');
  });
  it('puts the worktree beside the repository on either separator', () => {
    expect(worktreePathFor('/home/a/api', 's')).toBe('/home/a/api.task-s');
    expect(worktreePathFor('C:\\src\\web', 's')).toBe('C:\\src\\web.task-s');
  });
});

describe('start', () => {
  it('creates the worktree first and records the task only if it exists', async () => {
    replies['git:worktree:add'] = { success: false };
    expect(await taskStore.start(D, target, 'x', 'main', 'p1')).toBeNull();
    expect(taskStore.tasksFor(D)).toHaveLength(0);
    expect(mockSend.mock.calls.some(([t]) => t === 'desktop:recordAttachment')).toBe(false);

    replies['git:worktree:add'] = { success: true };
    const t = await taskStore.start(D, target, 'Login bug', 'main', 'p1');
    expect(t?.branch).toMatch(/^task\/login-bug-/);
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    const rec = mockSend.mock.calls.find(([type]) => type === 'desktop:recordAttachment')![1];
    expect(rec).toMatchObject({ desktopId: D, kind: 'task', id: t!.id, ownerProcessId: 'p1' });
    expect(rec.payload).toMatchObject({
      repoPath: '/home/a/api', baseRef: 'main', branch: t!.branch, hostKey: 'local', hostLabel: 'local',
      workerKey: null, workerGen: 0
    });
    expect(rec.payload).not.toHaveProperty('workerId');
  });

  it('records the owner and the host the session is connected to, and refuses a session with no host', async () => {
    hosts['sm-dev'] = { key: 'alice@devbox:22', label: 'devbox' };
    const t = (await taskStore.start(D, { sessionManagerId: 'sm-dev', repoPath: '/r' }, 'x', 'main', 'p2'))!;
    expect(t).toMatchObject({ ownerProcessId: 'p2', hostKey: 'alice@devbox:22', hostLabel: 'devbox' });

    calls = [];
    expect(await taskStore.start(D, { sessionManagerId: 'sm-unknown', repoPath: '/r' }, 'x', 'main', 'p3')).toBeNull();
    expect(await taskStore.startFromCwd(D, 'sm-unknown', '/r', 'x', null, 'p3')).toMatchObject({ error: expect.any(String) });
    expect(calls).toEqual([]);
  });
});

describe('finish', () => {
  it('returns the daemon refusal and keeps the task', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main', 'p1'))!;
    replies['git:worktree:remove'] = { refused: true, reason: 'unsaved', wouldLose: ['dirty', 'untracked'] };
    const r = await taskStore.finish(t.id);
    expect(r).toEqual({ refused: true, reason: 'unsaved', wouldLose: ['dirty', 'untracked'] });
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    expect(mockSend.mock.calls.some(([type]) => type === 'desktop:forgetAttachment')).toBe(false);
    expect(calls.some((c) => c.method === 'git:branch:delete')).toBe(false);
  });

  it('passes the acknowledgement through and then forgets the task', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main', 'p1'))!;
    const r = await taskStore.finish(t.id, { acknowledgeLoss: ['dirty'] });
    expect(r).toEqual({ done: true });
    expect(calls.find((c) => c.method === 'git:worktree:remove')!.params.acknowledge).toEqual(['dirty']);
    expect(taskStore.tasksFor(D)).toHaveLength(0);
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: t.id });
  });

  it('keeps an unmerged branch and says so, rather than force-deleting it', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main', 'p1'))!;
    replies['git:branch:delete'] = { refused: true, reason: 'unmerged', wouldLose: ['unmerged'] };
    const r = await taskStore.finish(t.id);
    expect(r).toMatchObject({ done: true, branchKept: { reason: 'unmerged' } });
    expect(calls.find((c) => c.method === 'git:branch:delete')!.params.acknowledge).toBeUndefined();
  });
});

describe('restore', () => {
  const attachment = {
    id: 'task-1', kind: 'task', ownerProcessId: 'p1',
    payload: { title: 'T', repoPath: '/r', worktreePath: '/r.tasks/t', branch: 'task/t', baseRef: 'main', hostKey: 'local', hostLabel: 'local' }
  };

  it('brings the binding back and marks a vanished worktree missing, never deleted', async () => {
    replies['git:worktree:status'] = { missing: true };
    taskStore.restore(D, [attachment], [{ id: 'p1', sessionManagerId: 'sm-9' }]);
    await vi.waitFor(() => expect(taskStore.tasksFor(D)[0].status.state).toBe('missing'));
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    expect(mockSend.mock.calls.some(([type]) => type === 'desktop:forgetAttachment')).toBe(false);
  });

  it('re-derives dirty state and ignores other kinds and bindings with no tree', async () => {
    replies['git:worktree:status'] = { missing: false, clean: false, dirty: 2, untracked: 1, unpushed: 3 };
    taskStore.restore(D, [attachment, { id: 'w', kind: 'widget' }, { id: 'bad', kind: 'task', payload: { repoPath: '/r' } }], [{ id: 'p1', sessionManagerId: 'sm-9' }]);
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    await vi.waitFor(() => expect(taskStore.tasksFor(D)[0].status).toMatchObject({ state: 'dirty', dirty: 2, unpushed: 3 }));
  });

  it('waits for a host before asking it anything, and a second restore does not double', () => {
    taskStore.restore(D, [attachment], [{ id: 'p1' }]);
    taskStore.restore(D, [attachment], [{ id: 'p1' }]);
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    expect(calls).toHaveLength(0);
  });
});

describe('binding: each task reads its own host', () => {
  const LOCAL = { key: 'local', label: 'local' };
  const DEVBOX = { key: 'alice@devbox:22', label: 'devbox' };
  const record = (id: string, ownerProcessId: string | undefined, hostKey: string | undefined, extra = {}) => ({
    id, kind: 'task', ownerProcessId,
    payload: {
      title: id, repoPath: `/${id}`, worktreePath: `/${id}.task`, branch: `task/${id}`, baseRef: 'main',
      ...(hostKey ? { hostKey, hostLabel: hostKey === 'local' ? 'local' : 'devbox' } : {}), ...extra
    }
  });
  const task = (id: string) => taskStore.tasksFor(D).find((t) => t.id === id)!;
  const diffTargetOf = async (id: string) => {
    calls = [];
    await taskStore.changes(id);
    return (calls.find((c) => c.method === 'git:changesSinceBase')?.target as { sessionManagerId: string } | undefined)
      ?.sessionManagerId;
  };

  beforeEach(() => {
    hosts = { 'sm-local': LOCAL, 'sm-dev': DEVBOX, 'sm-dev-2': DEVBOX, 'sm-local-2': LOCAL };
  });

  it('two hosts on one desktop: each task binds to ITS owner, whatever order they connect in', async () => {
    // p-local is first on the desktop: the old fallback handed both tasks to it.
    const procs = [{ id: 'p-local' }, { id: 'p-dev' }];
    taskStore.restore(D, [record('t-local', 'p-local', 'local'), record('t-dev', 'p-dev', DEVBOX.key)], procs);
    expect(taskStore.isBound(task('t-local'))).toBe(false);
    expect(taskStore.isBound(task('t-dev'))).toBe(false);
    expect(calls).toEqual([]);

    // devbox connects first (the reverse of their order on the desktop).
    taskStore.bindOwner(D, 'p-dev', 'sm-dev');
    expect(task('t-dev').target.sessionManagerId).toBe('sm-dev');
    expect(taskStore.isBound(task('t-local'))).toBe(false);
    expect(await diffTargetOf('t-local')).toBeUndefined(); // unbound: nothing is read
    taskStore.bindOwner(D, 'p-local', 'sm-local');

    expect(await diffTargetOf('t-dev')).toBe('sm-dev');
    expect(await diffTargetOf('t-local')).toBe('sm-local');
  });

  it('binds a task whose owner is already connected at restore, and refreshes it', async () => {
    taskStore.restore(D, [record('t-dev', 'p-dev', DEVBOX.key)], [{ id: 'p-dev', sessionManagerId: 'sm-dev' }]);
    expect(task('t-dev').target.sessionManagerId).toBe('sm-dev');
    await vi.waitFor(() => expect(calls.some((c) => c.method === 'git:worktree:status')).toBe(true));
  });

  it('never binds to a session on another host, even its own owner', async () => {
    taskStore.restore(D, [record('t-dev', 'p-dev', DEVBOX.key)], [{ id: 'p-dev', sessionManagerId: 'sm-local' }]);
    expect(taskStore.isBound(task('t-dev'))).toBe(false);
    taskStore.bindOwner(D, 'p-dev', 'sm-local');
    expect(taskStore.isBound(task('t-dev'))).toBe(false);
    expect(await taskStore.finish('t-dev')).toEqual({ done: false });
    expect(calls).toEqual([]);
  });

  it('an owner gone from the desktop: adopted by a process on the same host, and the new owner persisted', () => {
    taskStore.restore(D, [record('t-dev', 'p-gone', DEVBOX.key)], [{ id: 'p-local' }, { id: 'p-dev-2' }]);
    expect(task('t-dev').ownerMissing).toBe(true);

    // A local process connecting does not adopt a devbox task.
    taskStore.bindOwner(D, 'p-local', 'sm-local');
    expect(taskStore.isBound(task('t-dev'))).toBe(false);

    mockSend.mockClear();
    taskStore.bindOwner(D, 'p-dev-2', 'sm-dev-2');
    expect(task('t-dev')).toMatchObject({ ownerProcessId: 'p-dev-2', ownerMissing: false });
    expect(task('t-dev').target.sessionManagerId).toBe('sm-dev-2');
    const rec = mockSend.mock.calls.find(([type]) => type === 'desktop:recordAttachment')![1];
    expect(rec).toMatchObject({ id: 't-dev', ownerProcessId: 'p-dev-2' });
  });

  it('an owner gone, with a same-host session already connected at restore: adopted at once', () => {
    taskStore.restore(D, [record('t-dev', 'p-gone', DEVBOX.key)],
      [{ id: 'p-local', sessionManagerId: 'sm-local' }, { id: 'p-dev-2', sessionManagerId: 'sm-dev-2' }]);
    expect(task('t-dev')).toMatchObject({ ownerProcessId: 'p-dev-2', ownerMissing: false });
    expect(mockSend.mock.calls.find(([type]) => type === 'desktop:recordAttachment')![1])
      .toMatchObject({ ownerProcessId: 'p-dev-2' });
  });

  it('an owner still on the desktop is waited for, not replaced by another session on its host', () => {
    taskStore.restore(D, [record('t-dev', 'p-dev', DEVBOX.key)], [{ id: 'p-dev' }, { id: 'p-dev-2' }]);
    taskStore.bindOwner(D, 'p-dev-2', 'sm-dev-2');
    expect(task('t-dev')).toMatchObject({ ownerProcessId: 'p-dev' });
    expect(taskStore.isBound(task('t-dev'))).toBe(false);
  });

  it('drops a record with no owner or no host, forgets its row, and reads nothing for it', () => {
    taskStore.restore(D, [
      record('t-no-owner', undefined, 'local'),
      record('t-no-host', 'p-local', undefined),
      record('t-ok', 'p-local', 'local')
    ], [{ id: 'p-local', sessionManagerId: 'sm-local' }]);
    expect(taskStore.tasksFor(D).map((t) => t.id)).toEqual(['t-ok']);
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: 't-no-owner' });
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: 't-no-host' });
    expect(calls.every((c) => (c.target as { repoPath: string }).repoPath === '/t-ok')).toBe(true);
  });

  it('a second restore of the desktop (reattach) re-binds through its owner again', () => {
    const procs = [{ id: 'p-dev' }];
    taskStore.restore(D, [record('t-dev', 'p-dev', DEVBOX.key)], procs);
    taskStore.bindOwner(D, 'p-dev', 'sm-dev');
    taskStore.restore(D, [record('t-dev', 'p-dev', DEVBOX.key)], procs);
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    taskStore.bindOwner(D, 'p-dev', 'sm-dev-2');
    expect(task('t-dev').target.sessionManagerId).toBe('sm-dev-2');
  });
});

describe('worker key', () => {
  it('is the worker process, written when the block binds, with a generation that moves with it', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main', 'p1'))!;
    taskStore.setWorker(t.id, 'exec-1');
    expect(t).toMatchObject({ workerId: 'exec-1', workerKey: null, workerGen: 0 });

    mockSend.mockClear();
    taskStore.workerBound('exec-other', 'proc-x'); // not this task's block
    expect(mockSend).not.toHaveBeenCalled();
    taskStore.workerBound('exec-1', 'proc-7');
    expect(t).toMatchObject({ workerKey: 'pty:proc-7', workerGen: 1 });
    expect(mockSend.mock.calls.at(-1)![1].payload).toMatchObject({ workerKey: 'pty:proc-7', workerGen: 1 });

    mockSend.mockClear();
    taskStore.workerBound('exec-1', 'proc-7'); // the same binding reported twice
    expect(mockSend).not.toHaveBeenCalled();
    taskStore.setWorker(t.id, 'exec-2', 'proc-8'); // a different worker, already bound
    expect(t).toMatchObject({ workerKey: 'pty:proc-8', workerGen: 2 });
  });

  it('after a reload the worker is named by its key, not by a block id from the previous page', async () => {
    taskStore.restore(D, [{
      id: 't', kind: 'task', ownerProcessId: 'p1',
      payload: { repoPath: '/r', worktreePath: '/r.t', branch: 'task/t', baseRef: 'main', hostKey: 'local', hostLabel: 'local', workerKey: 'pty:proc-7', workerGen: 3, workerId: 'stale-exec' } as TaskAttachment['payload']
    }], [{ id: 'p1', sessionManagerId: 'sm-1' }]);
    expect(taskStore.tasksFor(D)[0]).toMatchObject({ workerId: null, workerKey: 'pty:proc-7', workerGen: 3 });
    expect(await taskStore.finish('t')).toEqual({ done: true });
    expect(calls.find((c) => c.method === 'git:worktree:remove')!.params.workerProcessId).toBe('proc-7');
  });
});

describe('changes and patch', () => {
  it('asks for the inventory in the task worktree, against its base, held to the task', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main', 'p1'))!;
    await taskStore.changes(t.id);
    const c = calls.find((x) => x.method === 'git:changesSinceBase')!;
    expect((c.target as { repoPath: string }).repoPath).toBe(t.worktreePath);
    expect(c.params).toEqual({ base: 'main', taskId: t.id });
    expect(calls.find((x) => x.method === 'git:worktree:add')!.params).toMatchObject({ taskId: t.id });
  });

  it('narrows the inventory to a path prefix only when one is given', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main', 'p1'))!;
    await taskStore.changes(t.id, 'src/lib');
    expect(calls.find((x) => x.method === 'git:changesSinceBase')!.params).toEqual({
      base: 'main', taskId: t.id, pathPrefix: 'src/lib'
    });
  });

  it('asks for ONE path\'s patch, with the rename source when there is one, held to the task', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main', 'p1'))!;
    await taskStore.patch(t.id, 'b.txt');
    await taskStore.patch(t.id, 'new.txt', 'old.txt');
    const patches = calls.filter((x) => x.method === 'git:diffSinceBase');
    expect(patches.map((c) => c.params)).toEqual([
      { base: 'main', taskId: t.id, path: 'b.txt' },
      { base: 'main', taskId: t.id, path: 'new.txt', oldPath: 'old.txt' }
    ]);
    expect((patches[0].target as { repoPath: string }).repoPath).toBe(t.worktreePath);
  });

  it('hands back the typed reply as it came', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main', 'p1'))!;
    replies['git:changesSinceBase'] = { result: 'no-merge-base' };
    expect(await taskStore.changes(t.id)).toEqual({ result: 'no-merge-base' });
    replies['git:diffSinceBase'] = { result: 'git-failed', reason: 'timed-out' };
    expect(await taskStore.patch(t.id, 'a.txt')).toEqual({ result: 'git-failed', reason: 'timed-out' });
  });
});

describe('finish and the worker', () => {
  const seed = async (daemonProcessId?: string) => {
    const t = (await taskStore.start(D, target, 'Fix', 'main', 'p1'))!;
    taskStore.setWorker(t.id, 'exec-9', daemonProcessId);
    calls = [];
    return t;
  };
  const removals = () => calls.filter((c) => c.method === 'git:worktree:remove');

  it('names the worker in the one removal it asks for: the host ends it', async () => {
    const t = await seed('proc-1');
    expect(await taskStore.finish(t.id, { acknowledgeLoss: ['dirty'] })).toEqual({ done: true });
    expect(removals().map((c) => c.params)).toEqual([
      { path: t.worktreePath, acknowledge: ['dirty'], workerProcessId: 'proc-1' }
    ]);
  });

  it('pressed while the worker starts, waits until it has a process to name', async () => {
    vi.useFakeTimers();
    try {
      const t = await seed();
      let starting = true;
      taskStore.setWorkerStarting((id) => id === 'exec-9' && starting);
      const pending = taskStore.finish(t.id);
      await vi.advanceTimersByTimeAsync(5_000);
      expect(calls).toEqual([]);

      starting = false;
      taskStore.workerBound('exec-9', 'proc-late');
      await vi.advanceTimersByTimeAsync(1_000);
      expect(await pending).toEqual({ done: true });
      expect(removals().map((c) => c.params.workerProcessId)).toEqual(['proc-late']);
    } finally {
      vi.useRealTimers();
    }
  });

  it('pressed before the worker has a block, waits for it too', async () => {
    vi.useFakeTimers();
    try {
      const t = (await taskStore.start(D, target, 'Fix', 'main', 'p1'))!;
      calls = [];
      let checked!: () => void;
      const launch = taskStore.launchWorker(t.id, async () => {
        await new Promise<void>((r) => (checked = r));
        taskStore.setWorker(t.id, 'exec-9', 'proc-new');
      });
      const pending = taskStore.finish(t.id);
      await vi.advanceTimersByTimeAsync(5_000);
      expect(calls).toEqual([]);

      checked();
      await launch;
      await vi.advanceTimersByTimeAsync(1_000);
      expect(await pending).toEqual({ done: true });
      expect(removals()[0].params.workerProcessId).toBe('proc-new');
    } finally {
      vi.useRealTimers();
    }
  });

  it('a worker that never got a process does not hold Finish up', async () => {
    const t = await seed();
    taskStore.setWorkerStarting(() => false);
    expect(await taskStore.finish(t.id)).toEqual({ done: true });
    expect(removals()[0].params.workerProcessId).toBeUndefined();
  });

  it('a refusal shows on the card what the worker has written since the last read', async () => {
    const t = await seed('proc-1');
    expect(taskStore.tasksFor(D)[0].status.state).toBe('clean'); // as it was made; the worker writes from here on
    replies['git:worktree:status'] = { missing: false, clean: false, dirty: 2, untracked: 1, unpushed: 0 };
    replies['git:worktree:remove'] = { refused: true, reason: 'unsaved', wouldLose: ['dirty', 'untracked'] };
    expect(await taskStore.finish(t.id)).toMatchObject({ refused: true, wouldLose: ['dirty', 'untracked'] });
    expect(taskStore.tasksFor(D)[0].status).toMatchObject({ state: 'dirty', dirty: 2, untracked: 1 });
  });

  it('a folder still in use keeps the task, and the next Finish asks again', async () => {
    const t = await seed('proc-1');
    replies['git:worktree:remove'] = { success: false, reason: 'in-use' };
    expect(await taskStore.finish(t.id)).toEqual({ done: false, inUse: true });
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    expect(calls.some((c) => c.method === 'git:branch:delete')).toBe(false);

    delete replies['git:worktree:remove'];
    expect(await taskStore.finish(t.id)).toEqual({ done: true });
    expect(taskStore.tasksFor(D)).toHaveLength(0);
  });

  it('a host that does not answer keeps the task', async () => {
    const t = await seed('proc-1');
    taskStore.setGitCall(async () => null);
    expect(await taskStore.finish(t.id)).toEqual({ done: false });
    expect(taskStore.tasksFor(D)).toHaveLength(1);
  });
});
