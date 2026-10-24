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

import { taskStore, slugify, worktreePathFor, type GitCall } from './tasks.svelte';

const D = 'desktop-1';
const target = { sessionManagerId: 'sm-1', repoPath: '/home/a/api' };

let calls: { target: unknown; method: string; params: Record<string, unknown> }[];
let replies: Record<string, Record<string, unknown> | null>;
const fake: GitCall = async (t, method, params) => {
  calls.push({ target: t, method, params });
  return replies[method] ?? { success: true };
};

beforeEach(() => {
  mockSend.mockClear();
  calls = [];
  replies = {};
  taskStore.reset();
  taskStore.setGitCall(fake);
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
    expect(await taskStore.start(D, target, 'x', 'main')).toBeNull();
    expect(taskStore.tasksFor(D)).toHaveLength(0);
    expect(mockSend.mock.calls.some(([t]) => t === 'desktop:recordAttachment')).toBe(false);

    replies['git:worktree:add'] = { success: true };
    const t = await taskStore.start(D, target, 'Login bug', 'main');
    expect(t?.branch).toMatch(/^task\/login-bug-/);
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    const rec = mockSend.mock.calls.find(([type]) => type === 'desktop:recordAttachment')![1];
    expect(rec).toMatchObject({ desktopId: D, kind: 'task', id: t!.id });
    expect(rec.payload).toMatchObject({ repoPath: '/home/a/api', baseRef: 'main', branch: t!.branch });
  });
});

describe('finish', () => {
  it('returns the daemon refusal and keeps the task', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main'))!;
    replies['git:worktree:remove'] = { refused: true, reason: 'unsaved', wouldLose: ['dirty', 'untracked'] };
    const r = await taskStore.finish(t.id);
    expect(r).toEqual({ refused: true, reason: 'unsaved', wouldLose: ['dirty', 'untracked'] });
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    expect(mockSend.mock.calls.some(([type]) => type === 'desktop:forgetAttachment')).toBe(false);
    expect(calls.some((c) => c.method === 'git:branch:delete')).toBe(false);
  });

  it('passes the acknowledgement through and then forgets the task', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main'))!;
    const r = await taskStore.finish(t.id, { acknowledgeLoss: ['dirty'] });
    expect(r).toEqual({ done: true });
    expect(calls.find((c) => c.method === 'git:worktree:remove')!.params.acknowledge).toEqual(['dirty']);
    expect(taskStore.tasksFor(D)).toHaveLength(0);
    expect(mockSend).toHaveBeenCalledWith('desktop:forgetAttachment', { id: t.id });
  });

  it('keeps an unmerged branch and says so, rather than force-deleting it', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main'))!;
    replies['git:branch:delete'] = { refused: true, reason: 'unmerged', wouldLose: ['unmerged'] };
    const r = await taskStore.finish(t.id);
    expect(r).toMatchObject({ done: true, branchKept: { reason: 'unmerged' } });
    expect(calls.find((c) => c.method === 'git:branch:delete')!.params.acknowledge).toBeUndefined();
  });
});

describe('restore', () => {
  const attachment = {
    id: 'task-1', kind: 'task', ownerProcessId: 'p1',
    payload: { title: 'T', repoPath: '/r', worktreePath: '/r.tasks/t', branch: 'task/t', baseRef: 'main' }
  };

  it('brings the binding back and marks a vanished worktree missing, never deleted', async () => {
    replies['git:worktree:status'] = { missing: true };
    taskStore.restore(D, [attachment], () => 'sm-9');
    await vi.waitFor(() => expect(taskStore.tasksFor(D)[0].status.state).toBe('missing'));
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    expect(mockSend.mock.calls.some(([type]) => type === 'desktop:forgetAttachment')).toBe(false);
  });

  it('re-derives dirty state and ignores other kinds and bindings with no tree', async () => {
    replies['git:worktree:status'] = { missing: false, clean: false, dirty: 2, untracked: 1, unpushed: 3 };
    taskStore.restore(D, [attachment, { id: 'w', kind: 'widget' }, { id: 'bad', kind: 'task', payload: { repoPath: '/r' } }], () => 'sm-9');
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    await vi.waitFor(() => expect(taskStore.tasksFor(D)[0].status).toMatchObject({ state: 'dirty', dirty: 2, unpushed: 3 }));
  });

  it('waits for a host before asking it anything, and a second restore does not double', () => {
    taskStore.restore(D, [attachment], () => undefined);
    taskStore.restore(D, [attachment], () => undefined);
    expect(taskStore.tasksFor(D)).toHaveLength(1);
    expect(calls).toHaveLength(0);
  });
});

describe('diff', () => {
  it('asks in the task worktree, against its base', async () => {
    const t = (await taskStore.start(D, target, 'x', 'main'))!;
    await taskStore.diff(t.id);
    const c = calls.find((x) => x.method === 'git:diffSinceBase')!;
    expect((c.target as { repoPath: string }).repoPath).toBe(t.worktreePath);
    expect(c.params).toEqual({ base: 'main', taskId: t.id });
    expect(calls.find((x) => x.method === 'git:worktree:add')!.params).toMatchObject({ taskId: t.id });
  });
});

describe('finish and the worker', () => {
  const seed = async () => {
    replies['git:worktree:create'] = { success: true };
    const t = await taskStore.start(D, target, 'Fix', 'main');
    taskStore.setWorker(t!.id, 'exec-9');
    return t!;
  };

  it('stops the worker BEFORE the first removal when nothing would be lost', async () => {
    vi.useFakeTimers();
    try {
      const order: string[] = [];
      taskStore.setWorkerStopper((id) => order.push(`stop:${id}`));
      const t = await seed();
      taskStore.setGitCall(async (_t, method) => {
        if (method === 'git:worktree:remove') order.push('remove');
        return { success: true };
      });
      const pending = taskStore.finish(t.id);
      await vi.advanceTimersByTimeAsync(5_000);
      expect(await pending).toMatchObject({ done: true });
      expect(order.slice(0, 2)).toEqual(['stop:exec-9', 'remove']);
    } finally {
      vi.useRealTimers();
    }
  });

  it('stops the worker and retries when removal fails with one running', async () => {
    vi.useFakeTimers();
    try {
      const stopped: string[] = [];
      taskStore.setWorkerStopper((id) => stopped.push(id));
      const t = await seed();
      let n = 0;
      taskStore.setGitCall(async (_t, method) => (method === 'git:worktree:remove' ? (++n === 1 ? { success: false } : { success: true }) : { success: true }));
      const pending = taskStore.finish(t.id);
      await vi.advanceTimersByTimeAsync(5_000);
      expect(await pending).toMatchObject({ done: true });
      expect(n).toBe(2);
      expect(stopped.length).toBeGreaterThanOrEqual(2);
    } finally {
      vi.useRealTimers();
    }
  });

  it('keeps retrying while a stopped worker is still releasing the directory', async () => {
    vi.useFakeTimers();
    try {
      taskStore.setWorkerStopper(() => {});
      const t = await seed();
      let n = 0;
      taskStore.setGitCall(async (_t, method) => (method === 'git:worktree:remove' ? (++n <= 3 ? { success: false } : { success: true }) : { success: true }));
      const pending = taskStore.finish(t.id);
      await vi.advanceTimersByTimeAsync(5_000);
      expect(await pending).toMatchObject({ done: true });
      expect(n).toBe(4);
    } finally {
      vi.useRealTimers();
    }
  });

  it('retries even when no worker is known, because a short worker may still be exiting', async () => {
    vi.useFakeTimers();
    try {
      const t = await seed();
      taskStore.setWorker(t.id, null);
      let n = 0;
      taskStore.setGitCall(async (_t, method) => (method === 'git:worktree:remove' ? (++n <= 1 ? { success: false } : { success: true }) : { success: true }));
      const pending = taskStore.finish(t.id);
      await vi.advanceTimersByTimeAsync(2_000);
      expect(await pending).toMatchObject({ done: true });
      expect(n).toBe(2);
    } finally {
      vi.useRealTimers();
    }
  });

  it('treats an error reply (a null result) as a failed attempt and retries it', async () => {
    vi.useFakeTimers();
    try {
      const t = await seed();
      taskStore.setWorker(t.id, null);
      let n = 0;
      // A failed `git worktree remove` answers with an `error` string, which the client reports as null.
      taskStore.setGitCall(async (_t, method) => (method === 'git:worktree:remove' ? (++n <= 2 ? null : { success: true }) : { success: true }));
      const pending = taskStore.finish(t.id);
      await vi.advanceTimersByTimeAsync(3_000);
      expect(await pending).toMatchObject({ done: true });
      expect(n).toBe(3);
    } finally {
      vi.useRealTimers();
    }
  });

  it('gives up when the directory is never released', async () => {
    vi.useFakeTimers();
    try {
      taskStore.setWorkerStopper(() => {});
      const t = await seed();
      let n = 0;
      taskStore.setGitCall(async (_t, method) => (method === 'git:worktree:remove' ? (++n, { success: false }) : { success: true }));
      const pending = taskStore.finish(t.id);
      await vi.advanceTimersByTimeAsync(15_000);
      expect(await pending).toEqual({ done: false });
      expect(n).toBe(10); // the first attempt, then the retry after stopping, then 8 more
    } finally {
      vi.useRealTimers();
    }
  });

  it('leaves the worker alone when the daemon refuses', async () => {
    const stopped: string[] = [];
    taskStore.setWorkerStopper((id) => stopped.push(id));
    const t = await seed();
    replies['git:worktree:status'] = { missing: false, clean: false, dirty: 1, untracked: 0, unpushed: 0 };
    await taskStore.refresh(t.id);
    replies['git:worktree:remove'] = { refused: true, reason: 'unsaved', wouldLose: ['a.txt'] };
    const r = await taskStore.finish(t.id);
    expect(r).toMatchObject({ refused: true });
    expect(stopped).toEqual([]);
  });
});
